using AwesomeAssertions;
using Elarion.Blobs;
using Elarion.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore;

/// <summary>
/// Model-level cover for the opt-in enum convention: what the built model actually claims, against a
/// real provider's model services (SQLite — no connection is opened, but the conventions and type-mapping
/// source are the real ones, unlike the banned InMemory provider).
/// <para>
/// <see cref="BlobMetadata"/> stands in for the hazard the assembly scope exists for: an entity owned by another
/// package, mapped into the same <c>DbContext</c>, whose enum column must not be silently re-typed.
/// </para>
/// </summary>
public sealed class ElarionValueConventionsModelTests {
    [Fact]
    public void EnumStringConversions_ApplyToEnumProperties_IncludingNullable() {
        using var context = CreateContext();

        ProviderClrType(context, nameof(ConventionWidget.Status)).Should().Be(typeof(string));
        ProviderClrType(context, nameof(ConventionWidget.OptionalStatus)).Should().Be(typeof(string));
    }

    [Fact]
    public void EnumStringConversions_ScopedToEntityAssemblies_SkipAnotherPackagesEntity() {
        using var context = CreateContext();

        // Scoped to the test assembly, so the foreign package's enum column keeps its packaged shape (EF's own
        // enum-to-ordinal mapping) — the pass must never make a schema change on a model someone else owns.
        ForeignStateProviderClrType(context).Should().Be(typeof(int));
    }

    [Fact]
    public void EnumStringConversions_Unscoped_CoverEveryEntityInTheModel() {
        using var context = new UnscopedConventionsDbContext(
            new DbContextOptionsBuilder<UnscopedConventionsDbContext>()
                .UseSqlite("Data Source=:memory:")
                .Options);

        // The documented blast radius of the argument-less call: the foreign entity is converted too.
        ProviderClrType(context, nameof(ConventionWidget.Status)).Should().Be(typeof(string));
        ForeignStateProviderClrType(context).Should().Be(typeof(string));
    }

    [Fact]
    public void EnumStringConversions_LeaveExplicitConfigurationAlone() {
        using var context = CreateContext();

        // HasConversion<int>() — an explicit provider type.
        ProviderClrType(context, nameof(ConventionWidget.OrdinalStatus)).Should().Be(typeof(int));

        // HasConversion(to, from) — an explicit converter instance storing a one-character code.
        ProviderClrType(context, nameof(ConventionWidget.CodedStatus)).Should().Be(typeof(string));
        var coded = Property(context, nameof(ConventionWidget.CodedStatus)).GetTypeMapping().Converter!;
        coded.ConvertToProvider(ConventionStatus.Retired).Should().Be("R");
    }

    [Fact]
    public void EnumStringConversions_LeaveNonEnumPropertiesAlone() {
        using var context = CreateContext();

        Property(context, nameof(ConventionWidget.Name)).GetTypeMapping().Converter.Should().BeNull();
        Property(context, nameof(ConventionWidget.Count)).GetTypeMapping().Converter.Should().BeNull();
    }

    private static Type? ProviderClrType(DbContext context, string propertyName) {
        return Property(context, propertyName).GetTypeMapping().Converter?.ProviderClrType;
    }

    private static Type? ForeignStateProviderClrType(DbContext context) {
        var entityType = context.Model.FindEntityType(typeof(BlobMetadata));
        entityType.Should().NotBeNull("the foreign package's entity should be mapped into this model");
        return entityType!.FindProperty(nameof(BlobMetadata.State))!.GetTypeMapping().Converter?.ProviderClrType;
    }

    private static IProperty Property(DbContext context, string propertyName) {
        var entityType = context.Model.FindEntityType(typeof(ConventionWidget));
        entityType.Should().NotBeNull();
        var property = entityType!.FindProperty(propertyName);
        property.Should().NotBeNull($"'{propertyName}' should be mapped");
        return property!;
    }

    private static ConventionsDbContext CreateContext() {
        // Model building needs provider services, not a live connection.
        return new ConventionsDbContext(new DbContextOptionsBuilder<ConventionsDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options);
    }
}

internal enum ConventionStatus {
    Draft,
    Active,
    Retired
}

internal sealed class ConventionWidget {
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Count { get; set; }
    public ConventionStatus Status { get; set; }
    public ConventionStatus? OptionalStatus { get; set; }
    public ConventionStatus OrdinalStatus { get; set; }
    public ConventionStatus CodedStatus { get; set; }
}

/// <summary>Shared mapping for both convention contexts, so only the scoping call differs between them.</summary>
internal static class ConventionModel {
    public static void Configure(ModelBuilder modelBuilder) {
        modelBuilder.Entity<ConventionWidget>(builder => {
            builder.HasKey(widget => widget.Id);
            builder.Property(widget => widget.OrdinalStatus).HasConversion<int>();
            builder.Property(widget => widget.CodedStatus).HasConversion(
                status => status.ToString().Substring(0, 1),
                code => code == "R" ? ConventionStatus.Retired :
                    code == "A" ? ConventionStatus.Active : ConventionStatus.Draft);
        });

        // An entity owned by another Elarion package, mapped into the same context the way a consumer would.
        modelBuilder.Entity<BlobMetadata>(builder => builder.HasKey(blob => blob.Id));
    }
}

internal sealed class ConventionsDbContext(DbContextOptions<ConventionsDbContext> options) : DbContext(options) {
    public DbSet<ConventionWidget> Widgets => Set<ConventionWidget>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        ConventionModel.Configure(modelBuilder);

        // The post-pass runs last, after the entity configurations, scoped to the entities this assembly owns.
        modelBuilder.UseElarionEnumStringConversions(typeof(ConventionWidget).Assembly);
    }
}

/// <summary>The argument-less call, whose documented blast radius covers every entity in the model.</summary>
internal sealed class UnscopedConventionsDbContext(DbContextOptions<UnscopedConventionsDbContext> options)
    : DbContext(options) {
    public DbSet<ConventionWidget> Widgets => Set<ConventionWidget>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        ConventionModel.Configure(modelBuilder);
        modelBuilder.UseElarionEnumStringConversions();
    }
}
