using AwesomeAssertions;
using Elarion.EntityFrameworkCore.BulkOperations;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// Docker-free tests over model metadata only: which columns the COPY plan selects, and that
/// unsupported mapping shapes fail loud with actionable messages before the database is touched.
/// </summary>
public sealed class BulkCopyPlanTests {
    private static BulkInsertDbContext CreateOfflineContext() {
        return BulkOperationsFixture.CreateOfflineContext();
    }

    [Fact]
    public void Plan_SkipsIdentityAndStoreDefaultColumns() {
        using var context = CreateOfflineContext();
        var plan = BulkCopyPlan<BulkAuditEvent>.Create(context);

        plan.CopyCommand.Should().Be("""COPY bulk_audit_events ("Message") FROM STDIN (FORMAT BINARY)""");
    }

    [Fact]
    public void Plan_IncludesClientGeneratedKeyAndAllValueColumns() {
        using var context = CreateOfflineContext();
        var plan = BulkCopyPlan<BulkOrder>.Create(context);

        // The conventional Guid key is client-generated (no store default), so the caller's value is written.
        plan.CopyCommand.Should().Contain("\"Id\"");
        plan.CopyCommand.Should().Contain("\"Status\"");
        plan.ColumnWriters.Should().HaveCount(11);
        plan.RequiresExactRuntimeType.Should().BeFalse();
    }

    [Fact]
    public void Plan_ForTphType_CarriesDiscriminatorAndExactTypeGuard() {
        using var context = CreateOfflineContext();
        var dogPlan = BulkCopyPlan<BulkDog>.Create(context);
        var basePlan = BulkCopyPlan<BulkAnimal>.Create(context);

        dogPlan.CopyCommand.Should().Contain("kind");
        dogPlan.RequiresExactRuntimeType.Should().BeFalse("BulkDog has no derived types");
        basePlan.RequiresExactRuntimeType.Should().BeTrue("BulkAnimal has derived types");
    }

    [Fact]
    public void Resolver_UnmodeledType_Throws() {
        using var context = CreateOfflineContext();
        var act = () => BulkInsertTargetResolver.Resolve(context.Model, typeof(BulkCopyPlanTests));

        act.Should().Throw<InvalidOperationException>().WithMessage("*not part of the EF Core model*");
    }

    [Fact]
    public void Resolver_ShadowProperty_Throws() {
        using var context = new UnsupportedShapesDbContext();
        var act = () => BulkInsertTargetResolver.Resolve(context.Model, typeof(ShadowRow));

        act.Should().Throw<NotSupportedException>().WithMessage("*shadow property*");
    }

    [Fact]
    public void Resolver_OwnedNavigation_Throws() {
        using var context = new UnsupportedShapesDbContext();
        var act = () => BulkInsertTargetResolver.Resolve(context.Model, typeof(OwnerRow));

        act.Should().Throw<NotSupportedException>().WithMessage("*owned*");
    }

    [Fact]
    public void Plan_FlattensComplexPropertiesIntoColumns() {
        using var context = CreateOfflineContext();
        var plan = BulkCopyPlan<BulkShipment>.Create(context);

        // Id + Reference + Address.{Street, Note} + Address.Geo.{Latitude, Longitude}
        plan.ColumnWriters.Should().HaveCount(6);
        plan.CopyCommand.Should().Contain("Street").And.Contain("Latitude");
    }

    [Fact]
    public void Resolver_ComplexCollection_Throws() {
        using var context = new UnsupportedShapesDbContext();
        var act = () => BulkInsertTargetResolver.Resolve(context.Model, typeof(ComplexCollectionRow));

        act.Should().Throw<NotSupportedException>().WithMessage("*complex collection*");
    }

    [Fact]
    public void Resolver_TptChild_Throws() {
        using var context = new UnsupportedShapesDbContext();
        var act = () => BulkInsertTargetResolver.Resolve(context.Model, typeof(TptChild));

        act.Should().Throw<NotSupportedException>().WithMessage("*more than one table*");
    }

    [Fact]
    public async Task Spec0090_FR031_ARefusedShape_FailsBeforeAStatementIsSent() {
        // The context's host is never reached, so a refusal that came after a statement would be a connection error.
        await using var context = new UnsupportedShapesDbContext();

        var act = async () => await context.Set<ShadowRow>().ExecuteInsertAsync(
            [new ShadowRow { Id = Guid.CreateVersion7() }], TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*shadow property*");
    }

    private sealed class UnsupportedShapesDbContext() : DbContext(
        new DbContextOptionsBuilder<UnsupportedShapesDbContext>()
            .UseNpgsql("Host=localhost;Port=1;Database=never-connected;Username=u;Password=p;Timeout=1")
            .Options) {
        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            modelBuilder.Entity<ShadowRow>(builder => {
                builder.HasKey(row => row.Id);
                builder.Property<string>("ShadowValue");
            });

            modelBuilder.Entity<OwnerRow>(builder => {
                builder.HasKey(row => row.Id);
                builder.OwnsOne(row => row.Address);
            });

            modelBuilder.Entity<ComplexCollectionRow>(builder => {
                builder.HasKey(row => row.Id);
                builder.ComplexCollection(row => row.Amounts).ToJson();
            });

            modelBuilder.Entity<TptBase>(builder => {
                builder.HasKey(row => row.Id);
                builder.ToTable("tpt_base");
            });
            modelBuilder.Entity<TptChild>(builder => builder.ToTable("tpt_child"));
        }
    }

    private sealed class ShadowRow {
        public Guid Id { get; set; }
    }

    private sealed class OwnerRow {
        public Guid Id { get; set; }

        public Address? Address { get; set; }
    }

    private sealed class Address {
        public string? Street { get; set; }
    }

    private sealed class ComplexCollectionRow {
        public Guid Id { get; set; }

        public required List<Money> Amounts { get; set; }
    }

    private sealed record Money(decimal Amount, string Currency);

    private class TptBase {
        public Guid Id { get; set; }
    }

    private sealed class TptChild : TptBase {
        public string? Extra { get; set; }
    }
}
