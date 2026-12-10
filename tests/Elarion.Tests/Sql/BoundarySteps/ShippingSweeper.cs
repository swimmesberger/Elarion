using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Elarion.Tests.SqlMapping.BoundarySteps.Shipping;

/// <summary>
/// A hosted service of the Shipping module of the module boundary tests (ADR-0181): its loop, and a timer it starts, each
/// open a scope and read, through the scope's SQL session, the role they run as, Shipping's own table and Billing's
/// private one.
/// </summary>
internal sealed class ShippingSweeper(IServiceScopeFactory scopes) : BackgroundService {
    private Timer? _timer;

    /// <summary>What the loop saw.</summary>
    public TaskCompletionSource<SweepResult> Loop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What the timer the loop started saw.</summary>
    public TaskCompletionSource<SweepResult> Timer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            Loop.TrySetResult(await SweepAsync(stoppingToken));
        }
        catch (Exception ex) {
            Loop.TrySetException(ex);
        }

        _timer = new Timer(_ => _ = SweepFromTimerAsync(stoppingToken), null, 0, Timeout.Infinite);
    }

    public override void Dispose() {
        _timer?.Dispose();
        base.Dispose();
    }

    private async Task SweepFromTimerAsync(CancellationToken cancellationToken) {
        try {
            Timer.TrySetResult(await SweepAsync(cancellationToken));
        }
        catch (Exception ex) {
            Timer.TrySetException(ex);
        }
    }

    private async Task<SweepResult> SweepAsync(CancellationToken cancellationToken) {
        await using var scope = scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var user = (string)(await ScalarAsync(session, "SELECT current_user::text", cancellationToken))!;
        var parcels = (long)(await ScalarAsync(session, "SELECT count(*) FROM shipping.parcels", cancellationToken))!;
        string? refusal = null;
        try {
            await ScalarAsync(session, "SELECT count(*) FROM billing.invoices", cancellationToken);
        }
        catch (PostgresException ex) {
            refusal = ex.SqlState;
        }

        return new SweepResult(user, parcels, refusal);
    }

    private static async Task<object?> ScalarAsync(ISqlSession session, string sql, CancellationToken cancellationToken) {
        var connection = await session.GetConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = session.CurrentTransaction;
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }
}

/// <summary>The role a sweep ran as, the parcels it counted, and the SQLSTATE Billing's private table refused it with.</summary>
internal sealed record SweepResult(string User, long Parcels, string? BillingRefusal);
