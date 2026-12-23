using System.Data.Common;

namespace Elarion.Sql;

/// <summary>Several statements of the tier in one round trip, for the framework's own stores.</summary>
internal static class SqlStatementBatch {
    /// <summary>
    /// A batch of <paramref name="statements"/>, each in the form the tier runs a single one in, and seen by the
    /// <see cref="SqlCommandListeners"/> like one.
    /// </summary>
    /// <param name="connection">A connection whose provider has batches (<see cref="DbConnection.CanCreateBatch"/>).</param>
    /// <param name="statements">The statements, in the order they run.</param>
    public static DbBatch CreateBatchToRun(this DbConnection connection, params ReadOnlySpan<SqlStatement> statements) {
        var batch = connection.CreateBatch();
        foreach (var statement in statements) {
            using var single = statement.CreateCommandToRun(connection);
            var command = batch.CreateBatchCommand();
            command.CommandText = single.CommandText;
            // A parameter belongs to one collection, so it leaves the command before the batch takes it.
            var parameters = new DbParameter[single.Parameters.Count];
            single.Parameters.CopyTo(parameters, 0);
            single.Parameters.Clear();
            foreach (var parameter in parameters) command.Parameters.Add(parameter);
            batch.BatchCommands.Add(command);
        }

        return batch;
    }
}
