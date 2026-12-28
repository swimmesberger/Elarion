using System.ComponentModel;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;

namespace Elarion.Sql;

/// <summary>
/// The rule a <see cref="ResourceFilterAttribute{TEntity}">[ResourceFilter]</see> declares, as data, and the one place
/// that makes a predicate of it (ADR-0287): the list query, the point check and the hidden rows all come from
/// <see cref="Allows"/>, and <see cref="AllowsPrincipal{TKey}"/> is the same rule for any principal (ADR-0292). The generator creates it; application code calls the filter class.
/// </summary>
/// <typeparam name="TRecord">The record whose rows are authorized.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlResourceRule<TRecord> {
    // The rule's own subqueries name their tables elarion_share, elarion_role and elarion_claim, so a statement cannot.
    private const string OwnAliasPrefix = "elarion_";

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

    /// <summary>
    /// The predicate of a share with a principal named in SQL: the principals' roles (a <c>SELECT</c>), the principal, the
    /// operation, the resource type and the resource's id, from the package that keeps the shares; <see langword="null"/>
    /// when the filter does not read them.
    /// </summary>
    public Func<SqlStatement, SqlStatement, ResourceOperation, string, SqlStatement, SqlStatement>? SharedWithPrincipal { get; init; }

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
        ThrowUnlessValid(operation, alias);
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
        return Complement(Allows(user, operation, alias));
    }

    /// <summary>
    /// <see cref="Allows"/> with the caller left open (ADR-0292): the predicate over a row and a principal that holds when the
    /// principal may access the row for <paramref name="operation"/>. A principal's roles and claims come from
    /// <paramref name="principals"/>.
    /// </summary>
    /// <param name="principals">Who holds which role and claim.</param>
    /// <param name="principalId">The principal's id in the statement, named with its table or alias: <c>u.id</c>.</param>
    /// <param name="operation">The operation.</param>
    /// <param name="alias">The alias the statement gives the row's table, or <see langword="null"/> when it gives none.</param>
    /// <typeparam name="TKey">The principal id type, which is what the owner's column stores.</typeparam>
    /// <exception cref="ArgumentException"><paramref name="operation"/> is the invalid default, or a name is not what it has
    /// to be.</exception>
    /// <exception cref="NotSupportedException">The rule has a part that says nothing about other principals (a tenant claim,
    /// a further member), or the directory's ids are of another type than the owner's column.</exception>
    public SqlStatement AllowsPrincipal<TKey>(
        ISqlPrincipalDirectory<TKey> principals, string principalId, ResourceOperation operation, string? alias = null)
        where TKey : notnull {
        ArgumentNullException.ThrowIfNull(principals);
        ArgumentNullException.ThrowIfNull(principalId);
        ThrowUnlessValid(operation, alias);
        var dot = principalId.IndexOf('.');
        if (dot < 0 || !IsFreeName(principalId[..dot]) || !IsName(principalId[(dot + 1)..]))
            throw new ArgumentException(
                $"'{principalId}' cannot name a principal: name the column with its table or alias, as in 'u.id'. A bare name "
                + $"would be taken by a subquery, and a table named '{OwnAliasPrefix}…' is the predicate's own.",
                nameof(principalId));

        // An answer without such a part would name principals the rule does not admit, or leave out ones it does.
        if (Tenant is not null || Allow.Count > 0 || Require.Count > 0)
            throw new NotSupportedException(
                $"The resource rule of '{typeof(TRecord).Name}' has a tenant claim or a member in Allow or Require, which answers "
                + "for the caller alone, so the principals it admits cannot be listed.");

        if (SharedWith is not null && SharedWithPrincipal is null)
            throw new InvalidOperationException("A resource rule that reads shares does not say how to read a principal's.");

        if (Owner is null && SharedWithPrincipal is null) return SqlRows.All;

        var principal = SqlStatement.Verbatim(principalId);
        var grants = new List<SqlStatement>();
        if (Owner is not null) {
            if (KindOf<TKey>() != Owner.Kind)
                throw new NotSupportedException(
                    $"'{Owner.Column.Qualified}' stores {Owner.Kind} ids, but the principal directory lists {typeof(TKey).Name} "
                    + "ids.");

            grants.Add(new SqlStatement($"{Owner.Column.In(alias)} = {principal}"));
        }

        List<string> roles = BypassRole is null ? [] : [BypassRole];
        if (BypassPermission is not null) {
            // As the live principal's HoldsPermission decides: a claim, or a role the host's grants give it to (ADR-0217).
            var permissions = principals.Grants;
            if (permissions.IsGrantedToAuthenticated(BypassPermission)) return SqlRows.All;

            roles.AddRange(permissions.RolesGranted(BypassPermission));
            grants.Add(new SqlStatement(
                $"""
                 EXISTS (SELECT 1 FROM ({principals.Claims}) AS elarion_claim
                         WHERE elarion_claim.principal_id = {principal} AND elarion_claim.type = {permissions.PermissionClaimType}
                           AND elarion_claim.value = {BypassPermission})
                 """));
        }

        if (roles.Count > 0)
            // One comparison per role and no array, which SQLite does not have. The host's grants fix how many there are.
            grants.Add(new SqlStatement(
                $"""
                 EXISTS (SELECT 1 FROM ({principals.Roles}) AS elarion_role
                         WHERE elarion_role.principal_id = {principal}
                           AND {Join([.. roles.Distinct(StringComparer.Ordinal).Select(static role => new SqlStatement($"elarion_role.role = {role}"))], ") OR (")})
                 """));

        if (SharedWithPrincipal is not null)
            grants.Add(SharedWithPrincipal(principals.Roles, principal, operation,
                ResourceTypeDiscriminator.Resolve(typeof(TRecord), ResourceTypeName), ShareId(alias)));

        return Join(grants, ") OR (");
    }

    /// <summary>
    /// The predicate that holds when <see cref="AllowsPrincipal{TKey}"/> does not, exactly: also when that is NULL. It asks for
    /// the principals who may access every row of a selection: those for whom no row of it meets this.
    /// </summary>
    /// <param name="principals">Who holds which role and claim.</param>
    /// <param name="principalId">The principal's id in the statement, named with its table or alias: <c>u.id</c>.</param>
    /// <param name="operation">The operation.</param>
    /// <param name="alias">The alias the statement gives the row's table, or <see langword="null"/> when it gives none.</param>
    /// <typeparam name="TKey">The principal id type, which is what the owner's column stores.</typeparam>
    public SqlStatement DeniesPrincipal<TKey>(
        ISqlPrincipalDirectory<TKey> principals, string principalId, ResourceOperation operation, string? alias = null)
        where TKey : notnull {
        return Complement(AllowsPrincipal(principals, principalId, operation, alias));
    }

    private static SqlStatement Complement(SqlStatement allowed) {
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

        if (SharedWith is not null)
            grants.Add(SharedWith(user, request.Operation,
                ResourceTypeDiscriminator.Resolve(typeof(TRecord), ResourceTypeName), ShareId(request.Alias)));

        return grants.Count == 0 ? SqlRows.None : Join(grants, ") OR (");
    }

    // The column whose text a share records.
    private SqlStatement ShareId(string? alias) {
        var id = Id ?? throw new InvalidOperationException("A resource rule that reads shares names no id column.");
        return new SqlStatement($"{id.Column.In(alias)}");
    }

    private static SqlResourceValueKind? KindOf<TKey>() {
        if (typeof(TKey) == typeof(Guid)) return SqlResourceValueKind.Guid;
        if (typeof(TKey) == typeof(string)) return SqlResourceValueKind.String;
        if (typeof(TKey) == typeof(int)) return SqlResourceValueKind.Int32;
        return typeof(TKey) == typeof(long) ? SqlResourceValueKind.Int64 : null;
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

    private static void ThrowUnlessValid(ResourceOperation operation, string? alias) {
        if (operation.Name is null)
            throw new ArgumentException("The operation is the invalid default value.", nameof(operation));

        if (alias is not null && !IsFreeName(alias))
            throw new ArgumentException(
                $"'{alias}' cannot be the alias of an authorized table: an alias is a plain identifier (letters, digits "
                + $"and underscores) that does not start with '{OwnAliasPrefix}'.", nameof(alias));
    }

    // A name is spliced as text, so only what can be nothing but a name is taken.
    private static bool IsName(string name) {
        return name.Length > 0 && !char.IsAsciiDigit(name[0])
                               && name.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    private static bool IsFreeName(string name) {
        return IsName(name) && !name.StartsWith(OwnAliasPrefix, StringComparison.OrdinalIgnoreCase);
    }
}
