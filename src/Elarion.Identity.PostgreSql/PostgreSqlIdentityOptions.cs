using Elarion.Migrations;

namespace Elarion.Identity.PostgreSql;

/// <summary>Where the Identity tables are and how they are named (ADR-0288).</summary>
public sealed class PostgreSqlIdentityOptions {
    /// <summary>
    /// The schema of the Identity tables, created when missing, or <see langword="null"/> (the default) for where the
    /// connection points. The user and role records name it too: <c>[SqlRecord("auth.users")]</c>. Lower-case letters,
    /// digits and <c>_</c>.
    /// </summary>
    public string? Schema { get; set; }

    /// <summary>
    /// A prefix of every Identity table's name (<c>"auth_"</c> gives <c>auth_users</c>, <c>auth_user_claims</c>, …), or
    /// <see langword="null"/> (the default) for none. The user and role records carry it too:
    /// <c>[SqlRecord("auth_users")]</c>. Lower-case letters, digits and <c>_</c>.
    /// </summary>
    public string? TablePrefix { get; set; }

    /// <summary>
    /// The store the tables live in when the host keeps a store per tenant (ADR-0160). <see cref="MigrationStore.Tenant"/>,
    /// the default, gives each tenant accounts of its own; <see cref="MigrationStore.Catalog"/> keeps one login that may
    /// enter several tenants, as the tenant catalog records it. On a host with one database both are that database.
    /// </summary>
    public MigrationStore Store { get; set; } = MigrationStore.Tenant;

    /// <summary>
    /// What the first migration step does when the database has the tables of a stock <c>IdentityDbContext</c>
    /// (<c>AspNetUsers</c>, …) and not this package's. <see cref="AspNetIdentityTables.Refuse"/> by default.
    /// </summary>
    public AspNetIdentityTables AspNetTables { get; set; } = AspNetIdentityTables.Refuse;
}

/// <summary>
/// What becomes of the tables a stock <c>IdentityDbContext</c> created (<c>AspNetUsers</c>, <c>AspNetRoles</c>, …) when the
/// migration stream of the Identity stores runs for the first time.
/// </summary>
public enum AspNetIdentityTables {
    /// <summary>
    /// The step fails and says what to choose, so that a host never starts on empty tables beside its accounts.
    /// </summary>
    Refuse,

    /// <summary>
    /// The step renames the tables, their columns and their indexes to this package's names, in its transaction and without
    /// copying a row. Every node that still uses the old names fails from then on: deploy without the old version running.
    /// </summary>
    Rename,

    /// <summary>The step leaves them alone and creates tables of its own: they belong to something else.</summary>
    Ignore
}
