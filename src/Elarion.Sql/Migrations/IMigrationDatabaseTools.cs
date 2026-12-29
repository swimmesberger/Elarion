using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>
/// The provider half of the database commands and the drift check (ADR-0150): what only the database's own provider
/// can do. It describes a database's schema from its catalog, creates a throwaway database for <c>db snapshot</c> and
/// <c>db dump</c>, writes a baseline script with the database's own dump tool, and rebuilds a development database.
/// <c>AddElarionPostgreSql</c> and <c>AddElarionSqlite</c> register one over the database they configure; the
/// commands and <see cref="SchemaDrift"/> resolve it.
/// </summary>
public interface IMigrationDatabaseTools {
    /// <summary>The database the provider serves, as a <see cref="SchemaSnapshot.Provider"/> names it.</summary>
    string Provider { get; }

    /// <summary>
    /// Describes the configured database's tables, views and enum types from its catalog, without the tables
    /// <paramref name="options"/> excludes. The result has no <see cref="SchemaSnapshot.Streams"/>.
    /// </summary>
    Task<SchemaSnapshot> DescribeAsync(SchemaDescribeOptions options, CancellationToken cancellationToken);

    /// <summary>
    /// Names the entries <see cref="DumpAsync"/> writes with <paramref name="options"/>, without the extensions
    /// (PostgreSQL: those of <c>pg_dump</c>, from a schema or a function to an index or a comment, and the checks it writes
    /// inside a table; SQLite: the tables, indexes, views and triggers). <c>db dump</c> asks after each stream, to know which
    /// stream created what.
    /// </summary>
    Task<IReadOnlyList<SchemaObject>> DescribeObjectsAsync(SchemaDumpOptions options, CancellationToken cancellationToken);

    /// <summary>
    /// Creates an empty throwaway database beside the configured one (PostgreSQL: on the same server; SQLite: a
    /// temporary file), or takes the database <paramref name="connectionString"/> names. Disposing the result drops a
    /// database this call created, and leaves a named one as it is.
    /// </summary>
    /// <param name="connectionString">The database to use instead of creating one; <see langword="null"/> creates one.</param>
    /// <param name="cancellationToken">Cancels the creation.</param>
    Task<IMigrationScratchDatabase> CreateScratchDatabaseAsync(string? connectionString,
        CancellationToken cancellationToken);

    /// <summary>
    /// Writes the schema of the configured database as a script that builds it in an empty one, with the database's
    /// own tool (PostgreSQL: <c>pg_dump --schema-only</c>; SQLite: its schema table): the text of a baseline script
    /// (ADR-0139).
    /// </summary>
    Task<string> DumpAsync(SchemaDumpOptions options, CancellationToken cancellationToken);

    /// <summary>
    /// Drops the configured database and creates it again, empty (PostgreSQL: <c>DROP DATABASE … WITH (FORCE)</c> and
    /// <c>CREATE DATABASE</c> from the server's maintenance database; SQLite: deletes the file). For development only:
    /// <c>db reset</c> refuses outside the Development environment.
    /// </summary>
    Task ResetAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Deletes every row of every table of the configured database but the ones <paramref name="options"/> keeps, in
    /// one transaction, and starts the identity columns and sequences that belong to them again (PostgreSQL: one
    /// <c>TRUNCATE … RESTART IDENTITY CASCADE</c>; SQLite: a <c>DELETE</c> per table with the foreign keys checked at
    /// the commit). The schema stays. It is how the test fixture gives each test the tables the migration plan leaves
    /// (ADR-0154); the fixture then runs the plan's repeatable steps again for the required data.
    /// </summary>
    Task EmptyTablesAsync(SchemaEmptyOptions options, CancellationToken cancellationToken);

    /// <summary>
    /// Describes each statement against the configured database without running it (ADR-0159): the types of its
    /// parameters and of its result's columns, with the table column each result column reads, or the error the database
    /// refuses it with. <c>db snapshot</c> describes the application's fixed-text statements on the throwaway database
    /// and records them in the schema snapshot. Returns <see langword="null"/> when the provider does not describe
    /// statements; PostgreSQL does, SQLite does not.
    /// </summary>
    /// <param name="statements">The statement texts, with <c>@p0, @p1, …</c> placeholders.</param>
    /// <param name="cancellationToken">Cancels the description.</param>
    /// <returns>One description per statement, in the order given; <see langword="null"/> when not supported.</returns>
    Task<IReadOnlyList<SchemaStatement>?> DescribeStatementsAsync(IReadOnlyCollection<string> statements,
        CancellationToken cancellationToken) {
        return Task.FromResult<IReadOnlyList<SchemaStatement>?>(null);
    }
}

/// <summary>
/// The fixed-text statements <c>db snapshot</c> describes and <c>db status</c> looks for in the schema snapshot
/// (ADR-0159). <c>AddElarionPostgreSql</c> registers one over the statements the SQL generator registered for the loaded
/// assemblies; without one, no statement is described.
/// </summary>
public interface ISchemaStatementSource {
    /// <summary>The statement texts, with <c>@p0, @p1, …</c> placeholders, distinct.</summary>
    IReadOnlyCollection<string> Statements { get; }
}

/// <summary>What <see cref="IMigrationDatabaseTools.EmptyTablesAsync"/> leaves as it is.</summary>
public sealed record SchemaEmptyOptions {
    /// <summary>
    /// The plan's history tables, as <see cref="SchemaDescribeOptions.ExcludedHistories"/> names them. EF Core's
    /// <c>__EFMigrationsHistory</c> is always kept.
    /// </summary>
    public IReadOnlyList<MigrationHistoryLocation> KeptHistories { get; init; } = [];

