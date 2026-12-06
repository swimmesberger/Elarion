using Elarion.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// Starts a disposable PostgreSQL container for the unit-of-work integration tests and creates the schema once.
/// <see cref="CreateSession"/> opens a request scope of a host that registers the database for the SQL session and
/// <see cref="UnitOfWorkDbContext"/> on it, as an application does (ADR-0142). Skips (never fails) when Docker is
/// unavailable, mirroring the idempotency/settings fixtures.
/// </summary>
public sealed class PostgreSqlUnitOfWorkFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public string ConnectionString { get; private set; } = "";

    private SqlSessionTestHost<UnitOfWorkDbContext>? _host;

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
        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();
        _host = new SqlSessionTestHost<UnitOfWorkDbContext>(ConnectionString);
        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        if (_host is not null) await _host.DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }

    /// <summary>A request scope with its SQL session, its unit of work (the same session) and the context on it.</summary>
    public SessionScope<UnitOfWorkDbContext> CreateSession() {
        return _host!.CreateScope();
    }

    public UnitOfWorkDbContext CreateContext() {
        return new UnitOfWorkDbContext(new DbContextOptionsBuilder<UnitOfWorkDbContext>()
            .UseNpgsql(ConnectionString)
            .Options);
    }
}

/// <summary>Context mapping a couple of demo tables so unit-of-work tests can prove writes commit/roll back.</summary>
public sealed class UnitOfWorkDbContext(DbContextOptions<UnitOfWorkDbContext> options) : DbContext(options) {
    public DbSet<WidgetRow> Widgets => Set<WidgetRow>();

    public DbSet<ScopedWidgetRow> ScopedWidgets => Set<ScopedWidgetRow>();

    public DbSet<CodedWidgetRow> CodedWidgets => Set<CodedWidgetRow>();

    public DbSet<VersionedWidgetRow> VersionedWidgets => Set<VersionedWidgetRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        // A row with a concurrency token, for the stale row of spec 0011.
        modelBuilder.Entity<VersionedWidgetRow>(builder => {
            builder.ToTable("versioned_widgets");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Version).IsConcurrencyToken();
        });
        modelBuilder.Entity<WidgetRow>(builder => {
            builder.ToTable("widgets");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Id).HasColumnName("id");
            builder.Property(row => row.Name).HasColumnName("name");
        });
        // A query-filtered entity (like a tenant-scoped one): only tenant "visible" rows exist for this context.
        modelBuilder.Entity<ScopedWidgetRow>(builder => {
            builder.ToTable("scoped_widgets", "locks");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Id).HasColumnName("widget_id");
            builder.HasQueryFilter(row => row.Tenant == "visible");
        });
        // A strongly typed key stored through a value converter.
        modelBuilder.Entity<CodedWidgetRow>(builder => {
            builder.ToTable("coded_widgets");
            builder.HasKey(row => row.Code);
            builder.Property(row => row.Code).HasConversion(code => code.Value, value => new WidgetCode(value));
        });
    }
}

/// <summary>A demo row written inside a unit of work.</summary>
public sealed class WidgetRow {
    public required string Id { get; init; }

    public required string Name { get; init; }
}

/// <summary>A row behind a query filter, standing in for tenant-scoped or soft-deleted data.</summary>
public sealed class ScopedWidgetRow {
    public required string Id { get; init; }

    public required string Tenant { get; init; }
}

/// <summary>A row whose <see cref="Version"/> is a concurrency token: a save of a stale copy affects no row.</summary>
public sealed class VersionedWidgetRow {
    public required string Id { get; init; }

    public required string Name { get; set; }

    public int Version { get; set; }
}

/// <summary>A strongly typed id stored as text.</summary>
public readonly record struct WidgetCode(string Value);

/// <summary>A row keyed by a converted, strongly typed id.</summary>
public sealed class CodedWidgetRow {
    public required WidgetCode Code { get; init; }
}
