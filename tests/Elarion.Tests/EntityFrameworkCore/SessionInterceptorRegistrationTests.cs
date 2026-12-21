using AwesomeAssertions;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Tests.EntityFrameworkCore.HostProvider;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore;

/// <summary>
/// A context on the SQL session asks the session to prepare the connection before each of its commands whenever the
/// session has something to set on it: the role of module code (<c>EnforceModuleBoundaries</c>, ADR-0172) or the
/// tenant of the row policies (<c>EnforceTenantRows</c>, ADR-0190). No database is opened.
/// </summary>
public sealed class SessionInterceptorRegistrationTests {
    private const string ConnectionString = "Host=localhost;Database=unused;Username=unused;Password=unused";

    [Fact]
    public async Task WithTenantRowsAndWithoutModuleBoundaries_TheContextGetsTheSessionInterceptors() {
        (await InterceptorsAsync(static services => services.AddPostgreSqlTenantRows()))
            .Should().Contain(static interceptor => interceptor is SessionRoleCommandInterceptor)
            .And.Contain(static interceptor => interceptor is SessionRoleConnectionInterceptor);
    }

    [Fact]
    public async Task WithNeitherTenantRowsNorModuleBoundaries_TheContextGetsNoSessionInterceptor() {
        (await InterceptorsAsync(static _ => { }))
            .Should().NotContain(static interceptor =>
                interceptor is SessionRoleCommandInterceptor || interceptor is SessionRoleConnectionInterceptor);
    }

    private static async Task<List<object>> InterceptorsAsync(Action<IServiceCollection> configure) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(ConnectionString);
        configure(services);
        services.AddElarionDbContext<PlainDbContext>(static (options, connection) => options.UseNpgsql(connection));
        // The session is disposed asynchronously only.
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<PlainDbContext>>();
        return [..options.FindExtension<CoreOptionsExtension>()?.Interceptors ?? []];
    }
}
