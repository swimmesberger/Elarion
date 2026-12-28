using Elarion.Abstractions;
using Elarion.Abstractions.Connections;

namespace Elarion.ClientCommands;

/// <summary>The errors of <see cref="ClientCommandErrorCodes"/>.</summary>
internal static class ClientCommandErrors {
    public static AppError Full => AppError.Conflict(
        $"The client has {ClientCommandLimits.MaxOpen} open commands already.", ClientCommandErrorCodes.CommandsFull);

    public static AppError NotFound => AppError.NotFound("The command does not exist.", ClientCommandErrorCodes.CommandNotFound);

    public static AppError Sent => AppError.Conflict(
        "The command was sent already and cannot be cancelled.", ClientCommandErrorCodes.CommandSent);

    public static AppError Open => AppError.Conflict("The command has not ended.", ClientCommandErrorCodes.CommandOpen);

    public static AppError Unsuccessful(ClientCommandState state, string? error) {
        return AppError.Conflict(error is null ? $"The command has no result: it is {state}." : $"The command failed: {error}",
            ClientCommandErrorCodes.CommandUnsuccessful);
    }

    public static AppError ReportInvalid(string what) {
        return AppError.Validation(what, ClientCommandErrorCodes.ReportInvalid);
    }
}
