using System.Text.Json;
using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Connections;

/// <summary>
/// Tells the client of a principal to do something once, and says what became of it (spec 0144, ADR-0293). A command is a row in
/// the caller's unit of work: the client gets it when the caller commits, and never when it rolls back.
/// </summary>
/// <remarks>
/// <para>
/// A command belongs to a principal in a tenant, the caller's. A caller in a tenant reads and cancels the commands of that
/// tenant; one in no tenant or in the system scope those of every tenant in the database.
/// </para>
/// <para>
/// Nobody checks that such a principal exists: a command to a wrong id expires. To ask a client that is connected now, and wait
/// for the answer, use <see cref="IClientCalls"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var sent = await commands.SendAsync(kiosk.PrincipalId, new UpdateKiosk("4.2"), cancellationToken: ct);
/// if (!sent.IsSuccess) return sent.Error;
/// </code>
/// </example>
[UsesCapability(ElarionCapability.ClientCommands)]
public interface IClientCommands {
    /// <summary>
    /// Sends a command. The client gets it at once when it watches, else when it next asks, and never after it expired. Its end
    /// is published as <see cref="ClientCommandEnded"/>.
    /// </summary>
    /// <returns>
    /// The command's id, or <see cref="ClientCommandErrorCodes.CommandsFull"/> when <see cref="ClientCommandLimits.MaxOpen"/>
    /// commands of the principal are open.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The arguments are larger than <see cref="ClientCommandLimits.MaxBytes"/>, or a caller in a tenant names another one.
    /// </exception>
    ValueTask<Result<Guid>> SendAsync(string principalId, IClientCommand command, ClientCommandOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>Reads a command; null when the caller sees none with this id.</summary>
    ValueTask<SentClientCommand?> FindAsync(Guid commandId, CancellationToken cancellationToken = default);

    /// <summary>The result of a command that succeeded, in the type its declaration names.</summary>
    /// <returns>
    /// <see cref="ClientCommandErrorCodes.CommandNotFound"/>, <see cref="ClientCommandErrorCodes.CommandOpen"/> while it has not
    /// ended, or <see cref="ClientCommandErrorCodes.CommandUnsuccessful"/> with the client's error when it failed, expired or was
    /// cancelled.
    /// </returns>
    /// <exception cref="JsonException">What the client sent is not of the type.</exception>
    ValueTask<Result<TResult>> GetResultAsync<TResult>(Guid commandId, CancellationToken cancellationToken = default);

    /// <summary>Lists the commands of a principal, the newest first.</summary>
    ValueTask<ClientCommandPage> ListAsync(string principalId, ClientCommandQuery? query = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels a command that was not sent yet; fails with <see cref="ClientCommandErrorCodes.CommandNotFound"/>, or with
    /// <see cref="ClientCommandErrorCodes.CommandSent"/> for any other.
    /// </summary>
    ValueTask<Result<SentClientCommand>> CancelAsync(Guid commandId, CancellationToken cancellationToken = default);
}
