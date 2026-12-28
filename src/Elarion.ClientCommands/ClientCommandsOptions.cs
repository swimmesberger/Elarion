namespace Elarion.ClientCommands;

/// <summary>How the application keeps its client commands.</summary>
public sealed class ClientCommandsOptions {
    /// <summary>How long a command is kept after it ended, 90 days unless set.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(90);

    internal void Validate() {
        if (Retention <= TimeSpan.Zero) throw new ArgumentException("Retention must be positive.", nameof(Retention));
    }
}
