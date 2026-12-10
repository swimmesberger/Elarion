namespace Elarion.Migrations;

/// <summary>
/// The history contains an unresolved failed migration (a <c>-- elarion: no-transaction</c> script that
/// failed half-applied), so the run fails closed. Resolve it deliberately with
/// <see cref="IMigrationRunner.ResolveFailedAsync"/> — <see cref="ResolveAction.Retry"/> after fixing the
/// script, or <see cref="ResolveAction.MarkApplied"/> after completing the change by hand.
/// </summary>
public sealed class MigrationFailedStateException : MigrationException {
    /// <summary>Creates the exception for the given failed migration.</summary>
    public MigrationFailedStateException(string version, string stepName, string message, string? stream = null)
        : base(message) {
        Version = version;
        StepName = stepName;
        Stream = stream;
    }

    /// <summary>The version of the failed migration — the argument for <see cref="IMigrationRunner.ResolveFailedAsync"/>.</summary>
    public string Version { get; }

    /// <summary>The file name of the failed script.</summary>
    public string StepName { get; }

    /// <summary>
    /// The stream whose history holds the failed row — the <c>stream</c> argument for
    /// <see cref="IMigrationRunner.ResolveFailedAsync"/>; <see langword="null"/> for the application's stream.
    /// </summary>
    public string? Stream { get; }
}
