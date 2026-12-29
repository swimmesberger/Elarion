using AwesomeAssertions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>
/// Accounts that stay on EF Core (spec 0152, FR-013): Microsoft's stores behind <c>AddElarionIdentity</c>, over a context
/// on the SQL session with the application's own mapping of the seven tables. Against real PostgreSQL; skips when Docker is
/// unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ElarionIdentityRegistrationTests(PostgreSqlIdentityFixture fixture) : IClassFixture<PostgreSqlIdentityFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0152_FR013_TheApplicationsMapping_NamesTheTablesOfElarionsOldModel() {
        var old = await fixture.CreateDatabaseAsync(Ct);
        await PostgreSqlIdentityMigrationTests.ExecuteAsync(old, PostgreSqlIdentityMigrationTests.EfCoreModel());
        var mapped = await fixture.CreateDatabaseAsync(Ct);
        await using (var context = new AccountsDbContext(
                         new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(mapped).Options))
            await context.Database.EnsureCreatedAsync(Ct);

        var expected = await PostgreSqlIdentityMigrationTests.SchemaAsync(old);

        expected.Should().HaveCountGreaterThan(40);
        (await PostgreSqlIdentityMigrationTests.SchemaAsync(mapped)).Should().BeEquivalentTo(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0152_FR013_AUserCreatedInAUnitOfWork_CommitsAndRollsBackWithTheOtherWrites(bool commit) {
        var database = await fixture.CreateDatabaseAsync(Ct);
        await PostgreSqlIdentityMigrationTests.ExecuteAsync(database, PostgreSqlIdentityMigrationTests.EfCoreModel());
        await PostgreSqlIdentityMigrationTests.ExecuteAsync(database, "CREATE TABLE invitations (email text PRIMARY KEY)");
        await using var host = Host(database);

        await using (var scope = host.CreateAsyncScope()) {
            await using var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            (await users.CreateAsync(
                new ApplicationUser { UserName = "jane" }, PostgreSqlIdentityFixture.NewPassword())).ThrowOnFailure();
            await scope.ServiceProvider.GetRequiredService<ISqlSession>()
                .ExecuteAsync($"INSERT INTO invitations (email) VALUES ('jane@example.test')", Ct);
            if (commit) await transaction.CommitAsync(Ct);
        }

        var expected = commit ? 1 : 0;
        (await PostgreSqlIdentityMigrationTests.ScalarAsync(database, "SELECT count(*) FROM users")).Should().Be(expected);
        (await PostgreSqlIdentityMigrationTests.ScalarAsync(database, "SELECT count(*) FROM invitations")).Should().Be(expected);
        await using var after = host.CreateAsyncScope();
        (await after.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync("jane") is not null)
            .Should().Be(commit);
        after.ServiceProvider.GetRequiredService<ICurrentUser>().Should().NotBeNull();
    }

    private static ServiceProvider Host(string database) {
        var services = new ServiceCollection();
        PostgreSqlIdentityFixture.AddWebParts(services);
        services.AddElarionPostgreSql(database);
        services.AddElarionDbContext<AccountsDbContext>((options, connection) => options.UseNpgsql(connection));
        services.AddElarionIdentity<ApplicationUser, ApplicationRole>().AddEntityFrameworkStores<AccountsDbContext>();
        return services.BuildServiceProvider();
    }
}
