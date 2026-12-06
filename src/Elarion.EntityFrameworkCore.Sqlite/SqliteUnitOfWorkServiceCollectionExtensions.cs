using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.EntityFrameworkCore.Sqlite;

/// <summary>Registers the EF Core unit of work of an application on SQLite.</summary>
public static class SqliteUnitOfWorkServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="EfUnitOfWork{TDbContext}"/> as the scoped <see cref="IUnitOfWork"/>, as
    /// <c>AddElarionUnitOfWork&lt;TDbContext&gt;()</c> does, and the classifier that answers a busy or locked SQLite
    /// database (<c>SQLITE_BUSY</c>, <c>SQLITE_LOCKED</c>) as <c>concurrency.locked</c> instead of an unexpected error
    /// (ADR-0138). Call it in place of <c>AddElarionUnitOfWork</c>.
    /// </summary>
    /// <remarks>
    /// Microsoft.Data.Sqlite repeats a busy statement until its command timeout (30 seconds by default) before it
    /// throws, and EF Core begins its SQLite transactions as write transactions, so a command meets a busy database at
    /// the begin of its unit of work or at its first write.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Services.AddDbContext&lt;AppDbContext&gt;(o =&gt; o.UseSqlite("Data Source=app.db"));
    /// builder.Services.AddElarionSqliteUnitOfWork&lt;AppDbContext&gt;();
    /// </code>
    /// </example>
    public static IServiceCollection AddElarionSqliteUnitOfWork<TDbContext>(this IServiceCollection services)
        where TDbContext : DbContext {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionUnitOfWork<TDbContext>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IConcurrencyFailureClassifier, SqliteConcurrencyFailureClassifier>());

        return services;
    }
}
