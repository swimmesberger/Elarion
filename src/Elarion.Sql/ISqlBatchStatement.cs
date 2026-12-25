using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// A statement as a <see cref="SqlBatch"/> holds it until it runs: written by hand (<see cref="SqlStatement"/>) or a
/// declared query (<see cref="SqlDeclaredStatement"/>).
/// </summary>
internal interface ISqlBatchStatement {
    /// <summary>The SQL with its placeholders, never the bound values.</summary>
    string Text { get; }

    /// <summary>Creates the command that runs the statement alone, bound and shown to the listeners.</summary>
    DbCommand CreateCommandToRun(DbConnection connection);

    /// <summary>Adds the statement to <paramref name="batch"/>, a batch of Npgsql's, bound and shown to the listeners.</summary>
    DbBatchCommand AddToRun(DbBatch batch, DbConnection connection);

    /// <summary>
    /// Adds the text and the parameters of <paramref name="command"/> to <paramref name="batch"/>. The parameters move
    /// over, because one belongs to one collection at a time.
    /// </summary>
    protected static DbBatchCommand Move(DbCommand command, DbBatch batch) {
        var parameters = new DbParameter[command.Parameters.Count];
        command.Parameters.CopyTo(parameters, 0);
        command.Parameters.Clear();
        var added = batch.CreateBatchCommand();
        added.CommandText = command.CommandText;
        foreach (var parameter in parameters) added.Parameters.Add(parameter);
        batch.BatchCommands.Add(added);
        return added;
    }
}

/// <summary>A declared query as a statement of a batch: its definition and the values it was called with.</summary>
internal sealed class SqlDeclaredStatement(SqlQueryDefinition definition, SqlQueryValues values) : ISqlBatchStatement {
    public string Text => definition.TextOf(in values);

    // The batch sets the transaction.
    public DbCommand CreateCommandToRun(DbConnection connection) {
        definition.ThrowUnlessBindable(connection);
        return definition.CreateCommand(connection, transaction: null, in values);
    }

    public DbBatchCommand AddToRun(DbBatch batch, DbConnection connection) {
        // Npgsql hands a disposed command out again, so this one costs no object per statement.
        using var command = CreateCommandToRun(connection);
        return ISqlBatchStatement.Move(command, batch);
    }
}
