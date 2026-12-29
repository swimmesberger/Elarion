using AwesomeAssertions;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore;

/// <summary>
/// Spec 0089, FR-020: a context created on the SQL session gets the interceptors through which the session prepares its
/// commands when the host enforces tenant rows, so an EF Core command outside a session transaction carries the
/// tenant's setting as well. Nothing connects: the context is only created.
/// </summary>
public sealed class SessionInterceptorRegistrationTests {
    [Fact]
    public async Task TheInterceptors_AreAttachedByTheTenantSetting() {
        var interceptors = await InterceptorsAsync(static services => services.AddSingleton(new SqlTenantRowsSetting(static _ => 0)));

        interceptors.Should().ContainSingle(static interceptor => interceptor is SessionStatementCommandInterceptor);
        interceptors.Should().ContainSingle(static interceptor => interceptor is SessionStatementConnectionInterceptor);
    }

    [Fact]
    public async Task TheInterceptors_AreNotAttached_WithoutTenantRows() {
        var interceptors = await InterceptorsAsync(static _ => { });

        interceptors.Should().NotContain(static interceptor =>
            interceptor is SessionStatementCommandInterceptor || interceptor is SessionStatementConnectionInterceptor);
    }

    private static async Task<List<object>> InterceptorsAsync(Action<IServiceCollection> configure) {
        var services = new ServiceCollection();
        services.AddElarionSqlDatabase(static _ => NpgsqlDataSource.Create("Host=localhost;Database=never_opened"));
        configure(services);
        services.AddElarionDbContext<InterceptedDbContext>(static (options, connection) => options.UseNpgsql(connection));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var context = scope.ServiceProvider.GetRequiredService<InterceptedDbContext>();
        var options = context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>();
        return [..options?.Interceptors ?? []];
    }

    private sealed class InterceptedDbContext(DbContextOptions<InterceptedDbContext> options) : DbContext(options);
}
