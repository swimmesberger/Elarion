using System.ComponentModel;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;

namespace Elarion.Sql;

/// <summary>
/// The rule a <see cref="SqlResourceFilterAttribute{TRecord}">[SqlResourceFilter]</see> declares, as data, and the one place
/// that makes a predicate of it (ADR-0287): the list query, the point check and the hidden rows all come from
/// <see cref="Allows"/>. The generator creates it; application code calls the filter class.
/// </summary>
/// <typeparam name="TRecord">The record whose rows are authorized.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlResourceRule<TRecord> {
    /// <summary>The name the share lookup gives its own table, which an authorized row's table therefore cannot have.</summary>
    public const string ShareAlias = "elarion_share";

    /// <summary>The column an id names a row by, or <see langword="null"/> for a filter that needs none.</summary>
    public SqlResourceColumn<TRecord>? Id { get; init; }

    /// <summary>The owner's column.</summary>
    public SqlResourceColumn<TRecord>? Owner { get; init; }

    /// <summary>The tenant's column.</summary>
    public SqlResourceColumn<TRecord>? Tenant { get; init; }

    /// <summary>The claim the tenant is read from.</summary>
    public string TenantClaimType { get; init; } = "tenant";

    /// <summary>
    /// The predicate of a share: whether the resource of a type and an id is shared with a caller for an operation, from
    /// the package that keeps the shares; <see langword="null"/> when the filter does not read them.
    /// </summary>
    public Func<ICurrentUser, ResourceOperation, string, SqlStatement, SqlStatement>? SharedWith { get; init; }

    /// <summary>The resource type the shares are recorded under; the record's full type name when unset.</summary>
    public string? ResourceTypeName { get; init; }

    /// <summary>The permission whose holders need no grant.</summary>
    public string? BypassPermission { get; init; }

    /// <summary>The role whose members need no grant.</summary>
    public string? BypassRole { get; init; }

    /// <summary>The application's further grants.</summary>
    public IReadOnlyList<Func<SqlResourceRequest<TRecord>, SqlStatement>> Allow { get; init; } = [];

    /// <summary>The application's further scopes.</summary>
    public IReadOnlyList<Func<SqlResourceRequest<TRecord>, SqlStatement>> Require { get; init; } = [];

    /// <summary>
    /// The predicate of the rows <paramref name="user"/> may access for <paramref name="operation"/>: every scope and one
    /// grant. <see cref="SqlRows.None"/> for a caller who may access none, <see cref="SqlRows.All"/> for one nothing
    /// restricts, otherwise a predicate in parentheses.
    /// </summary>
    /// <param name="user">The caller.</param>
    /// <param name="operation">The operation.</param>
    /// <param name="alias">The alias the statement gives the table, or <see langword="null"/> when it gives none.</param>
    /// <exception cref="ArgumentException"><paramref name="operation"/> is the invalid default, or
    /// <paramref name="alias"/> is not a plain identifier.</exception>
    public SqlStatement Allows(ICurrentUser user, ResourceOperation operation, string? alias = null) {
        ArgumentNullException.ThrowIfNull(user);
        if (operation.Name is null)
            throw new ArgumentException("The operation is the invalid default value.", nameof(operation));

        ThrowUnlessAlias(alias);
        if (!user.IsAuthenticated) return SqlRows.None;

        var request = new SqlResourceRequest<TRecord>(user, operation, alias);
        var conditions = new List<SqlStatement>();
        if (Tenant is not null) {
            if (!Tenant.TryParse(user.GetClaimValues(TenantClaimType).FirstOrDefault(), out var tenant))
                return SqlRows.None;

            conditions.Add(new SqlStatement($"{request.Column(Tenant.Column)} = {tenant}"));
        }

        foreach (var require in Require) {
            var scope = Ask(require, request);
            if (ReferenceEquals(scope, SqlRows.None)) return SqlRows.None;

            if (!ReferenceEquals(scope, SqlRows.All)) conditions.Add(scope);
        }

        // Asked last, so that a scope that admits nothing asks no grant.
        var granted = Granted(request);
        if (ReferenceEquals(granted, SqlRows.None)) return SqlRows.None;

        if (!ReferenceEquals(granted, SqlRows.All)) conditions.Add(granted);

        return conditions.Count == 0 ? SqlRows.All : Join(conditions, ") AND (");
    }

    /// <summary>
    /// The predicate of the rows <see cref="Allows"/> leaves out, exactly: a row for which it is NULL is one of them.
    /// Everything for a caller who may access nothing.
    /// </summary>
    /// <param name="user">The caller.</param>
    /// <param name="operation">The operation.</param>
    /// <param name="alias">The alias the statement gives the table, or <see langword="null"/> when it gives none.</param>
    public SqlStatement Denies(ICurrentUser user, ResourceOperation operation, string? alias = null) {
        var allowed = Allows(user, operation, alias);
        if (ReferenceEquals(allowed, SqlRows.None)) return SqlRows.All;

        return ReferenceEquals(allowed, SqlRows.All) ? SqlRows.None : new SqlStatement($"({allowed} IS NOT TRUE)");
    }

    private SqlStatement Granted(SqlResourceRequest<TRecord> request) {
        // Scopes alone: every row in scope.
        if (Owner is null && SharedWith is null && Allow.Count == 0) return SqlRows.All;

        var user = request.User;
        if ((BypassPermission is not null && user.HoldsPermission(BypassPermission))
            || (BypassRole is not null && user.IsInRole(BypassRole)))
            return SqlRows.All;

        var grants = new List<SqlStatement>();
        if (Owner is not null && Owner.TryParse(user.UserId, out var owner))
            grants.Add(new SqlStatement($"{request.Column(Owner.Column)} = {owner}"));

        foreach (var allow in Allow) {
            var grant = Ask(allow, request);
            if (ReferenceEquals(grant, SqlRows.All)) return SqlRows.All;

            if (!ReferenceEquals(grant, SqlRows.None)) grants.Add(grant);
        }

        if (SharedWith is not null) {
            var id = Id ?? throw new InvalidOperationException("A resource rule that reads shares names no id column.");
            grants.Add(SharedWith(user, request.Operation,
                ResourceTypeDiscriminator.Resolve(typeof(TRecord), ResourceTypeName),
                new SqlStatement($"{request.Column(id.Column)}")));
        }

        return grants.Count == 0 ? SqlRows.None : Join(grants, ") OR (");
    }

    private static SqlStatement Ask(
        Func<SqlResourceRequest<TRecord>, SqlStatement> rule, SqlResourceRequest<TRecord> request) {
        // A missing predicate would vanish from the statement, and a missing scope with it.
        return rule(request) ?? throw new InvalidOperationException(
            $"The resource rule '{rule.Method.Name}' of '{typeof(TRecord).Name}' answered null; answer SqlRows.None or "
            + "SqlRows.All, or a predicate.");
    }

    // (a), or ((a) AND (b)): each predicate keeps its own grouping, and the whole can stand after a NOT or beside an OR.
    private static SqlStatement Join(List<SqlStatement> predicates, string joiner) {
        if (predicates.Count == 1) return new SqlStatement($"({predicates[0]})");

        var segments = new List<SqlSegment>(predicates.Count * 2 + 1);
        for (var i = 0; i < predicates.Count; i++) {
            segments.Add(SqlSegment.OfLiteral(i == 0 ? "((" : joiner));
            predicates[i].AddAsSegmentTo(segments);
        }

        segments.Add(SqlSegment.OfLiteral("))"));
        return new SqlStatement(segments, 48 * predicates.Count, predicates.Count);
    }

    // The alias is spliced as text, so only what can be nothing but a name is taken.
    private static void ThrowUnlessAlias(string? alias) {
        if (alias is null) return;

        var valid = alias.Length > 0 && !char.IsAsciiDigit(alias[0])
                                     && alias.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_')
                                     && !string.Equals(alias, ShareAlias, StringComparison.OrdinalIgnoreCase);
        if (!valid)
            throw new ArgumentException(
                $"'{alias}' cannot be the alias of an authorized table: an alias is a plain identifier (letters, digits "
                + $"and underscores) other than '{ShareAlias}'.", nameof(alias));
    }
}
