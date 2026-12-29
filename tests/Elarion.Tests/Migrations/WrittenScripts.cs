using Elarion.Migrations;

namespace Elarion.Tests.Migrations;

/// <summary>
/// Scripts of the application's stream given by name and text, read as an embedded script is, so that a test can go on
/// with a file a command wrote.
/// </summary>
internal sealed class WrittenScripts(params (string FileName, string Text)[] scripts) : IMigrationStepSource {
    public MigrationStepSet Discover(IServiceProvider services) {
        return new MigrationStepSet { Steps = [.. scripts.Select(script => Step(script.FileName, script.Text))] };
    }

    private static ScriptMigrationStep Step(string fileName, string text) {
        if (!MigrationScriptDiscovery.TryParseScriptName(fileName, out var version, out var description, out var baseline, out var error))
            throw new ArgumentException(error, nameof(fileName));
        var normalized = MigrationChecksum.Normalize(text);
        if (!MigrationScriptDiscovery.TryRemoveDumpClientLines(normalized, out var sql, out error))
            throw new ArgumentException(error, nameof(text));

        return new ScriptMigrationStep {
            ResourceName = fileName,
            ScriptName = fileName,
            ParsedVersion = version,
            ScriptDescription = description,
            Sql = baseline ? sql : normalized,
            ContentChecksum = MigrationChecksum.Compute(normalized),
            NoTransaction = false,
            IsBaseline = baseline
        };
    }
}
