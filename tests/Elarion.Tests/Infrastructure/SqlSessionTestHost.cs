using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Infrastructure;

/// <summary>
/// The services of a test host on PostgreSQL that registers the database for the SQL session and
/// <typeparamref name="TContext"/> on it, as an application does (ADR-0142). Every scope it hands out is disposed with
/// the host at the latest, so a test that keeps a decorator without disposing its scope still returns the session's
/// connection to the pool.
/// </summary>
public sealed class SqlSessionTestHost<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors
                                | DynamicallyAccessedMemberTypes.NonPublicConstructors
                                | DynamicallyAccessedMemberTypes.PublicProperties)] TContext> : IAsyncDisposable
    where TContext : DbContext {
    private readonly ServiceProvider _services;
    private readonly ConcurrentBag<AsyncServiceScope> _scopes = [];

    public SqlSessionTestHost(string connectionString, Action<IServiceCollection>? configure = null) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionDbContext<TContext>((options, connection) => options.UseNpgsql(connection));
        configure?.Invoke(services);
        _services = services.BuildServiceProvider();
    }

    /// <summary>A request scope with its SQL session, its unit of work (the same session) and the context on it.</summary>
    public SessionScope<TContext> CreateScope() {
        var scope = _services.CreateAsyncScope();
        _scopes.Add(scope);
        return new SessionScope<TContext>(scope);
    }

    public async ValueTask DisposeAsync() {
        foreach (var scope in _scopes) await scope.DisposeAsync();
        await _services.DisposeAsync();
    }
}

/// <summary>One request scope of a <see cref="SqlSessionTestHost{TContext}"/>.</summary>
public sealed class SessionScope<TContext>(AsyncServiceScope scope) : IAsyncDisposable where TContext : DbContext {
    public IServiceProvider Services => scope.ServiceProvider;

    public TContext Context => Services.GetRequiredService<TContext>();

    public ISqlSession Session => Services.GetRequiredService<ISqlSession>();

    public IUnitOfWork UnitOfWork => Services.GetRequiredService<IUnitOfWork>();

    public ValueTask DisposeAsync() {
        return scope.DisposeAsync();
    }
}
