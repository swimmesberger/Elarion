using System.Reflection;
using System.Text;

namespace Elarion.Migrations;

/// <summary>
/// Reads migration scripts from assembly manifest resources (AOT-safe, no filesystem). Validation is
/// fail-closed and total: within the configured scope every <c>.sql</c> resource must parse — nothing is
/// silently skipped — and all problems are collected, not just the first.
/// </summary>
internal static class MigrationScriptDiscovery {
    /// <summary>The directive that names one EF Core migration a baseline script stands for (ADR-0330).</summary>
    internal const string EntityFrameworkMigrationDirective = "ef-migration";

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static MigrationStepSet Discover(IReadOnlyList<MigrationScriptSource> sources) {
        var errors = new List<MigrationValidationError>();
        var scripts = new List<MigrationStep>();
        var seenResources = new HashSet<(Assembly Assembly, string ResourceName)>();

        foreach (var source in sources) {
            var names = source.Assembly.GetManifestResourceNames()
                .Where(name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                               && (source.ResourceNamePrefix is null ||
                                   name.StartsWith(source.ResourceNamePrefix, StringComparison.Ordinal)))
                .Order(StringComparer.Ordinal);

            foreach (var resourceName in names) {
                if (!seenResources.Add((source.Assembly, resourceName))) continue;

                var script = TryRead(source.Assembly, resourceName, errors);
                if (script is not null) scripts.Add(script);
            }
        }

        return new MigrationStepSet { Steps = scripts, Errors = errors };
    }

    private static ScriptMigrationStep? TryRead(Assembly assembly, string resourceName,
        List<MigrationValidationError> errors) {
        var scriptName = ExtractFileName(resourceName);
        if (!TryParseScriptName(scriptName, out var version, out var description, out var isBaseline,
                out var nameError)) {
            errors.Add(new MigrationValidationError { StepName = resourceName, Message = nameError });
            return null;
        }

        string content;
        using (var stream = assembly.GetManifestResourceStream(resourceName)!)
        using (var memory = new MemoryStream()) {
            stream.CopyTo(memory);
            try {
                content = StrictUtf8.GetString(memory.GetBuffer().AsSpan(0, (int)memory.Length));
            }
            catch (DecoderFallbackException) {
                errors.Add(new MigrationValidationError {
                    StepName = resourceName,
                    Message = $"Migration script resource '{resourceName}' is not valid UTF-8."
                });
                return null;
            }
        }

        var normalized = MigrationChecksum.Normalize(content);
        if (!TryParseDirectives(normalized, out var noTransaction, out var efMigrations, out var directiveError)) {
            errors.Add(new MigrationValidationError
                { StepName = resourceName, Message = $"Migration script '{resourceName}': {directiveError}" });
            return null;
        }

        if (efMigrations.Count > 0 && !isBaseline) {
            errors.Add(new MigrationValidationError {
                StepName = resourceName,
                Message = $"Migration script '{resourceName}' carries '-- elarion: {EntityFrameworkMigrationDirective}', which "
                          + "names what a baseline script stands for; only a 'B{version}__{description}.sql' script can have it."
            });
            return null;
        }

        var sql = normalized;
        if (isBaseline) {
            if (noTransaction) {
                errors.Add(new MigrationValidationError {
                    StepName = resourceName,
                    Message = $"Baseline script '{resourceName}' carries '-- elarion: no-transaction'. A baseline "
                              + "script always runs in one transaction with its history row: a half-applied baseline "
                              + "would leave a database that no later run can repair."
                });
                return null;
            }

            if (!TryRemoveDumpClientLines(normalized, out sql, out var clientLineError)) {
                errors.Add(new MigrationValidationError
                    { StepName = resourceName, Message = $"Baseline script '{resourceName}': {clientLineError}" });
                return null;
            }
        }

        return new ScriptMigrationStep {
            ResourceName = resourceName,
            SourceAssembly = assembly,
            ScriptName = scriptName,
            ParsedVersion = version,
            ScriptDescription = description,
            Sql = sql,
            // Over the file as it is, so the recorded checksum is the checksum of the file in the repository.
            ContentChecksum = MigrationChecksum.Compute(normalized),
            NoTransaction = noTransaction,
            IsBaseline = isBaseline,
            EntityFrameworkMigrations = efMigrations
        };
    }

