namespace Elarion.Sql;

/// <summary>Starts a statement batch on a session of the SQL tier (spec 0103, ADR-0263).</summary>
public static class SqlBatchExtensions {
    /// <summary>
    /// Answers an empty <see cref="SqlBatch"/> of this session: add the statements, then await
    /// <see cref="SqlBatch.RunAsync"/>. The connection is not used before that.
    /// </summary>
    /// <param name="session">The session the batch runs on.</param>
    public static SqlBatch CreateBatch(this ISqlStatementSession session) {
        ArgumentNullException.ThrowIfNull(session);
        return new SqlBatch(session);
    }
}
