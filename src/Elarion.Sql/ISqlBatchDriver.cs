using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// What a provider's package tells the SQL tier about a statement batch it sent in one round trip (ADR-0263). ADO.NET's
/// reader passes over statements that return no rows and its exception does not name a statement, so the tier cannot tell
/// from them alone whose a result or an error is; the driver knows. The PostgreSQL implementation comes with
/// <c>AddElarionPostgreSql</c> (<c>PostgreSqlBatchDriver</c> in <c>Elarion.Sql.PostgreSql</c>).
/// </summary>
/// <remarks>
/// A session has the one of the database it was opened on. A <see cref="SqlBatch"/> on a session without one runs its
/// statements one after another: the same answers, and all or nothing alike, without the time saved.
/// </remarks>
public interface ISqlBatchDriver {
    /// <summary>
    /// Whether the database has said that <paramref name="command"/> is complete. A command stays complete, and the
    /// commands of a batch complete in order. Once the reader stands on a result it knows to have no row, the command
    /// that returned it is complete.
    /// </summary>
    /// <param name="command">A command of a batch that was sent on a connection of this provider.</param>
    bool IsComplete(DbBatchCommand command);
}
