using System.Security.Claims;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Identity;

/// <summary>An application's user on the SQL session: Identity's own columns and one of its own.</summary>
[SqlRecord("users")]
public sealed partial class SqlUser : IdentityUser<Guid> {
    [SqlKey] public override Guid Id { get; set; }

    public string? DisplayName { get; set; }
}

/// <summary>An application's role on the SQL session.</summary>
[SqlRecord("roles")]
public sealed partial class SqlRole : IdentityRole<Guid> {
    [SqlKey] public override Guid Id { get; set; }
}

/// <summary>A user with a text id, as a stock <c>IdentityUser</c> has.</summary>
[SqlRecord("users")]
public sealed partial class SqlTextUser : IdentityUser<string> {
    [SqlKey] public override string Id { get; set; } = null!;
}

/// <summary>A role with a text id.</summary>
[SqlRecord("roles")]
public sealed partial class SqlTextRole : IdentityRole<string> {
    [SqlKey] public override string Id { get; set; } = null!;
}

/// <summary>A user the database numbers, in a schema and under a prefix.</summary>
[SqlRecord("auth.acct_users")]
public sealed partial class SqlNumberedUser : IdentityUser<int> {
    [SqlKey, SqlGenerated] public override int Id { get; set; }
}

/// <summary>A role the database numbers, in a schema and under a prefix.</summary>
[SqlRecord("auth.acct_roles")]
public sealed partial class SqlNumberedRole : IdentityRole<int> {
    [SqlKey, SqlGenerated] public override int Id { get; set; }
}

/// <summary>The application's own step: the column its user type adds.</summary>
public sealed class AddDisplayNameMigration : ICodeMigration {
    public string Version => "20260901120000";

    public string Description => "Add the display name of a user";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync("ALTER TABLE users ADD COLUMN display_name text", cancellationToken);
    }
}

/// <summary>PostgreSQL databases whose Identity tables the migration stream of the package created (spec 0139).</summary>
public sealed class PostgreSqlIdentityFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        AddWebParts(services);
        services
            .AddElarionIdentity<SqlUser, SqlRole>(identity => {
                identity.Lockout.MaxFailedAccessAttempts = 2;
                identity.User.RequireUniqueEmail = true;
            })
            .AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>();
        services.AddCodeMigration<AddDisplayNameMigration>();
        services.AddElarionPostgreSqlIdentityPeopleDirectory(new SqlStatement($"coalesce(display_name, user_name)"));
        services.AddElarionPostgreSqlIdentityPrincipalDirectory<Guid>();
    }

    /// <summary>What a web host has and a test host lacks; keys of data protection stay in memory.</summary>
    public static void AddWebParts(IServiceCollection services) {
        services.AddLogging();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
    }

    /// <summary>A password for one test, made up on the spot.</summary>
    public static string NewPassword() {
        return "Aa1!" + Guid.CreateVersion7().ToString("N");
    }
}

/// <summary>Identity's managers in one request scope.</summary>
internal static class IdentityScopeExtensions {
    public static UserManager<SqlUser> Users(this StoreTestScope scope) {
        return scope.Get<UserManager<SqlUser>>();
    }

    public static RoleManager<SqlRole> Roles(this StoreTestScope scope) {
        return scope.Get<RoleManager<SqlRole>>();
    }

    /// <summary>The sign-in manager, with the request it issues its cookie on.</summary>
    public static SignInManager<TUser> SignIn<TUser>(this StoreTestScope scope, HttpContext? request = null) where TUser : class {
        var context = request ?? new DefaultHttpContext();
        context.RequestServices = scope.Services;
        scope.Get<IHttpContextAccessor>().HttpContext = context;
        return scope.Get<SignInManager<TUser>>();
    }

    public static async Task<SqlUser> SignUpAsync(this StoreTestScope scope, string? password = null, string? name = null) {
        name ??= "user" + Guid.CreateVersion7().ToString("N");
        var user = new SqlUser { UserName = name, Email = name + "@example.test" };
        var result = password is null
            ? await scope.Users().CreateAsync(user)
            : await scope.Users().CreateAsync(user, password);
        result.ThrowOnFailure();
        return user;
    }

    public static async Task<SqlRole> NewRoleAsync(this StoreTestScope scope, params Claim[] claims) {
        var role = new SqlRole { Name = "role" + Guid.CreateVersion7().ToString("N") };
        (await scope.Roles().CreateAsync(role)).ThrowOnFailure();
        foreach (var claim in claims) (await scope.Roles().AddClaimAsync(role, claim)).ThrowOnFailure();
        return role;
    }

    public static void ThrowOnFailure(this IdentityResult result) {
        if (!result.Succeeded) throw new InvalidOperationException(result.ToString());
    }
}
