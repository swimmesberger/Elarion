using System.Data;
using System.Data.Common;
using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Identity.PostgreSql;

/// <summary>The scope's session on the store the Identity tables live in (<see cref="PostgreSqlIdentityOptions.Store"/>).</summary>
internal sealed class IdentitySession(IServiceProvider services, IdentityTables tables) {
    public ISqlStatementSession Session { get; } = tables.Options.Store is MigrationStore.Catalog
        ? services.GetRequiredService<ISqlCatalogSession>()
        : services.GetRequiredService<ISqlSession>();
}

/// <summary>What a write of a user or role row came to.</summary>
internal enum IdentityWriteOutcome {
    Written,

    /// <summary>The row has another concurrency stamp, or is gone.</summary>
    Stale,

    /// <summary>Another row has the normalized name.</summary>
    NameTaken
}

/// <summary>
/// The writes both stores share. <c>UserManager</c> and <c>RoleManager</c> change a user or role in two calls: the store
/// is told of a claim, a role, a token, a login, and then asked to update the row, whose answer says whether the change
/// was made. So such a change is held back until the row is written and commits with it: a stale row changes nothing.
/// </summary>
/// <typeparam name="T">The user or role record.</typeparam>
internal sealed class IdentityWrites<T>(ISqlStatementSession session, IdentityRowUpdate<T> update, string nameIndex)
    where T : class, ISqlRecord<T> {
    // By instance: a scope's manager may change several users in turn, each with its own update.
    private readonly Dictionary<T, List<HeldChange>> _held = new(ReferenceEqualityComparer.Instance);
    private readonly string[] _nameConstraint = [nameIndex];

    /// <summary>Holds <paramref name="statement"/> back until <paramref name="row"/> is written.</summary>
    /// <param name="row">The user or role the change belongs to.</param>
    /// <param name="statement">The change.</param>
    /// <param name="mustAffect">What it means when the statement changes no row, or <see langword="null"/> when that is fine.</param>
    public void Hold(T row, SqlStatement statement, string? mustAffect = null) {
        if (!_held.TryGetValue(row, out var changes)) _held[row] = changes = [];
        changes.Add(new HeldChange(statement, mustAffect));
    }

    /// <summary>Inserts <paramref name="row"/> with what was held for it, and answers the row as stored.</summary>
    public async Task<(IdentityWriteOutcome Outcome, T Stored)> InsertAsync(T row, CancellationToken cancellationToken) {
        var held = Take(row);
        var own = await BeginAsync(held, cancellationToken).ConfigureAwait(false);
        await using (own.ConfigureAwait(false)) {
            var (stored, violated) = await SqlUniqueStatements.InsertAsync(session, row, _nameConstraint, cancellationToken)
                .ConfigureAwait(false);
            if (violated >= 0) return (IdentityWriteOutcome.NameTaken, row);

            await own.CompleteAsync(session, held, cancellationToken).ConfigureAwait(false);
            return (IdentityWriteOutcome.Written, stored);
        }
    }

    /// <summary>Writes every column of <paramref name="row"/> if the stored row still has <paramref name="previousStamp"/>.</summary>
    public async Task<IdentityWriteOutcome> UpdateAsync(T row, string? previousStamp, CancellationToken cancellationToken) {
        var held = Take(row);
        var own = await BeginAsync(held, cancellationToken).ConfigureAwait(false);
        await using (own.ConfigureAwait(false)) {
            var (affected, violated) = await SqlUniqueStatements.GuardAsync(session, _nameConstraint, update.Text,
                (row, previousStamp), static async (session, state, text, ct) => {
                    var connection = await session.GetConnectionAsync(ct).ConfigureAwait(false);
                    var command = SqlKeyStatements.CreateCommand(connection, session, text);
                    await using (command.ConfigureAwait(false)) {
                        T.SqlMapper.BindParameters(command, state.row);
                        var stamp = command.CreateParameter();
                        stamp.ParameterName = IdentityRowUpdate<T>.PreviousStamp;
                        stamp.DbType = DbType.String;
                        stamp.Value = (object?)state.previousStamp ?? DBNull.Value;
                        command.Parameters.Add(stamp);
                        return await command.RunNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }, cancellationToken).ConfigureAwait(false);
            if (violated >= 0) return IdentityWriteOutcome.NameTaken;
            if (affected == 0) return IdentityWriteOutcome.Stale;

            await own.CompleteAsync(session, held, cancellationToken).ConfigureAwait(false);
            return IdentityWriteOutcome.Written;
        }
    }

    /// <summary>Deletes the row if it still has <paramref name="stamp"/>; its claims, logins and the rest go with it.</summary>
    public async Task<IdentityWriteOutcome> DeleteAsync<TKey>(T row, TKey id, string? stamp, CancellationToken cancellationToken) {
        Take(row);
        var affected = await session.ExecuteAsync(
                $"DELETE FROM {T.Table} WHERE id = {id} AND concurrency_stamp IS NOT DISTINCT FROM {stamp}", cancellationToken)
            .ConfigureAwait(false);
        return affected == 0 ? IdentityWriteOutcome.Stale : IdentityWriteOutcome.Written;
    }

    private List<HeldChange>? Take(T row) {
        return _held.Remove(row, out var changes) ? changes : null;
    }

    // The scope's transaction when it has one; else one of its own, but only where more than one statement must commit
    // together.
    private async Task<OwnTransaction> BeginAsync(List<HeldChange>? held, CancellationToken cancellationToken) {
        if (held is null || session.CurrentTransaction is not null) return new OwnTransaction(null);

        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        return new OwnTransaction(await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
    }

    private sealed record HeldChange(SqlStatement Statement, string? MustAffect);

    private sealed class OwnTransaction(DbTransaction? transaction) : IAsyncDisposable {
        public async Task CompleteAsync(ISqlStatementSession session, List<HeldChange>? held, CancellationToken cancellationToken) {
            foreach (var change in held ?? [])
                if (await session.ExecuteAsync(change.Statement, cancellationToken).ConfigureAwait(false) == 0
                    && change.MustAffect is { } reason)
                    throw new InvalidOperationException(reason);

            if (transaction is not null) await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() {
            return transaction?.DisposeAsync() ?? ValueTask.CompletedTask;
        }
    }
}
