using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Connections;

/// <summary>
/// The client's side of <see cref="IClientCommands"/>, for whoever serves the client: the codec of its connection, or an
/// operation it calls. A principal gets its commands one at a time, in the order in which they were committed, and the next one
/// when the one before has ended.
/// </summary>
/// <remarks>
/// <para>
/// Every call is about a principal of the store the scope is in. The caller answers for the principal: it is the authenticated one of
/// the connection or the request, never one the client names.
/// </para>
/// <para>
/// A command that was given out is given out again, under the same id, until its outcome is reported or its time is over. A
/// client therefore remembers the id and the outcome of the last command it did, and reports that again instead of doing it
/// twice. Two connections of one principal that both ask get the same command, so a command is for a principal that stands for
/// one program; <c>SingleConnectionPerPrincipal</c> of the endpoint keeps one connection per node.
/// </para>
/// </remarks>
[UsesCapability(ElarionCapability.ClientCommands)]
public interface IClientCommandInbox {
    /// <summary>
    /// The command that is next for the principal, or null. It is noted as <see cref="ClientCommandState.Sent"/> in the
    /// caller's unit of work.
    /// </summary>
    ValueTask<ClientCommandToRun?> TakeAsync(string principalId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The commands of the principal as they become the next one, whichever node they are sent on, beginning with the one that is
    /// next now.
    /// </summary>
    /// <remarks>
    /// It works outside the caller's unit of work, in the store the scope is in when it calls, and holds no database
    /// connection while it waits. A database that fails is logged and asked again. The stream has no end of its own: pass the
    /// token of the connection, whose cancellation ends it with an <see cref="OperationCanceledException"/>.
    /// </remarks>
    /// <example>
    /// <code>
    /// await foreach (var command in inbox.WatchAsync(principalId, ct)) await SendAsync(command, ct);
    /// </code>
    /// </example>
    IAsyncEnumerable<ClientCommandToRun> WatchAsync(string principalId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes what the client says about a command it got, over any connection or operation, in the caller's unit of work.
    /// </summary>
    /// <returns>
    /// The command as it is now when the report changed it, or null when it changed nothing: the command has ended, was reported
    /// so before, or is no command of this principal. <see cref="ClientCommandErrorCodes.ReportInvalid"/> for a report that
    /// cannot be accepted.
    /// </returns>
    ValueTask<Result<SentClientCommand?>> ReportAsync(string principalId, ClientCommandReport report,
        CancellationToken cancellationToken = default);
}
