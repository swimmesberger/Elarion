using System.Linq.Expressions;
using Elarion.EntityFrameworkCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Elarion.EntityFrameworkCore;

/// <summary>
/// Makes EF Core resolve <see cref="QuerySets"/> placeholders (ADR-0131): <c>QuerySets.Of&lt;T&gt;()</c> in a rule
/// becomes the querying context's <c>Set&lt;T&gt;()</c>, and <c>QuerySets.Unfiltered&lt;T&gt;()</c> the same set with
/// <c>IgnoreQueryFilters()</c>, when the query is compiled.
/// </summary>
/// <remarks>
/// A rule composed over placeholders holds no <c>DbContext</c>, so it can live in a static field and be registered as
/// a singleton. The replacement runs once per query shape (EF Core caches the compiled query), not per execution.
/// Without this call a query that reaches a placeholder fails.
/// </remarks>
/// <example>
/// <code>
/// builder.Services.AddDbContext&lt;AppDbContext&gt;(options =&gt; options
///     .UseNpgsql(connectionString)
///     .UseElarionQuerySets());
/// </code>
/// </example>
public static class QuerySetsDbContextOptionsExtensions {
    /// <summary>Resolves <see cref="QuerySets"/> placeholders against the querying context.</summary>
    public static DbContextOptionsBuilder UseElarionQuerySets(this DbContextOptionsBuilder optionsBuilder) {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        return optionsBuilder.AddInterceptors(QuerySetInterceptor.Instance);
    }

    /// <inheritdoc cref="UseElarionQuerySets(DbContextOptionsBuilder)"/>
    public static DbContextOptionsBuilder<TContext> UseElarionQuerySets<TContext>(
        this DbContextOptionsBuilder<TContext> optionsBuilder)
        where TContext : DbContext {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        return optionsBuilder.AddInterceptors(QuerySetInterceptor.Instance);
    }
}

internal sealed class QuerySetInterceptor : IQueryExpressionInterceptor {
    public static readonly QuerySetInterceptor Instance = new();

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) {
        return eventData.Context is { } context
            ? QuerySets.Resolve(queryExpression, new ContextSets(context))
            : queryExpression;
    }

    private sealed class ContextSets(DbContext context) : IQuerySetSource {
        public IQueryable<T> Set<T>()
            where T : class {
            return context.Set<T>();
        }

        public IQueryable<T> Unfiltered<T>()
            where T : class {
            return context.Set<T>().IgnoreQueryFilters();
        }
    }
}
