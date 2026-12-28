using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elarion.Tests.Identity;

/// <summary>An application's user on EF Core.</summary>
public sealed class ApplicationUser : IdentityUser<Guid>;

/// <summary>An application's role on EF Core.</summary>
public sealed class ApplicationRole : IdentityRole<Guid>;

/// <summary>
/// The mapping an application writes when it keeps its accounts on EF Core (spec 0152, FR-013), with the names Elarion's
/// own model gave the tables. docs/capabilities/entity-framework.mdx prints it: change both together.
/// </summary>
internal static class AccountTables {
    public static void MapAccounts(this ModelBuilder model) {
        model.Entity<ApplicationUser>(user => {
            Map(user, "users", typeof(IdentityUser<Guid>));
            user.Property(row => row.Id).ValueGeneratedOnAdd();
            user.Property(row => row.UserName).HasMaxLength(256);
            user.Property(row => row.NormalizedUserName).HasMaxLength(256);
            user.Property(row => row.Email).HasMaxLength(256);
            user.Property(row => row.NormalizedEmail).HasMaxLength(256);
            user.Property(row => row.ConcurrencyStamp).IsConcurrencyToken();
            user.HasIndex(row => row.NormalizedUserName, "ix_users_normalized_user_name").IsUnique();
            user.HasIndex(row => row.NormalizedEmail, "ix_users_normalized_email");
        });
        model.Entity<ApplicationRole>(role => {
            Map(role, "roles", typeof(IdentityRole<Guid>));
            role.Property(row => row.Id).ValueGeneratedOnAdd();
            role.Property(row => row.Name).HasMaxLength(256);
            role.Property(row => row.NormalizedName).HasMaxLength(256);
            role.Property(row => row.ConcurrencyStamp).IsConcurrencyToken();
            role.HasIndex(row => row.NormalizedName, "ix_roles_normalized_name").IsUnique();
        });
        model.Entity<IdentityUserClaim<Guid>>(claim => {
            Map(claim, "user_claims", typeof(IdentityUserClaim<Guid>));
            claim.HasOne<ApplicationUser>().WithMany().HasForeignKey(row => row.UserId);
        });
        model.Entity<IdentityUserLogin<Guid>>(login => {
            Map(login, "user_logins", typeof(IdentityUserLogin<Guid>));
            login.HasKey(row => new { row.LoginProvider, row.ProviderKey });
            login.HasOne<ApplicationUser>().WithMany().HasForeignKey(row => row.UserId);
        });
        model.Entity<IdentityUserToken<Guid>>(token => {
            Map(token, "user_tokens", typeof(IdentityUserToken<Guid>));
            token.HasKey(row => new { row.UserId, row.LoginProvider, row.Name });
            token.HasOne<ApplicationUser>().WithMany().HasForeignKey(row => row.UserId);
        });
        model.Entity<IdentityRoleClaim<Guid>>(claim => {
            Map(claim, "role_claims", typeof(IdentityRoleClaim<Guid>));
            claim.HasOne<ApplicationRole>().WithMany().HasForeignKey(row => row.RoleId);
        });
        model.Entity<IdentityUserRole<Guid>>(member => {
            Map(member, "user_roles", typeof(IdentityUserRole<Guid>));
            member.HasKey(row => new { row.UserId, row.RoleId });
            member.HasOne<ApplicationUser>().WithMany().HasForeignKey(row => row.UserId);
            member.HasOne<ApplicationRole>().WithMany().HasForeignKey(row => row.RoleId);
        });

        // Identity's own columns only: a column the application added to its user type keeps its name.
        static void Map(EntityTypeBuilder entity, string table, Type identity) {
            entity.ToTable(table);
            foreach (var property in identity.GetProperties())
                entity.Property(property.Name).HasColumnName(JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name));
        }
    }
}

/// <summary>A context that holds the accounts and nothing else.</summary>
public sealed class AccountsDbContext(DbContextOptions<AccountsDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.MapAccounts();
    }
}
