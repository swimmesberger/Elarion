using System.Data.Common;
using System.Globalization;
using Elarion.Migrations;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// The wait for locks on one migration session (ADR-0264): sets PostgreSQL's <c>lock_timeout</c> for a step
/// (<see cref="MigrationOptions.StepLockTimeout"/>), runs a statement outside a transaction again when it did not get its
/// lock, and does the same for the changes the plan itself makes to tables. Used after the migration lock was granted,
/// because <c>lock_timeout</c> applies to an advisory lock too.
/// </summary>
internal sealed class PostgreSqlStepLocks(
    NpgsqlConnection connection,
    int commandTimeoutSeconds,
    TimeSpan? stepLockTimeout,
    TimeProvider time,
    ILogger logger) {
    // A chain longer than this is not a provider's wrapping; stop rather than walk a pathological one.
    private const int MaxDepth = 16;

    private readonly string? _timeout = ToMilliseconds(stepLockTimeout);

    // The step that runs without a transaction, and what it did so far.
    private MigrationSessionStep? _step;
    private string? _timeoutAsSet;
    private bool _scriptSetsTimeout;
    private bool _changed;

    // The last conflict a statement of the step ended with, by the exception that reported it.
    private (Exception Exception, MigrationLockConflict Conflict)? _last;

    /// <summary>
    /// The value for <c>lock_timeout</c>: <see langword="null"/> sends nothing, zero or less waits without limit. Rounded
    /// up, because PostgreSQL reads <c>0</c> as no limit, the opposite of what a very short timeout asks for.
    /// </summary>
    internal static string? ToMilliseconds(TimeSpan? timeout) {
        if (timeout is not { } value) return null;
        if (value <= TimeSpan.Zero) return "0";

        return Math.Min(Math.Ceiling(value.TotalMilliseconds), int.MaxValue).ToString("F0", CultureInfo.InvariantCulture);
    }

    public async Task BeginStepAsync(MigrationSessionStep step, CancellationToken cancellationToken) {
        _step = null;
        _last = null;
        _changed = false;
        _scriptSetsTimeout = false;
        if (step.Transaction is not null) {
            // A SET or SET LOCAL of the script comes later and wins. What a plain SET leaves on the session after the
            // commit is covered by the next step's own SET LOCAL.
            if (_timeout is not null)
                await ExecuteAsync("SET LOCAL lock_timeout = " + _timeout, cancellationToken);
            return;
        }

        _step = step;
        _timeoutAsSet = _timeout is null ? null : await SetSessionTimeoutAsync(_timeout, cancellationToken);
    }

    public async Task EndStepAsync() {
        if (_step is null) return;

        _step = null;
        if (_timeout is null) return;

        try {
            // Not the caller's token: a cancelled step must not leave its setting on a connection the pool gets back.
            await ExecuteAsync("RESET lock_timeout", CancellationToken.None);
        }
        catch (Exception ex) {
            logger.LogDebug(ex, "Resetting lock_timeout after a migration step failed; every later step sets its own.");
        }
    }

    /// <summary>Runs one statement outside a transaction, again after a pause when it did not get its lock.</summary>
    public async Task ExecuteStatementAsync(ScriptStatement statement, CancellationToken cancellationToken) {
        // Not a step: a check before one (IsAlreadySatisfiedAsync), which has no limit and is not repeated.
        if (_step is not { } step) {
            await ExecuteAsync(statement.Text, cancellationToken);
            return;
        }

        var waitsWithoutLimit = statement.IsConcurrent && await IsTimeoutTheRunnersAsync(cancellationToken);
        if (waitsWithoutLimit) await SetSessionTimeoutAsync("0", cancellationToken);

        for (var run = 1;; run++) {
            MigrationLockConflict conflict;
            try {
                await ExecuteAsync(statement.Text, cancellationToken);
                break;
            }
            catch (Exception ex) when (FindSqlState(ex) is { } isDeadlock) {
                conflict = new MigrationLockConflict {
                    IsDeadlock = isDeadlock, Runs = run, LeavesChanges = _changed || statement.MayLeavePart
                };
                _last = (ex, conflict);
                if (run == RepeatedRuns.Max || statement.MayLeavePart
                                            || await IsInsideAFailedTransactionAsync(cancellationToken))
                    throw;
            }

            await RepeatedRuns.PauseAsync(step.DisplayName, conflict, run, time, logger, cancellationToken);
        }

        if (statement.SetsSessionLockTimeout) _scriptSetsTimeout = true;
        if (!statement.IsSet) _changed = true;
        if (waitsWithoutLimit) await SetSessionTimeoutAsync(_timeout!, cancellationToken);
    }

    /// <summary>What is known of a lock conflict <paramref name="exception"/> reports, or <see langword="null"/>.</summary>
    public MigrationLockConflict? FindConflict(Exception exception) {
        if (FindSqlState(exception) is not { } isDeadlock) return null;

        var depth = 0;
        for (var current = exception; current is not null && depth < MaxDepth; current = current.InnerException, depth++)
            if (_last is { } last && ReferenceEquals(last.Exception, current))
                return last.Conflict;

        return new MigrationLockConflict { IsDeadlock = isDeadlock };
    }

    /// <summary>
    /// Runs <paramref name="statements"/>, a change the plan makes to existing tables beside its steps, in one transaction
    /// under the same limit and with the same repetition as a step.
    /// </summary>
    /// <param name="what">What the statements do, as a sentence names it: <c>Row-level security on orders</c>.</param>
    /// <param name="statements">The statements, in order.</param>
    /// <param name="cancellationToken">Cancels the statements and the pauses.</param>
    /// <exception cref="MigrationException">Every run ended with a lock conflict.</exception>
    public async Task ExecuteInTransactionAsync(string what, IReadOnlyList<string> statements,
        CancellationToken cancellationToken) {
        for (var run = 1;; run++) {
            MigrationLockConflict conflict;
            try {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                if (_timeout is not null)
                    await ExecuteAsync("SET LOCAL lock_timeout = " + _timeout, cancellationToken);
                foreach (var statement in statements) await ExecuteAsync(statement, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return;
            }
            catch (Exception ex) when (FindSqlState(ex) is { } isDeadlock) {
                conflict = new MigrationLockConflict { IsDeadlock = isDeadlock };
                if (run == RepeatedRuns.Max)
                    throw new MigrationException(
                        $"{what} {RepeatedRuns.Reason(conflict)}, in the last of {run} runs; every run was rolled back. "
                        + $"The steps that ran before it stay applied, and the next run does the rest. Cause: {ex.Message}",
                        ex);
            }

            await RepeatedRuns.PauseAsync(what, conflict, run, time, logger, cancellationToken);
        }
    }

    // Whether the timeout in force is the one this class set: not when it sets none, and not after a SET of the script.
    // The value is compared as well, for a script that sets it another way (set_config).
    private async Task<bool> IsTimeoutTheRunnersAsync(CancellationToken cancellationToken) {
        if (_timeoutAsSet is null || _scriptSetsTimeout) return false;

        await using var command = Command("SELECT current_setting('lock_timeout')");
        return (string?)await command.ExecuteScalarAsync(cancellationToken) == _timeoutAsSet;
    }

    // Returns the value as PostgreSQL prints it (2000 comes back as 2s).
    private async Task<string> SetSessionTimeoutAsync(string milliseconds, CancellationToken cancellationToken) {
        await using var command = Command($"SELECT set_config('lock_timeout', '{milliseconds}', false)");
        return (string)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    // A script may open a transaction itself with BEGIN. The conflict aborted it with everything in it, so the statement
    // alone must not run again.
    private async Task<bool> IsInsideAFailedTransactionAsync(CancellationToken cancellationToken) {
        try {
            await ExecuteAsync("SELECT 1", cancellationToken);
            return false;
        }
        catch (DbException) {
            // Aborted, or the connection is gone: either way the conflict is the failure worth reporting.
            return true;
        }
    }

    // True for a deadlock, false for a lock that was not available, null for anything else.
    private static bool? FindSqlState(Exception exception) {
        var depth = 0;
        for (var current = exception; current is not null && depth < MaxDepth; current = current.InnerException, depth++)
            if (current is DbException { SqlState: { } state })
                return state switch {
                    PostgresErrorCodes.DeadlockDetected => true,
                    PostgresErrorCodes.LockNotAvailable => false,
                    _ => null
                };

        return null;
    }

    private NpgsqlCommand Command(string sql) {
        return new NpgsqlCommand(sql, connection) { CommandTimeout = commandTimeoutSeconds };
    }

    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken) {
        await using var command = Command(sql);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
