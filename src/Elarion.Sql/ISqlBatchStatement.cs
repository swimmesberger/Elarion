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

/// <summary>
/// A <see cref="SqlQueryAttribute">declared query</see> added to a batch: its values are taken when it is added, its
/// command is created when the batch runs, because the form of both depends on the provider.
/// </summary>
/// <param name="text">The query as written, or the query variant its values chose.</param>
/// <param name="createCommand">Creates the bound command, shown to the listeners.</param>
internal sealed class SqlDeclaredStatement(string text, Func<DbConnection, DbCommand> createCommand) : ISqlBatchStatement {
    public string Text { get; } = text;

    public DbCommand CreateCommandToRun(DbConnection connection) {
        return createCommand(connection);
    }

    public DbBatchCommand AddToRun(DbBatch batch, DbConnection connection) {
        // Npgsql hands a disposed command out again, so this one costs no object per statement.
        using var command = createCommand(connection);
        return ISqlBatchStatement.Move(command, batch);
    }
}
