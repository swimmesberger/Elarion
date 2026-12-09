using System.ComponentModel;
using System.Data.Common;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.Sql;

/// <summary>
/// Rows per tenant on the SQL tier (ADR-0190): the current tenant of a session for the statements of a
/// <see cref="SqlTenantScopedAttribute">[SqlTenantScoped]</see> record, and for hand-written SQL.
/// </summary>
public static class SqlTenantRows {
    /// <summary>
    /// The current tenant of <paramref name="session"/> as the value of a tenant column of type
    /// <typeparamref name="TValue"/> (<see cref="Guid"/>, <see cref="string"/>, <see cref="int"/>, <see cref="long"/>), to
    /// bind in hand-written SQL over a tenant-scoped table: <c>WHERE tenant_id = {session.TenantId&lt;Guid&gt;()}</c>.
    /// </summary>
    /// <exception cref="TenantScopeViolationException">
    /// The session has no tenant context, the context has no tenant, it is the system scope, or the tenant does not
    /// convert to <typeparamref name="TValue"/>.
    /// </exception>
    public static TValue TenantId<TValue>(this ISqlStatementSession session) where TValue : notnull {
        ArgumentNullException.ThrowIfNull(session);
        var kind = typeof(TValue) == typeof(Guid) ? SqlTenantKind.Guid
            : typeof(TValue) == typeof(string) ? SqlTenantKind.String
            : typeof(TValue) == typeof(int) ? SqlTenantKind.Int32
            : typeof(TValue) == typeof(long) ? SqlTenantKind.Int64
            : throw new NotSupportedException(
                $"A tenant id is a Guid, a string, an int or a long, not a {typeof(TValue)}.");
        var tenant = session.TenantContext;
        if (tenant is { IsSystemScope: true })
            throw new TenantScopeViolationException(
                "The system scope has no tenant: a statement in it works across tenants and binds no tenant id.");

        var id = tenant?.TenantId ?? throw NoTenant(null);
        return (TValue)new SqlTenantColumn(SqlTenantScopedAttribute.DefaultColumn, kind).Parse(id);
    }

    /// <summary>
    /// The tenant the statements of <typeparamref name="T"/> on <paramref name="session"/> are scoped to, or
    /// <see langword="null"/> when <typeparamref name="T"/> is not tenant-scoped. Called by the statements of the tier
    /// before they open anything.
    /// </summary>
    /// <exception cref="TenantScopeViolationException">The record is scoped and the session has no tenant.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static SqlTenantStamp? For<T>(ISqlStatementSession session) where T : ISqlRecord<T> {
        return T.Tenant is { } column ? For(column, session.TenantContext, typeof(T)) : null;
    }

    internal static SqlTenantStamp For(SqlTenantColumn column, ITenantContext? tenant, Type record) {
        if (tenant is null) throw NoTenant(record);

        if (tenant.IsSystemScope) return new SqlTenantStamp(column, null);

        var id = tenant.TenantId ?? throw NoTenant(record);
        return new SqlTenantStamp(column, column.Parse(id));
    }

    internal static TenantScopeViolationException NoTenant(Type? record) {
        var what = record is null ? "The statement" : $"A statement of the tenant-scoped record '{record.Name}'";
        return new TenantScopeViolationException(
            what + " ran without a tenant. Run it in a request whose tenant is resolved, inside ITenantContext.Scope(id), " +
            "or inside ITenantContext.SystemScope() to work across tenants (ADR-0190).");
    }
}

/// <summary>
/// The tenant one statement of a tenant-scoped record runs in (ADR-0190): binds it to a statement by key, stamps it into
/// a row whose tenant is unset, and refuses a row of another tenant. In the system scope it drops the tenant predicate
/// of a statement by key and refuses a row without a tenant.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlTenantStamp {
    private readonly object? _tenant;

    internal SqlTenantStamp(SqlTenantColumn column, object? tenant) {
        Column = column;
        _tenant = tenant;
    }

    /// <summary>The record's tenant column.</summary>
    public SqlTenantColumn Column { get; }

    /// <summary>Whether the statement runs in the system scope, across tenants.</summary>
    public bool IsSystemScope => _tenant is null;

    /// <summary>The current tenant as the column's value, or <see langword="null"/> in the system scope.</summary>
    public object? Tenant => _tenant;

    /// <summary>
    /// The tenant a row is written with: the current tenant for an unset <paramref name="value"/>, the value itself when
    /// it is the current tenant; another tenant, or an unset value in the system scope, throws.
    /// </summary>
    /// <param name="value">The row's tenant.</param>
    public TValue Stamp<TValue>(TValue value) {
        return (TValue)StampValue(value)!;
    }

    /// <summary>
    /// Scopes a bound <paramref name="command"/>: its tenant parameter, when a row or a key bound one, is stamped and
    /// checked (each element of an array); when the text carries the tenant predicate the current tenant is bound to it,
    /// or in the system scope the predicate is taken out of the text.
    /// </summary>
    /// <param name="command">The command, with the record's parameters bound.</param>
    public void Apply(DbCommand command) {
        ArgumentNullException.ThrowIfNull(command);
        Apply(command.Parameters);
        if (!command.CommandText.Contains(Column.Predicate, StringComparison.Ordinal)) return;

        if (_tenant is null) {
            command.CommandText = command.CommandText.Replace(Column.Predicate, "", StringComparison.Ordinal);
            return;
        }

        var parameter = command.CreateParameter();
        parameter.ParameterName = SqlTenantColumn.ParameterName;
        parameter.Value = _tenant;
        command.Parameters.Add(parameter);
    }

    /// <summary>Stamps and checks the row's or key's tenant parameter, as <see cref="Apply(DbCommand)"/> does.</summary>
    internal void Apply(DbParameterCollection parameters) {
        var index = parameters.IndexOf(Column.Parameter);
        if (index < 0) return;

        var bound = parameters[index];
        bound.Value = bound.Value is Array array and not byte[] ? StampArray(array) : StampValue(bound.Value);
    }

    private object? StampValue(object? value) {
        if (SqlTenantColumn.IsUnset(value)) {
            if (_tenant is null)
                throw new TenantScopeViolationException(
                    $"A row written in the system scope names no tenant in '{Column.Column}': a row of a tenant-scoped " +
                    "record is written into its own tenant there (ADR-0190).");

            return _tenant;
        }

        if (_tenant is null || Equals(value, _tenant)) return value;

        throw new TenantScopeViolationException(
            $"A row of tenant '{value}' was written in tenant '{_tenant}': a statement of a tenant-scoped record writes " +
            "only rows of the current tenant (ADR-0190).");
    }

    private Array StampArray(Array array) {
        Array? copy = null;
        for (var i = 0; i < array.Length; i++) {
            var value = array.GetValue(i);
            var stamped = StampValue(value);
            if (ReferenceEquals(stamped, value) || Equals(stamped, value)) continue;

            // The array may be the caller's (the keys a SqlKeys holds as they are): stamp a copy.
            copy ??= (Array)array.Clone();
            copy.SetValue(stamped, i);
        }

        return copy ?? array;
    }
}
