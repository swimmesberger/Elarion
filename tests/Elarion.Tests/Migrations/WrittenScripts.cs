using Elarion.Migrations;

namespace Elarion.Tests.Migrations;

/// <summary>
/// Scripts given by name and text, read as an embedded script is, so that a test can go on with a file a command wrote.
/// They are the application's, or those of the stream whose scope is <see cref="Scope"/>.
/// </summary>
internal sealed class WrittenScripts(params (string FileName, string Text)[] scripts) : IMigrationStepSource {
    /// <summary>The scope of the stream the scripts belong to; <see langword="null"/> for the application's stream.</summary>
    public MigrationStreamScope? Scope { get; init; }

    public MigrationStepSet Discover(IServiceProvider services) {
        return new MigrationStepSet { Steps = [.. scripts.Select(script => Step(script.FileName, script.Text))] };
    }

    private ScriptMigrationStep Step(string fileName, string text) {
        if (!MigrationScriptDiscovery.TryParseScriptName(fileName, out var version, out var description, out var baseline, out var error))
            throw new ArgumentException(error, nameof(fileName));
        var normalized = MigrationChecksum.Normalize(text);
        if (!MigrationScriptDiscovery.TryRemoveDumpClientLines(normalized, out var sql, out error))
            throw new ArgumentException(error, nameof(text));
        if (!MigrationScriptDiscovery.TryParseDirectives(normalized, out _, out var efMigrations, out error))
            throw new ArgumentException(error, nameof(text));

        return new ScriptMigrationStep {
            ResourceName = Scope is null ? fileName : Scope.Namespace + "." + fileName,
            SourceAssembly = Scope?.Assembly,
            ScriptName = fileName,
            ParsedVersion = version,
            ScriptDescription = description,
            Sql = baseline ? sql : normalized,
            ContentChecksum = MigrationChecksum.Compute(normalized),
            NoTransaction = false,
            IsBaseline = baseline,
            EntityFrameworkMigrations = efMigrations
        };
    }
}
