using Microsoft.Extensions.Configuration;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// The master keys of a key ring in the database (ADR-0261), from the configuration section <c>Elarion:KeyRing</c>
/// (<c>Elarion__KeyRing__MasterKey</c> as an environment variable) or from code; configuration wins over code, so an
/// operator changes the master key without a release.
/// </summary>
/// <remarks>
/// The application's command makes a master key: <c>dotnet run -- key-ring new-master-key</c>. The host accepts no other
/// text. Keep it where the database's backups are not: whoever has both reads every secret the application stored, and
/// without it nobody does.
/// </remarks>
public sealed class KeyRingOptions {
    /// <summary>The configuration section the options are read from.</summary>
    public const string SectionName = "Elarion:KeyRing";

    /// <summary>
    /// The master key every entry of the key ring is encrypted under. Outside Development a host without one refuses to
    /// start, unless it configured another place for its key ring; in Development it leaves the key ring on the machine, where
    /// Data Protection keeps it by default.
    /// </summary>
    public string? MasterKey { get; set; }

    /// <summary>
    /// The master key before this one, while it is being changed: the host reads and writes every entry under both. Leave it
    /// out again once every node runs with the new one, then run <c>key-ring retire-master-key</c>.
    /// </summary>
    public string? PreviousMasterKey { get; set; }

    /// <summary>Whether the host asked for the key ring in the database by a call, and not only by the package reference.</summary>
    internal bool IsAskedFor { get; set; }

    internal void ReadFrom(IConfiguration section) {
        if (section[nameof(MasterKey)] is { } master && !string.IsNullOrWhiteSpace(master)) MasterKey = master;
        if (section[nameof(PreviousMasterKey)] is { } previous && !string.IsNullOrWhiteSpace(previous)) PreviousMasterKey = previous;
    }
}
