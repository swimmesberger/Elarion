namespace Elarion.Abstractions.Connections;

/// <summary>The codes of <see cref="IClientCommands"/> and <see cref="IClientCommandInbox"/>.</summary>
public static class ClientCommandErrorCodes {
    /// <summary>The principal has <see cref="ClientCommandLimits.MaxOpen"/> open commands already.</summary>
    public const string CommandsFull = "client.commands_full";

    /// <summary>The caller sees no command with this id.</summary>
    public const string CommandNotFound = "client.command_not_found";

    /// <summary>The command was sent or has ended, so it cannot be cancelled.</summary>
    public const string CommandSent = "client.command_sent";

    /// <summary>The command has not ended, so it has no result yet.</summary>
    public const string CommandOpen = "client.command_open";

    /// <summary>The command failed, expired or was cancelled, so it has no result.</summary>
    public const string CommandUnsuccessful = "client.command_unsuccessful";

    /// <summary>What a client reported about a command cannot be accepted.</summary>
    public const string ReportInvalid = "client.report_invalid";
}
