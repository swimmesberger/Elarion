using Microsoft.EntityFrameworkCore;

namespace Elarion.Authorization.EntityFrameworkCore;

/// <summary>Maps the Elarion resource-grants table onto a <see cref="ModelBuilder"/>, for reading.</summary>
public static class ResourceGrantsModelBuilderExtensions {
    /// <summary>
    /// Maps <see cref="ResourceGrantEntity"/> onto <c>elarion_resource_grants</c>, so a <c>[ResourceFilter(Shared =
    /// true)]</c> rule can query the shares in the same statement as the list query. The table belongs to the
    /// resource-grants store (<c>AddElarionPostgreSqlResourceGrants</c>, ADR-0145): its migration stream creates it, and
    /// this mapping is excluded from your EF Core migrations, so they neither create nor drop it.
    /// </summary>
    /// <remarks>
    /// The table and column names are fixed (<c>resource_type</c>, <c>resource_id</c>, <c>principal_kind</c>,
    /// <c>principal_id</c>, <c>operation</c>), because the store writes them. Call it in <c>OnModelCreating</c>, after
    /// <c>ConfigureElarion(modelBuilder)</c> on a generated context.
    /// </remarks>
    /// <param name="modelBuilder">The model builder to configure.</param>
    public static ModelBuilder ApplyElarionResourceGrants(this ModelBuilder modelBuilder) {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<ResourceGrantEntity>(builder => {
            builder.ToTable("elarion_resource_grants", static table => table.ExcludeFromMigrations());
            builder.HasKey(grant => new {
                grant.ResourceType,
                grant.ResourceId,
                grant.PrincipalKind,
                grant.PrincipalId,
                grant.Operation
            });

            builder.Property(grant => grant.ResourceType).HasColumnName("resource_type").HasMaxLength(128);
            builder.Property(grant => grant.ResourceId).HasColumnName("resource_id").HasMaxLength(256);
            builder.Property(grant => grant.PrincipalKind).HasColumnName("principal_kind").HasMaxLength(32);
            builder.Property(grant => grant.PrincipalId).HasColumnName("principal_id").HasMaxLength(256);
            builder.Property(grant => grant.Operation).HasColumnName("operation").HasMaxLength(64);
        });

        return modelBuilder;
    }
}