    /// <summary>
    /// Tables whose rows stay, as the database names them: data a versioned step wrote and the application needs, until
    /// it moves into required data. A <see cref="SchemaObjectName.Schema"/> of <see langword="null"/> matches the
    /// table in every schema.
    /// </summary>
    public IReadOnlyList<SchemaObjectName> KeptTables { get; init; } = [];
}

/// <summary>
/// A database <see cref="IMigrationDatabaseTools.CreateScratchDatabaseAsync"/> made or took: the commands migrate it
/// with the application's plan through services redirected to it, then describe or dump it.
/// </summary>
public interface IMigrationScratchDatabase : IAsyncDisposable {
    /// <summary>The database as messages name it (a database name or a file path, never a password).</summary>
    string Name { get; }

    /// <summary>
    /// Points the provider's registrations in <paramref name="services"/> (a copy of the application's) at this
    /// database, so that everything the plan runs, the code steps' and EF Core steps' services included, reaches it and
    /// not the configured database.
    /// </summary>
    void Redirect(IServiceCollection services);
}

/// <summary>A table or a schema object named by its schema and its name.</summary>
/// <param name="Schema">The schema; <see langword="null"/> for the default schema, or on a database without schemas.</param>
/// <param name="Name">The name.</param>
public sealed record SchemaObjectName(string? Schema, string Name) {
    /// <inheritdoc />
    public override string ToString() {
        return Schema is null ? Name : Schema + "." + Name;
    }
}

/// <summary>A column named by its table and its name.</summary>
/// <param name="Table">The table.</param>
/// <param name="Name">The column's name.</param>
public sealed record SchemaColumnName(SchemaObjectName Table, string Name) {
    /// <inheritdoc />
    public override string ToString() {
        return Table + "." + Name;
    }
}

/// <summary>An entry of a dump, as <see cref="IMigrationDatabaseTools.DescribeObjectsAsync"/> names it.</summary>
/// <param name="Kind">The kind, as the provider's dump tool names it: <c>FUNCTION</c>, <c>SEQUENCE</c>, <c>TYPE</c>.</param>
/// <param name="Name">
/// The schema and the name, as the dump tool writes them: a function's name includes the types of its arguments, a
/// trigger's the table. An entry in no schema, such as a schema itself, has none.
/// </param>
public sealed record SchemaObject(string Kind, SchemaObjectName Name) {
    /// <inheritdoc />
    public override string ToString() {
        return Kind + " " + Name;
    }
}

/// <summary>What <see cref="IMigrationDatabaseTools.DescribeAsync"/> leaves out.</summary>
public sealed record SchemaDescribeOptions {
    /// <summary>
    /// The plan's history tables, one per stream, where the provider keeps them (PostgreSQL: the schema, or the default
    /// schema; SQLite: the table <c>{schema}_{table}</c>). EF Core's <c>__EFMigrationsHistory</c> is always left out.
    /// </summary>
    public IReadOnlyList<MigrationHistoryLocation> ExcludedHistories { get; init; } = [];
}

/// <summary>What <see cref="IMigrationDatabaseTools.DumpAsync"/> writes.</summary>
public sealed record SchemaDumpOptions {
    /// <summary>
    /// The schema of the stream, which the script creates even when <see cref="ExcludedObjects"/> names it: the runner makes
    /// the schemas of all streams before the first step. <see langword="null"/> for a stream without one of its own.
    /// </summary>
    public string? Schema { get; init; }

    /// <summary>
    /// The schemas of other streams, which the script does not create. What the stream itself created in them, such as an
    /// index on a table of a module, is in the script.
    /// </summary>
    public IReadOnlyList<string> ExcludedSchemas { get; init; } = [];

    /// <summary>
    /// Tables to leave out with everything on them, whoever created it, as the database names them: the ones a store's stream
    /// took over from the application (<c>db dump --adopted</c>).
    /// </summary>
    public IReadOnlyList<SchemaObjectName> ExcludedTables { get; init; } = [];

    /// <summary>
    /// The entries that other streams created, as <see cref="IMigrationDatabaseTools.DescribeObjectsAsync"/> names them. A table
    /// among them goes alone: an index, a trigger or a constraint that the stream put on it is in the script.
    /// </summary>
    public IReadOnlyList<SchemaObject> ExcludedObjects { get; init; } = [];

    /// <summary>The plan's history tables, as <see cref="SchemaDescribeOptions.ExcludedHistories"/> names them.</summary>
    public IReadOnlyList<MigrationHistoryLocation> ExcludedHistories { get; init; } = [];

    /// <summary>
    /// Columns of tables the script leaves out, as the database names them: the script adds each with
    /// <c>ALTER TABLE … ADD COLUMN</c>, in the order given and before the first object that may read it, with its type,
    /// its default and its <c>NOT NULL</c> as the catalog holds them. They are the columns the stream gave a table of another
    /// stream.
    /// </summary>
    public IReadOnlyList<SchemaColumnName> AddedColumns { get; init; } = [];

    /// <summary>
    /// The dump tool's command line, program first, when it is not the provider's default (PostgreSQL:
    /// <c>pg_dump</c> from the path). Useful to run the server's own <c>pg_dump</c> in its container:
    /// <c>["docker", "exec", "-e", "PGUSER", "-e", "PGPASSWORD", "-e", "PGDATABASE", "db", "pg_dump"]</c>; the connection
    /// reaches the tool as <c>PGHOST</c>, <c>PGPORT</c>, <c>PGUSER</c>, <c>PGPASSWORD</c> and <c>PGDATABASE</c>.
    /// </summary>
    public IReadOnlyList<string>? Tool { get; init; }
}
