using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.StoreLoop;

namespace Elarion.ClientCommands;

/// <summary>The rules of <see cref="IClientCommandInbox"/>.</summary>
internal sealed class ClientCommandInbox(
    ICommandLedger<ClientCommandLayer> ledger,
    ClientCommandWatches watches,
    TimeProvider time,
    IServiceProvider services) : IClientCommandInbox {
    /// <inheritdoc />
    public async ValueTask<ClientCommandToRun?> TakeAsync(string principalId, CancellationToken cancellationToken = default) {
        var now = CommandTimes.Now(time);
        var next = await ledger.TakeAsync(ClientCommandPrincipals.InScope(services, principalId), now, cancellationToken)
            .ConfigureAwait(false);
        // In its last seconds only an outcome is waited for.
        return next.Command is { } command && now < command.ExpiresAt ? command.ToRun() : null;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ClientCommandToRun> WatchAsync(string principalId, CancellationToken cancellationToken = default) {
        return watches.WatchAsync(StoreOfScope.KeyOf(services), ClientCommandPrincipals.InScope(services, principalId), cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<Result<SentClientCommand?>> ReportAsync(string principalId, ClientCommandReport report,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(report);
        var principal = ClientCommandPrincipals.InScope(services, principalId);
        if (Problem(report) is { } problem) return ClientCommandErrors.ReportInvalid(problem);

        var now = CommandTimes.Now(time);
        var changed = report.State == ClientCommandState.Running
            ? await ledger.RunAsync(report.Id, principal, now, cancellationToken).ConfigureAwait(false)
            : await ledger.EndAsync(report.Id, principal, report.State,
                report.State == ClientCommandState.Succeeded ? report.Result?.GetRawText() : null,
                report.State == ClientCommandState.Failed ? report.Error : null, now, cancellationToken).ConfigureAwait(false);
        return Result<SentClientCommand?>.Success(changed?.ToSent());
    }

    private static string? Problem(ClientCommandReport report) {
        if (report.State is not (ClientCommandState.Running or ClientCommandState.Succeeded or ClientCommandState.Failed))
            return "A client reports a command as Running, Succeeded or Failed.";
        if (report.Error is { } error && (error.Length > ClientCommandLimits.MaxErrorLength || error.Contains('\0')))
            return $"The error of a command is text of at most {ClientCommandLimits.MaxErrorLength} characters.";
        return report.Result is { } result && (result.ValueKind == JsonValueKind.Undefined
                                               || Encoding.UTF8.GetByteCount(result.GetRawText()) > ClientCommandLimits.MaxBytes)
            ? "The result of a command is JSON of at most 16 KB."
            : null;
    }
}
