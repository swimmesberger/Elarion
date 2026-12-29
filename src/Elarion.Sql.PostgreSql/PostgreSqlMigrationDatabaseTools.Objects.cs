using System.Text;
using System.Text.RegularExpressions;
using Elarion.Migrations;

namespace Elarion.Sql.PostgreSql;

// Which stream a part of a dump belongs to. pg_dump takes no option that leaves a function or a type out or picks one, and
// with a table it also leaves out the index another stream put on it, so the dump's text is filtered by the comment pg_dump
// writes before each entry. The names come from pg_dump too: every kind it knows is covered, and none has to be spelled a
// second time from the catalog.
internal sealed partial class PostgreSqlMigrationDatabaseTools {
    public async Task<IReadOnlyList<SchemaObject>> DescribeObjectsAsync(SchemaDumpOptions options,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(options);
        var objects = ObjectsOf(await RunDumpToolAsync(options, cancellationToken));
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var checks = await ReadChecksAsync(connection, null, cancellationToken);
        // The histories are no entries, and their checks belong to no stream.
        var tables = objects.Where(entry => entry.Kind == "TABLE").Select(entry => entry.Name).ToHashSet();
        return [.. objects.Concat(checks.Where(check => tables.Contains(check.Table)).Select(check => check.Entry)).Distinct()];
    }

    /// <summary>
    /// The entries of a script. An extension is none: its statement does nothing where the extension exists, and what a
    /// stream creates may need it whichever stream was first.
    /// </summary>
    internal static IReadOnlyList<SchemaObject> ObjectsOf(string script) {
        return [.. DumpEntry().Matches(script).Select(Named).Where(entry => entry.Kind is not ("" or "EXTENSION"))];
    }

    /// <summary>The script without the entries of <paramref name="objects"/>.</summary>
    internal static string WithoutObjects(string script, IReadOnlyCollection<SchemaObject> objects) {
        if (objects.Count == 0) return script;

        var excluded = objects.ToHashSet();
        var kept = new StringBuilder(script.Length);
        var position = 0;
        var leavesOut = false;
        foreach (Match entry in DumpEntry().Matches(script)) {
            var header = entry.Groups["header"].Index;
            if (!leavesOut) kept.Append(script, position, entry.Index - position);
            // A SET before an entry holds for every entry after it, so it stays when its own entry goes.
            kept.Append(script, entry.Index, header - entry.Index);
            position = header;
            leavesOut = excluded.Contains(Named(entry));
        }

        if (!leavesOut) kept.Append(script, position, script.Length - position);
        return kept.ToString();
    }

    private static SchemaObject Named(Match entry) {
        var schema = entry.Groups["schema"].Value;
        return new SchemaObject(entry.Groups["kind"].Value,
            new SchemaObjectName(schema == "-" ? null : schema, entry.Groups["name"].Value));
    }

    /// <summary>
    /// The start of an entry, <c>-- Name: people; Type: TABLE; Schema: public; Owner: -</c> between two empty comment
    /// lines, with the settings before it, or the end of the dump, which has no kind. An entry in no schema has the
    /// schema <c>-</c>.
    /// </summary>
    [GeneratedRegex(
        @"(?:^SET [^\n]+;\n\n)*(?<header>^--\n-- (?:Name: (?<name>[^\n]*); Type: (?<kind>[A-Z ]+); Schema: (?<schema>[^\n]*); Owner: [^\n]*|PostgreSQL database dump complete)\n--\n)",
        RegexOptions.Multiline)]
    private static partial Regex DumpEntry();
}
