using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions.Identity;
using Elarion.EntityFrameworkCore.Identity;
using Elarion.Testing;
using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>
/// The people directory over the ASP.NET Core Identity tables against real PostgreSQL (spec 0053, P2): users are
/// people, roles are groups, a user's roles are its groups, read through the host's context with its query filters, in
/// a fixed number of statements. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class IdentityPeopleDirectoryTests(PeopleDirectoryFixture fixture)
    : PeopleDirectoryContract, IClassFixture<PeopleDirectoryFixture>, IAsyncDisposable {
    private readonly StatementCounter _statements = new();
    private readonly List<ServiceProvider> _providers = [];

    public async ValueTask DisposeAsync() {
        foreach (var provider in _providers)
            await provider.DisposeAsync();
    }

    private ServiceProvider BuildProvider(
        System.Linq.Expressions.Expression<Func<TenantUser, string?>>? name = null,
        Action<IServiceCollection>? before = null) {
        var services = new ServiceCollection();
        services.AddScoped<PeopleTenant>();
        services.AddDbContext<PeopleDbContext>(options =>
            options.UseNpgsql(fixture.ConnectionString).AddInterceptors(_statements));
        before?.Invoke(services);
        services.AddElarionIdentityPeopleDirectory<PeopleDbContext, TenantUser, ApplicationRole, Guid>(name);
        return services.BuildServiceProvider();
    }

    // Seeds the contract's cast with fresh ids, so the tests share one database.
    private async Task<(Cast Cast, IServiceScope Scope)> SeedAsync(
        string tenant = "a",
        System.Linq.Expressions.Expression<Func<TenantUser, string?>>? name = null) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var provider = BuildProvider(name);
        _providers.Add(provider);
        var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PeopleDbContext>();
        var suffix = Guid.CreateVersion7().ToString("N");
        var finance = Role("Finance", suffix);
        var staff = Role("Staff", suffix);
        var jane = new TenantUser { Id = Guid.CreateVersion7(), UserName = "Jane Doe", Tenant = tenant, DisplayName = "Jane D." };
        var sam = new TenantUser { Id = Guid.CreateVersion7(), UserName = "Sam Roe", Tenant = tenant };
        db.AddRange(finance, staff, jane, sam);
        db.Add(new IdentityUserRole<Guid> { UserId = jane.Id, RoleId = finance.Id });
        db.Add(new IdentityUserRole<Guid> { UserId = jane.Id, RoleId = staff.Id });
        await db.SaveChangesAsync(Ct);
        _statements.Reset();
        return (new Cast(
            scope.ServiceProvider.GetRequiredService<IPeopleDirectory>(),
            jane.Id.ToString(), sam.Id.ToString(), finance.Id.ToString(), staff.Id.ToString(),
            Guid.CreateVersion7().ToString()), scope);
    }

    private static ApplicationRole Role(string name, string suffix) {
        // Role names are unique in Identity's model; the group's name is what the directory shows, so it stays bare
        // and the normalized name carries the suffix.
        return new ApplicationRole {
            Id = Guid.CreateVersion7(), Name = name, NormalizedName = $"{name}-{suffix}".ToUpperInvariant()
        };
    }

    protected override async ValueTask<Cast> ArrangeAsync() {
        return (await SeedAsync()).Cast;
    }

    [Fact]
    public async Task APerson_IsNamedByTheSelector_WhenTheHostPassesOne() {
        var (cast, _) = await SeedAsync(name: static user => user.DisplayName ?? user.UserName);

        var people = await cast.Directory.FindPeopleAsync([cast.Jane, cast.Sam], Ct);

        people[cast.Jane].Name.Should().Be("Jane D.");
        people[cast.Sam].Name.Should().Be("Sam Roe");
    }

    [Fact]
    public async Task AnIdThatIsNoKey_IsAbsent_AndNothingThrows() {
        var (cast, _) = await SeedAsync();

        (await cast.Directory.FindPeopleAsync(["not-a-guid", cast.Jane], Ct)).Keys.Should().Equal(cast.Jane);
        (await cast.Directory.FindGroupsAsync(["not-a-guid"], Ct)).Should().BeEmpty();
        (await cast.Directory.GroupsOfAsync(["not-a-guid"], Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task AnIdIsAnswered_AsTheCallerSpelledIt() {
        var (cast, _) = await SeedAsync();
        var upper = cast.Jane.ToUpperInvariant();

        var people = await cast.Directory.FindPeopleAsync([upper, cast.Jane], Ct);

        people.Keys.Should().BeEquivalentTo([upper, cast.Jane]);
        people[upper].Id.Should().Be(upper);
    }

    [Fact]
    public async Task APersonOfAnotherTenant_IsAbsent() {
        var (theirs, _) = await SeedAsync(tenant: "b");
        var (cast, scope) = await SeedAsync(tenant: "a");
        scope.ServiceProvider.GetRequiredService<PeopleTenant>().Id = "a";

        (await cast.Directory.FindPeopleAsync([theirs.Jane, cast.Jane], Ct)).Keys.Should().Equal(cast.Jane);
        (await cast.Directory.GroupsOfAsync([theirs.Jane], Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task EachMember_RunsAFixedNumberOfStatements_WhateverTheNumberOfIds() {
        var (cast, _) = await SeedAsync();
        string[] many = [cast.Jane, cast.Sam, .. Enumerable.Range(0, 50).Select(static _ => Guid.CreateVersion7().ToString())];

        await cast.Directory.FindPeopleAsync(many, Ct);
        _statements.Count.Should().Be(1);
        _statements.Reset();
        await cast.Directory.FindGroupsAsync(many, Ct);
        _statements.Count.Should().Be(1);
        _statements.Reset();
        await cast.Directory.GroupsOfAsync(many, Ct);
        _statements.Count.Should().Be(2);
    }

    [Fact]
    public void ADirectoryTheHostRegistered_IsKept() {
        using var provider = BuildProvider(before: static services =>
            services.AddSingleton<IPeopleDirectory>(new InMemoryPeopleDirectory()));

        provider.GetServices<IPeopleDirectory>().Should().ContainSingle()
            .Which.Should().BeOfType<InMemoryPeopleDirectory>();
    }

    private sealed class StatementCounter : DbCommandInterceptor {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Reset() {
            Interlocked.Exchange(ref _count, 0);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

/// <summary>A user that belongs to one tenant, with a display name beside its user name.</summary>
public sealed class TenantUser : IdentityUser<Guid> {
    public string Tenant { get; set; } = "";

    public string? DisplayName { get; set; }
}

/// <summary>The scope's tenant, as a host's tenant context would give it; <see langword="null"/> sees every tenant.</summary>
public sealed class PeopleTenant {
    public string? Id { get; set; }
}

/// <summary>A host's context that maps the Identity model and keeps its users per tenant by a query filter.</summary>
public sealed class PeopleDbContext(DbContextOptions<PeopleDbContext> options, PeopleTenant tenant) : DbContext(options) {
    private string? Tenant => tenant.Id;

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.ApplyElarionIdentity<TenantUser, ApplicationRole, Guid>();
        modelBuilder.Entity<TenantUser>().HasQueryFilter(user => Tenant == null || user.Tenant == Tenant);
    }
}

/// <summary>Starts a disposable PostgreSQL container and creates the schema once.</summary>
public sealed class PeopleDirectoryFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync() {
        PostgreSqlContainer container;
        try {
            container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
            return;
        }

        _container = container;
        ConnectionString = container.GetConnectionString();
        await using (var context = new PeopleDbContext(
                         new DbContextOptionsBuilder<PeopleDbContext>().UseNpgsql(ConnectionString).Options,
                         new PeopleTenant())) {
            await context.Database.EnsureCreatedAsync();
        }

        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}
