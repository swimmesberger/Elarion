using System.Data.Common;
using System.Globalization;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Sql;

/// <summary>
/// The <see cref="IDatabaseProbe"/> of a SQL database (ADR-0272): <c>SELECT 1</c> on a connection of the catalog's data
/// source, the pool the application itself uses, so an exhausted pool counts as no answer too.
/// </summary>
/// <remarks>A scope per question, because a host may route its database per scope.</remarks>
internal sealed class SqlDatabaseProbe(IServiceScopeFactory scopes) : IDatabaseProbe {
    public async Task<DatabaseProbeResult> ProbeAsync(TimeSpan timeout, CancellationToken cancellationToken) {
        var question = AskAsync(timeout, cancellationToken);
        try {
            // Not only a cancelled statement: a driver asks the server to cancel, and one that hangs does not answer that
            // either.
            await question.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return DatabaseProbeResult.Answered;
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException
                                          && !cancellationToken.IsCancellationRequested) {
            // The question goes on until the driver gives up; its failure is this answer, already given.
            _ = question.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new DatabaseProbeResult {
                HasAnswered = false, MayPass = true,
                Reason = string.Create(CultureInfo.InvariantCulture, $"No answer within {timeout.TotalSeconds:0.#} seconds")
            };
        }
        catch (DbException exception) {
            return new DatabaseProbeResult {
                HasAnswered = false, MayPass = exception.IsTransient, Reason = exception.Message, Exception = exception
            };
        }
    }

    private async Task AskAsync(TimeSpan timeout, CancellationToken cancellationToken) {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(timeout);
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false)) {
            var dataSource = scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>().GetDataSource();
            var connection = await dataSource.OpenConnectionAsync(patience.Token).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false)) {
                var command = connection.CreateCommand();
                await using (command.ConfigureAwait(false)) {
                    command.CommandText = "SELECT 1";
                    await command.ExecuteScalarAsync(patience.Token).ConfigureAwait(false);
                }
            }
        }
    }
}
