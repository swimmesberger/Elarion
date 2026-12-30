using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Sql;

/// <summary>The catalog as the <see cref="ISqlDatabase"/> its own session opens from.</summary>
internal sealed class OwnStoreAsDatabase(ISqlOwnStoreDatabase catalog) : ISqlDatabase {
    public ISqlBatchDriver? BatchDriver => catalog.BatchDriver;

    public DbDataSource GetDataSource() {
        return catalog.GetDataSource();
    }
}
