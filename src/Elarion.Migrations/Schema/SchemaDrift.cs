using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>
/// The drift check against a live database (ADR-0150): compares a <see cref="SchemaSnapshot"/> with the schema a
/// database's catalog describes. <c>db status</c> runs it once nothing is pending; a test or a health check calls
/// <see cref="CheckAsync"/>. What it compares: the tables and views, their columns' types, nullability, identity and
/// computed columns, the primary keys and unique keys, the values a <c>CHECK (… IN (…))</c> allows, and the enum
/// types. Defaults and comments are not compared: their text differs between server versions.
/// </summary>
public static partial class SchemaDrift {
    /// <summary>
    /// Describes the database the application's services point at and compares it with <paramref name="snapshot"/>.
    /// The services need the migration plan (<c>AddElarionMigrations</c>) and a provider (<c>AddElarionPostgreSql</c>,
    /// <c>AddElarionSqlite</c>).
    /// </summary>
    /// <returns>Every difference, empty when the database matches the snapshot.</returns>
    public static async Task<IReadOnlyList<SchemaDifference>> CheckAsync(IServiceProvider services,
        SchemaSnapshot snapshot, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(snapshot);
        var runner = services.GetRequiredService<IMigrationRunner>();
        var tools = services.GetRequiredService<IMigrationDatabaseTools>();
        // On a store per tenant the configured database is the catalog, which holds the tables of the catalog's streams
        // only; the snapshot describes both sets (ADR-0160).
        return await CheckDatabaseAsync(tools, runner.DescribePlan(), snapshot, runner is CatalogFirstMigrationRunner,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Describes the database <paramref name="tools"/> act on and compares it with <paramref name="snapshot"/>; with
    /// <paramref name="onlyThePlansTables"/>, with the snapshot's tables of <paramref name="plan"/>'s streams only, for a
    /// database that holds one set of steps (the catalog, a tenant's store; ADR-0166).
    /// </summary>
    internal static async Task<IReadOnlyList<SchemaDifference>> CheckDatabaseAsync(IMigrationDatabaseTools tools,
        IReadOnlyList<MigrationStreamInfo> plan, SchemaSnapshot snapshot, bool onlyThePlansTables,
        CancellationToken cancellationToken) {
        var live = await tools.DescribeAsync(
            new SchemaDescribeOptions { ExcludedHistories = [.. plan.Select(s => s.History)] },
            cancellationToken).ConfigureAwait(false);

        if (onlyThePlansTables) {
            var streams = plan.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            snapshot = snapshot with { Tables = [.. snapshot.Tables.Where(t => streams.Contains(t.Stream))] };
        }

        return Compare(snapshot, live);
    }

    /// <summary>The differences between the schema <paramref name="expected"/> describes and <paramref name="actual"/>.</summary>
    public static IReadOnlyList<SchemaDifference> Compare(SchemaSnapshot expected, SchemaSnapshot actual) {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        var differences = new List<SchemaDifference>();

        foreach (var table in expected.Tables) {
            var other = actual.Tables.FirstOrDefault(t => SameTable(t, table));
            if (other is null) {
                differences.Add(new SchemaDifference(table.QualifiedName, $"{Kind(table)} {table.QualifiedName} is missing from the database."));
                continue;
            }

            CompareTable(table, other, differences);
        }

        foreach (var table in actual.Tables)
            if (!expected.Tables.Any(t => SameTable(t, table)))
                differences.Add(new SchemaDifference(table.QualifiedName,
                    $"{Kind(table)} {table.QualifiedName} is in the database but not in the snapshot."));

        foreach (var type in expected.Enums) {
            var other = actual.Enums.FirstOrDefault(e => SchemaNames.Same(e.Schema, type.Schema) && SchemaNames.Same(e.Name, type.Name));
            var name = type.Schema is null ? type.Name : type.Schema + "." + type.Name;
            if (other is null)
                differences.Add(new SchemaDifference(name, $"enum type {name} is missing from the database."));
            else if (!other.Labels.SequenceEqual(type.Labels, StringComparer.Ordinal))
                differences.Add(new SchemaDifference(name,
                    $"enum type {name} has the labels {List(other.Labels)} in the database, {List(type.Labels)} in the snapshot."));
        }

        foreach (var type in actual.Enums)
            if (!expected.Enums.Any(e => SchemaNames.Same(e.Schema, type.Schema) && SchemaNames.Same(e.Name, type.Name))) {
                var name = type.Schema is null ? type.Name : type.Schema + "." + type.Name;
                differences.Add(new SchemaDifference(name, $"enum type {name} is in the database but not in the snapshot."));
            }

        return differences;
    }

    private static void CompareTable(SchemaTable expected, SchemaTable actual, List<SchemaDifference> differences) {
        var name = expected.QualifiedName;
        if (expected.Kind != actual.Kind)
            differences.Add(new SchemaDifference(name, $"{name} is a {Kind(actual)} in the database, a {Kind(expected)} in the snapshot."));

        foreach (var column in expected.Columns) {
            var other = actual.FindColumn(column.Name);
            if (other is null) {
                differences.Add(new SchemaDifference(name, $"column {name}.{column.Name} is missing from the database."));
                continue;
            }

            if (!string.Equals(column.Type, other.Type, StringComparison.OrdinalIgnoreCase))
                differences.Add(new SchemaDifference(name,
                    $"column {name}.{column.Name} has the type {Show(other.Type)} in the database, {Show(column.Type)} in the snapshot."));
            if (column.Nullable != other.Nullable && expected.Kind == SchemaTableKind.Table)
                differences.Add(new SchemaDifference(name,
                    $"column {name}.{column.Name} is {Null(other.Nullable)} in the database, {Null(column.Nullable)} in the snapshot."));
            if (column.Identity != other.Identity)
                differences.Add(new SchemaDifference(name,
                    $"column {name}.{column.Name} is {(other.Identity ? "" : "not ")}an identity column in the database, {(column.Identity ? "" : "not ")}in the snapshot."));
            if (column.Generated != other.Generated)
                differences.Add(new SchemaDifference(name,
                    $"column {name}.{column.Name} is {(other.Generated ? "" : "not ")}computed in the database, {(column.Generated ? "" : "not ")}in the snapshot."));
            if (!SameValues(column.Values, other.Values))
                differences.Add(new SchemaDifference(name,
                    $"column {name}.{column.Name} allows {Values(other.Values)} in the database, {Values(column.Values)} in the snapshot."));
        }

        foreach (var column in actual.Columns)
            if (expected.FindColumn(column.Name) is null)
                differences.Add(new SchemaDifference(name, $"column {name}.{column.Name} is in the database but not in the snapshot."));

        if (!SameNames(expected.PrimaryKey, actual.PrimaryKey))
            differences.Add(new SchemaDifference(name,
                $"{name} has the primary key {Key(actual.PrimaryKey)} in the database, {Key(expected.PrimaryKey)} in the snapshot."));

        foreach (var key in expected.UniqueKeys)
            if (!actual.UniqueKeys.Any(k => SameNames(k, key)))
                differences.Add(new SchemaDifference(name, $"{name} lacks the unique key {Key(key)} in the database."));

        foreach (var key in actual.UniqueKeys)
            if (!expected.UniqueKeys.Any(k => SameNames(k, key)))
                differences.Add(new SchemaDifference(name, $"{name} has the unique key {Key(key)} in the database but not in the snapshot."));
    }

    private static bool SameTable(SchemaTable left, SchemaTable right) {
        return SchemaNames.Same(left.Schema, right.Schema) && SchemaNames.Same(left.Name, right.Name);
    }

    private static bool SameNames(IReadOnlyList<string> left, IReadOnlyList<string> right) {
        return left.Count == right.Count && left.Zip(right).All(pair => SchemaNames.Same(pair.First, pair.Second));
    }

    private static bool SameValues(IReadOnlyList<string>? left, IReadOnlyList<string>? right) {
        if (left is null || right is null) return left is null && right is null;

        return left.Order(StringComparer.Ordinal).SequenceEqual(right.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    private static string Kind(SchemaTable table) => table.Kind == SchemaTableKind.View ? "view" : "table";

    private static string Null(bool nullable) => nullable ? "nullable" : "NOT NULL";

    private static string Show(string type) => type.Length == 0 ? "(none)" : type;

    private static string Key(IReadOnlyList<string> columns) => columns.Count == 0 ? "(none)" : "(" + string.Join(", ", columns) + ")";

    private static string List(IReadOnlyList<string> values) => "(" + string.Join(", ", values) + ")";

    private static string Values(IReadOnlyList<string>? values) => values is null ? "any value" : List(values);
}

/// <summary>One difference the drift check found between a snapshot and a database.</summary>
/// <param name="Object">The table, view or type it concerns, as a statement names it.</param>
/// <param name="Message">What differs, naming the database's side first.</param>
public sealed record SchemaDifference(string Object, string Message) {
    /// <inheritdoc />
    public override string ToString() {
        return Message;
    }
}
