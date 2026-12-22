using Elarion.EntityFrameworkCore.BulkOperations;
using Elarion.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// Docker-gated PostgreSQL fixture for the bulk operations integration tests: starts a real
/// PostgreSQL container when Docker is available and skips (never fails) when not.
/// </summary>
public sealed class BulkOperationsFixture : IAsyncLifetime {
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

        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();
        // A BEFORE INSERT row trigger, which the read-back tests expect to fire for the MERGE form as for INSERT.
        await context.Database.ExecuteSqlRawAsync(
            """
            CREATE FUNCTION bulk_stamp_ticket() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                NEW."Stamp" := 'trigger:' || NEW."Subject";
                RETURN NEW;
            END $$;
            CREATE TRIGGER bulk_tickets_stamp BEFORE INSERT ON bulk_tickets
                FOR EACH ROW EXECUTE FUNCTION bulk_stamp_ticket();
            """);
        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }

    /// <summary>A context with <c>UseNpgsql</c> alone: the bulk verbs need no registration (spec 0090, FR-001).</summary>
    public BulkInsertDbContext CreateContext(string? connectionString = null) {
        return new BulkInsertDbContext(new DbContextOptionsBuilder<BulkInsertDbContext>()
            .UseNpgsql(connectionString ?? ConnectionString)
            .Options);
    }

    /// <summary>A context on a host that is never reached: a call that sends anything fails with a connection error.</summary>
    public static BulkInsertDbContext CreateOfflineContext() {
        return new BulkInsertDbContext(new DbContextOptionsBuilder<BulkInsertDbContext>()
            .UseNpgsql("Host=localhost;Port=1;Database=never-connected;Username=u;Password=p;Timeout=1")
            .Options);
    }
}

public sealed class BulkInsertDbContext(DbContextOptions<BulkInsertDbContext> options) : DbContext(options) {
    public DbSet<BulkOrder> Orders => Set<BulkOrder>();

    public DbSet<BulkAuditEvent> AuditEvents => Set<BulkAuditEvent>();

    public DbSet<BulkAnimal> Animals => Set<BulkAnimal>();

    public DbSet<BulkShipment> Shipments => Set<BulkShipment>();

    public DbSet<BulkCounter> Counters => Set<BulkCounter>();

    public DbSet<BulkReading> Readings => Set<BulkReading>();

    public DbSet<BulkTenantRow> TenantRows => Set<BulkTenantRow>();

    public DbSet<BulkValueRow> ValueRows => Set<BulkValueRow>();

    public DbSet<BulkSubscription> Subscriptions => Set<BulkSubscription>();

    public DbSet<BulkScore> Scores => Set<BulkScore>();

    public DbSet<BulkParent> Parents => Set<BulkParent>();

    public DbSet<BulkChild> Children => Set<BulkChild>();

    public DbSet<BulkTicket> Tickets => Set<BulkTicket>();

    public DbSet<BulkInvoice> Invoices => Set<BulkInvoice>();

    public DbSet<BulkTenantEvent> TenantEvents => Set<BulkTenantEvent>();

    public DbSet<BulkRate> Rates => Set<BulkRate>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<BulkOrder>(builder => {
            builder.ToTable("bulk_orders");
            builder.HasKey(order => order.Id);
            builder.Property(order => order.Name).HasMaxLength(200);
            builder.Property(order => order.Price).HasPrecision(18, 2);
            builder.Property(order => order.Status).HasConversion<string>().HasMaxLength(32);
        });

