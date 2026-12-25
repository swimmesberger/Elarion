using System.Data.Common;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// Tells the SQL tier which statements of a batch PostgreSQL has completed (ADR-0263), so that a <see cref="SqlBatch"/> is
/// sent in one round trip. <c>AddElarionPostgreSql</c> registers it. Pass it where a session or a database is made by hand:
/// <c>connection.AsSqlSession(batchDriver: PostgreSqlBatchDriver.Instance)</c>, or as the
/// <see cref="ISqlDatabase.BatchDriver"/> of a database of your own.
/// </summary>
public sealed class PostgreSqlBatchDriver : ISqlBatchDriver {
    /// <summary>The one instance; it holds no state.</summary>
    public static PostgreSqlBatchDriver Instance { get; } = new();

    private PostgreSqlBatchDriver() { }

    /// <inheritdoc />
    /// <remarks>
    /// Npgsql sets the type of a statement when it reads the server's word that the statement is complete
    /// (<c>CommandComplete</c>). A text that holds nothing but a comment gets no such word and never completes, so a read
    /// after it throws.
    /// </remarks>
    public bool IsComplete(DbBatchCommand command) {
        return ((NpgsqlBatchCommand)command).StatementType != StatementType.Unknown;
    }
}
