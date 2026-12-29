namespace Elarion.DataProtection.PostgreSql;

/// <summary>Why the key ring cannot be used, so the start and the commands can tell the cases apart.</summary>
internal enum KeyRingFailure {
    /// <summary>The master key is missing or not one, or the registration was replaced.</summary>
    Configuration,

    /// <summary>The table is not there yet: the migrations did not run.</summary>
    TableMissing,

    /// <summary>An entry does not open, or belongs to another application name or a newer version.</summary>
    Unreadable
}

/// <summary>
/// The key ring in the database cannot be used. Its message names ids of master keys and entries, never a master key or the
/// content of an entry (FR-018).
/// </summary>
internal sealed class KeyRingException(KeyRingFailure failure, string message, Exception? inner = null)
    : InvalidOperationException(message, inner) {
    public KeyRingFailure Failure { get; } = failure;
}