        modelBuilder.Entity<BulkAuditEvent>(builder => {
            builder.ToTable("bulk_audit_events");
            builder.HasKey(auditEvent => auditEvent.Id);
            builder.Property(auditEvent => auditEvent.Id).UseIdentityByDefaultColumn();
            builder.Property(auditEvent => auditEvent.RecordedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<BulkShipment>(builder => {
            builder.ToTable("bulk_shipments");
            builder.HasKey(shipment => shipment.Id);
            builder.ComplexProperty(shipment => shipment.Address, address => address.ComplexProperty(a => a.Geo));
        });

        modelBuilder.Entity<BulkCounter>(builder => {
            builder.ToTable("bulk_counters");
            builder.HasKey(counter => counter.Id);
            builder.HasIndex(counter => counter.Key).IsUnique();
        });

        modelBuilder.Entity<BulkReading>(builder => {
            builder.ToTable("bulk_readings");
            builder.HasKey(reading => reading.Id);
            builder.HasIndex(reading => new { reading.DeviceId, reading.At }).IsUnique();
        });

        modelBuilder.Entity<BulkTenantRow>(builder => {
            builder.ToTable("bulk_tenant_rows");
            builder.HasKey(row => row.Id);
        });

        modelBuilder.Entity<BulkValueRow>(builder => {
            builder.ToTable("bulk_value_rows");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Name).HasMaxLength(200);
            builder.Property(row => row.Price).HasPrecision(18, 2);
            builder.Property(row => row.Status).HasConversion<string>().HasMaxLength(32);
            builder.Property(row => row.Document).HasColumnType("jsonb");
            builder.Property(row => row.Code).HasConversion(DeviceCode.Converter);
            builder.Property(row => row.OptionalCode).HasConversion(DeviceCode.Converter);
        });

        modelBuilder.Entity<BulkSubscription>(builder => {
            builder.ToTable("bulk_subscriptions");
            builder.HasKey(subscription => subscription.Id);
            builder.HasIndex(subscription => subscription.Email).IsUnique().HasFilter("\"ArchivedAt\" IS NULL");
            builder.Property(subscription => subscription.UpdatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<BulkScoreTeam>(builder => {
            builder.ToTable("bulk_score_teams", "bulk_expr");
            builder.HasKey(team => team.Id);
        });

        modelBuilder.Entity<BulkScore>(builder => {
            // A schema of its own, so a stored row's column is written schema-qualified.
            builder.ToTable("bulk_scores", "bulk_expr");
            builder.HasKey(score => score.Id);
            builder.HasIndex(score => score.Key).IsUnique();
            builder.Property(score => score.Label).HasMaxLength(200);
            builder.Property(score => score.Price).HasPrecision(18, 2);
            builder.Property(score => score.Status).HasConversion<string>().HasMaxLength(32);
            builder.Property(score => score.Points).HasConversion<string>();
            // The alias the arrays mechanism gives its source, as a column name of the target.
            builder.Property(score => score.Alias).HasColumnName("s");
            builder.Property(score => score.Stamp).HasDefaultValueSql("now()");
            builder.ComplexProperty(score => score.Stats);
            builder.HasOne(score => score.Team).WithMany().HasForeignKey(score => score.TeamId);
        });

        modelBuilder.Entity<BulkParent>(builder => {
            builder.ToTable("bulk_parents");
            builder.HasKey(parent => parent.Id);
            builder.HasIndex(parent => parent.Name).IsUnique();
            // Random, so that a row matched to its instance by position would show.
            builder.Property(parent => parent.Token).HasDefaultValueSql("md5(random()::text)");
            builder.Property(parent => parent.NameLength).HasComputedColumnSql("length(\"Name\")", stored: true);
            builder.Property(parent => parent.CreatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<BulkChild>(builder => {
            builder.ToTable("bulk_children");
            builder.HasKey(child => child.Id);
            builder.HasOne<BulkParent>().WithMany().HasForeignKey(child => child.ParentId);
        });

        modelBuilder.Entity<BulkTicket>(builder => {
            builder.ToTable("bulk_tickets");
            builder.HasKey(ticket => ticket.Id);
            builder.Property(ticket => ticket.Id).HasDefaultValueSql("gen_random_uuid()");
            // Written by the fixture's BEFORE INSERT trigger, whatever the insert says.
            builder.Property(ticket => ticket.Stamp).ValueGeneratedOnAddOrUpdate();
        });

        modelBuilder.Entity<BulkInvoice>(builder => {
            builder.ToTable("bulk_invoices");
            builder.HasKey(invoice => invoice.Id);
            builder.Property(invoice => invoice.Number).HasConversion(DeviceCode.Converter);
            builder.HasIndex(invoice => invoice.Number).IsUnique();
            builder.Property(invoice => invoice.Token).HasConversion(DeviceCode.Converter)
                .HasDefaultValueSql("md5(random()::text)");
            builder.Property(invoice => invoice.UnitPrice).HasPrecision(18, 2);
            builder.Property(invoice => invoice.Total).HasPrecision(18, 2)
                .HasComputedColumnSql("\"Quantity\" * \"UnitPrice\"", stored: true);
            builder.Property(invoice => invoice.Version).IsRowVersion();
            builder.ComplexProperty(invoice => invoice.Audit,
                audit => audit.Property(a => a.CheckedAt).HasDefaultValueSql("now()"));
        });

        modelBuilder.Entity<BulkRate>(builder => {
            builder.ToTable("bulk_rates");
            builder.HasKey(rate => rate.Id);
            builder.Property(rate => rate.Value).HasPrecision(9, 2);
            builder.HasIndex(rate => new { rate.Currency, rate.Value }).IsUnique();
        });

        modelBuilder.Entity<BulkTenantEvent>(builder => {
            builder.ToTable("bulk_tenant_events");
            builder.HasKey(tenantEvent => tenantEvent.Id);
        });

        modelBuilder.Entity<BulkAnimal>(builder => {
            builder.ToTable("bulk_animals");
            builder.HasKey(animal => animal.Id);
            builder
                .HasDiscriminator<string>("kind")
                .HasValue<BulkAnimal>("animal")
                .HasValue<BulkDog>("dog")
                .HasValue<BulkCat>("cat");
        });
    }
}

public sealed class BulkOrder {
    public Guid Id { get; set; }

    public required string Name { get; set; }

    public string? Description { get; set; }

    public int Quantity { get; set; }

    public decimal Price { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public bool Active { get; set; }

    public BulkOrderStatus Status { get; set; }

    public int? Rating { get; set; }

    public string[]? Tags { get; set; }

    public byte[]? Payload { get; set; }
}

public enum BulkOrderStatus {
    Draft,
    Submitted,
    Shipped
}

/// <summary>Identity key + store default: both columns must be filled by the database, not the COPY.</summary>
public sealed class BulkAuditEvent {
    public long Id { get; set; }

    public required string Message { get; set; }

    public DateTimeOffset RecordedAt { get; set; }
}

/// <summary>Complex-property (value object) shapes, including nesting and a nullable inner member.</summary>
public sealed class BulkShipment {
    public Guid Id { get; set; }

    public required string Reference { get; set; }

    public required ShippingAddress Address { get; set; }
}

public sealed class ShippingAddress {
    public required string Street { get; set; }

    public string? Note { get; set; }

    public required GeoPoint Geo { get; set; }
}

public sealed class GeoPoint {
    public double Latitude { get; set; }

    public double Longitude { get; set; }
}

/// <summary>Upsert target: client-assigned PK plus an alternate unique index on <see cref="Key"/>.</summary>
public sealed class BulkCounter {
    public Guid Id { get; set; }

    public required string Key { get; set; }

    public int Count { get; set; }
}

/// <summary>Upsert by a unique index over two properties, beside a client-assigned primary key.</summary>
public sealed class BulkReading {
    public Guid Id { get; set; }

    public required string DeviceId { get; set; }

    public DateTimeOffset At { get; set; }

    public double Value { get; set; }

    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>A row of a table under a forced row-level security policy: a role may write only its own tenant's rows.</summary>
public sealed class BulkTenantRow {
    public Guid Id { get; set; }

    public required string Tenant { get; set; }

    public int Value { get; set; }
}

/// <summary>
/// Every value shape that travels as an array element: a converter to string, a mapped enum by number and by name,
/// a nullable value type with a converter, jsonb, numeric, bytea and the date and time types. No array column, so
/// all three mechanisms can carry it.
/// </summary>
public sealed class BulkValueRow {
    public Guid Id { get; set; }

    public required string Name { get; set; }

    public string? Note { get; set; }

    public int Quantity { get; set; }

    public long Big { get; set; }

    public double Ratio { get; set; }

    public decimal Price { get; set; }

    public DateTimeOffset At { get; set; }

    public DateOnly Day { get; set; }

    public TimeSpan Duration { get; set; }

    public bool Active { get; set; }

    public BulkOrderStatus Status { get; set; }

    public BulkOrderStatus? Stage { get; set; }

    public int? Rating { get; set; }

    public byte[]? Payload { get; set; }

    public string? Document { get; set; }

    public DeviceCode Code { get; set; }

    public DeviceCode? OptionalCode { get; set; }
}

/// <summary>A value object stored as its string through a value converter.</summary>
public readonly record struct DeviceCode(string Value) {
    public static readonly ValueConverter<DeviceCode, string> Converter = new(code => code.Value, value => new DeviceCode(value));
}

/// <summary>
/// The e-mail is unique among live rows only (a filtered unique index); an archived row may share it. The update
/// time is a database default, so the insert leaves it to the database.
/// </summary>
public sealed class BulkSubscription {
    public Guid Id { get; set; }

    public required string Email { get; set; }

    public string? Plan { get; set; }

    public int Seats { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// The target of the expression tests: a value of every kind the grammar of a value or a condition covers, nullable
/// and not; a property stored as text through a converter (<see cref="Status"/>) and one that is a number in C# but
/// text in the database (<see cref="Points"/>); a column named like the arrays' source alias; a complex property; a
/// database default the insert leaves out (<see cref="Stamp"/>); and a navigation.
/// </summary>
public sealed class BulkScore {
    public Guid Id { get; set; }

    public required string Key { get; set; }

    public int Hits { get; set; }

    public long Total { get; set; }

    public double Ratio { get; set; }

    public decimal Price { get; set; }

    public int? Best { get; set; }

    public int? Worst { get; set; }

    public bool Active { get; set; }

    public bool? Flag { get; set; }

    public required string Label { get; set; }

    public string? Note { get; set; }

    public BulkOrderStatus Status { get; set; }

    public BulkOrderStatus Level { get; set; }

    public BulkOrderStatus? Stage { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? SeenAt { get; set; }

    public int Points { get; set; }

    public int Alias { get; set; }

    public int? Result { get; set; }

    public bool? Outcome { get; set; }

    public DateTimeOffset Stamp { get; set; }

    public required ScoreStats Stats { get; set; }

    public Guid? TeamId { get; set; }

    public BulkScoreTeam? Team { get; set; }
}

public sealed class ScoreStats {
    public int Wins { get; set; }

    public int? Streak { get; set; }
}

public sealed class BulkScoreTeam {
    public Guid Id { get; set; }

    public required string Name { get; set; }
}

/// <summary>
/// A parent whose key the database generates (identity), with a random default, a computed column and a default the
/// insert leaves to the database; <see cref="Name"/> is unique.
/// </summary>
public sealed class BulkParent {
    public long Id { get; set; }

    public required string Name { get; set; }

    public string? Token { get; set; }

    public int NameLength { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A child of <see cref="BulkParent"/>, by a foreign key the database checks.</summary>
public sealed class BulkChild {
    public Guid Id { get; set; }

    public long ParentId { get; set; }

    public required string Label { get; set; }
}

/// <summary>
/// A key the database generates by a default (<c>gen_random_uuid()</c>), assigned through an init accessor, and a
/// column a trigger writes.
/// </summary>
public sealed class BulkTicket {
    public Guid Id { get; init; }

    public required string Subject { get; set; }

    public string? Stamp { get; set; }
}

/// <summary>
/// A client-assigned key beside a unique number stored through a converter; a random default stored through a
/// converter, a computed column, the row version (<c>xmin</c>) and a complex property's member with a default.
/// </summary>
public sealed class BulkInvoice {
    public Guid Id { get; set; }

    public DeviceCode Number { get; set; }

    public int Quantity { get; set; }

    public decimal UnitPrice { get; set; }

    public decimal Total { get; set; }

    public DeviceCode? Token { get; set; }

    public uint Version { get; set; }

    public required InvoiceAudit Audit { get; set; }
}

public sealed class InvoiceAudit {
    public string? Clerk { get; set; }

    public DateTimeOffset CheckedAt { get; set; }
}

/// <summary>A unique key with a numeric column of two decimals, which the database rounds an incoming value to.</summary>
public sealed class BulkRate {
    public Guid Id { get; set; }

    public required string Currency { get; set; }

    public decimal Value { get; set; }

    public string? Label { get; set; }
}

/// <summary>A row of a table under a forced row-level security policy, whose key the database generates.</summary>
public sealed class BulkTenantEvent {
    public long Id { get; set; }

    public required string Tenant { get; set; }

    public int Value { get; set; }
}

/// <summary>TPH base; intentionally inheritable so derived sets exercise the discriminator path.</summary>
public class BulkAnimal {
    public Guid Id { get; set; }

    public required string Name { get; set; }
}

public sealed class BulkDog : BulkAnimal {
    public string? FavoriteToy { get; set; }
}

public sealed class BulkCat : BulkAnimal {
    public bool Indoor { get; set; }
}

/// <summary>
/// Forces the mechanism of the bulk calls on one context, by name, so a theory can run one test through each.
/// <see langword="null"/> leaves the choice to the call.
/// </summary>
internal static class BulkMechanisms {
    public static IDisposable? Force(DbContext context, string? mechanism) {
        return mechanism is null
            ? null
            : BulkWriteExecutor.ForceMechanism(context, Enum.Parse<BulkWriteMechanism>(mechanism));
    }
}