    /// <summary>
    /// Removes the two client lines <c>pg_dump</c> writes into a plain-format dump, <c>\restrict &lt;key&gt;</c> and
    /// <c>\unrestrict &lt;key&gt;</c>: they are <c>psql</c> meta-commands, which no server accepts, and the key is
    /// random per dump. Any other line that starts with a backslash is a meta-command the runner cannot run, so it
    /// fails validation instead of failing half-way through a run (spec 0012, FR-013).
    /// </summary>
    internal static bool TryRemoveDumpClientLines(string normalizedSql, out string sql, out string error) {
        error = "";
        var lines = normalizedSql.Split('\n');
        var kept = new List<string>(lines.Length);
        for (var i = 0; i < lines.Length; i++) {
            var line = lines[i];
            if (!line.StartsWith('\\')) {
                kept.Add(line);
                continue;
            }

            if (line.StartsWith("\\restrict ", StringComparison.Ordinal)
                || line.StartsWith("\\unrestrict ", StringComparison.Ordinal))
                continue;

            sql = normalizedSql;
            error = $"line {i + 1} is a client command ('{line.Split(' ')[0]}') that the migration runner cannot "
                    + "run. Write the script with 'pg_dump --schema-only' in plain format, or remove the line.";
            return false;
        }

        sql = string.Join('\n', kept);
        return true;
    }

    /// <summary>
    /// The script file name is the resource name's last dot-segment plus the <c>.sql</c> suffix — folder
    /// paths become dot-separated namespaces in manifest resource names. Consequence: version segments in
    /// file names are separated by single underscores (<c>V1_2__desc.sql</c> for version 1.2), never dots.
    /// </summary>
    internal static string ExtractFileName(string resourceName) {
        var stem = resourceName[..^".sql".Length];
        var lastDot = stem.LastIndexOf('.');
        return (lastDot < 0 ? stem : stem[(lastDot + 1)..]) + ".sql";
    }

    internal static bool TryParseScriptName(string scriptName, out MigrationVersion? version, out string description,
        out bool isBaseline, out string error) {
        version = null;
        description = "";
        isBaseline = false;
        error = "";
        var stem = scriptName[..^".sql".Length];

        if (stem.StartsWith("R__", StringComparison.Ordinal)) {
            var descriptionPart = stem["R__".Length..];
            if (descriptionPart.Length == 0) {
                error = $"Migration script '{scriptName}' has an empty description; expected 'R__{{description}}.sql'.";
                return false;
            }

            description = descriptionPart.Replace('_', ' ');
            return true;
        }

        if (stem.StartsWith('V') || stem.StartsWith('B')) {
            var prefix = stem[0];
            var separator = stem.IndexOf("__", StringComparison.Ordinal);
            if (separator <= 1 || separator + 2 >= stem.Length) {
                error = $"Migration script '{scriptName}' does not match '{prefix}{{version}}__{{description}}.sql'.";
                return false;
            }

            var versionPart = stem[1..separator];
            if (!MigrationVersion.TryParse(versionPart, out version)) {
                error =
                    $"Migration script '{scriptName}' has an invalid version '{versionPart}'; expected numeric segments separated by '_' (e.g. '{prefix}20260713093000__…' or '{prefix}1_2__…').";
                return false;
            }

            description = stem[(separator + 2)..].Replace('_', ' ');
            isBaseline = prefix == 'B';
            return true;
        }

        error =
            $"Migration script '{scriptName}' does not match 'V{{version}}__{{description}}.sql', 'B{{version}}__{{description}}.sql' or 'R__{{description}}.sql'. "
            + "Every .sql resource in a configured script source must be a migration script (fail-closed; nothing is skipped).";
        return false;
    }

    /// <summary>
    /// Scans the leading comment block (before the first SQL line) for <c>-- elarion: {directive}</c>
    /// lines. An unknown directive is an error — a typo silently ignored would change transaction
    /// semantics without anyone noticing.
    /// </summary>
    internal static bool TryParseDirectives(string normalizedSql, out bool noTransaction,
        out IReadOnlyList<string> entityFrameworkMigrations, out string error) {
        noTransaction = false;
        var efMigrations = new List<string>();
        entityFrameworkMigrations = efMigrations;
        error = "";

        foreach (var rawLine in normalizedSql.Split('\n')) {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (!line.StartsWith("--", StringComparison.Ordinal)) break;

            var comment = line[2..].Trim();
            if (!comment.StartsWith("elarion:", StringComparison.OrdinalIgnoreCase)) continue;

            var directive = comment["elarion:".Length..].Trim();
            if (string.Equals(directive, "no-transaction", StringComparison.OrdinalIgnoreCase)) {
                noTransaction = true;
                continue;
            }

            var words = directive.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (words is [var name, var id]
                && string.Equals(name, EntityFrameworkMigrationDirective, StringComparison.OrdinalIgnoreCase)) {
                efMigrations.Add(id);
                continue;
            }

            error = $"unknown directive '-- elarion: {directive}'; supported: 'no-transaction' and, in a baseline script, "
                    + $"'{EntityFrameworkMigrationDirective} {{id}}'.";
            return false;
        }

        return true;
    }
}
