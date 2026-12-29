using System.Data.Common;
using Elarion.Abstractions.Coordination;

namespace Elarion.Sql;

/// <summary>
/// What an <see cref="INodeHints"/> implements as well when it lives in the application's database: a hint can then be part of a
/// transaction (ADR-0300, point 3). The one of PostgreSQL does. For any other the SQL session sends the hint after the commit.
/// </summary>
public interface ISqlTransactionHints {
    /// <summary>Whether a transaction on <paramref name="dataSource"/> can carry the hints. Not so for a tenant's own store.</summary>
    bool IsCarriedBy(DbDataSource dataSource);

    /// <summary>
    /// Adds <paramref name="hints"/> to <paramref name="transaction"/>. The session calls it as the last statement before it commits,
    /// so the commit may wait as long as it needs to, whatever lock timeout the transaction has.
    /// </summary>
    ValueTask SendAsync(DbTransaction transaction, IReadOnlyList<NodeHint> hints, CancellationToken cancellationToken);
}
