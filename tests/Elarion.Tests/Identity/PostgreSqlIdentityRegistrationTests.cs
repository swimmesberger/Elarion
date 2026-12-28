using AwesomeAssertions;
using Elarion.Abstractions.Identity;
using Elarion.Identity.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>What the registration of the Identity stores on the SQL session accepts and refuses (spec 0139).</summary>
public sealed class PostgreSqlIdentityRegistrationTests {
    private static IdentityBuilder Builder<TUser, TRole>() where TUser : class where TRole : class {
        return new ServiceCollection().AddElarionIdentity<TUser, TRole>();
    }

    [Fact]
    public void Spec0139_FR012_TheHostWiring_NeedsNoStoreAndNoDbContext() {
        var services = new ServiceCollection();

        var builder = services.AddElarionIdentity<SqlUser, SqlRole>(configure: static options => options.AddDefaultTokenProviders = false);

        builder.UserType.Should().Be<SqlUser>();
        services.Should().Contain(static descriptor => descriptor.ServiceType == typeof(SignInManager<SqlUser>));
        services.Should().Contain(static descriptor => descriptor.ServiceType == typeof(ICurrentUser));
        services.Should().NotContain(static descriptor => descriptor.ServiceType == typeof(IUserStore<SqlUser>));
        services.Should().NotContain(static descriptor => descriptor.ServiceType == typeof(DataProtectorTokenProvider<SqlUser>));
    }

    [Fact]
    public void Spec0139_FR013_ThePackage_ReferencesNeitherEfCoreNorAspNetCore() {
        var references = typeof(PostgreSqlIdentityOptions).Assembly.GetReferencedAssemblies().Select(static name => name.Name!).ToArray();

        references.Should().NotContain(static name => name.Contains("EntityFramework"));
        references.Where(static name => name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)).Should().BeEmpty();
        typeof(ElarionAspNetIdentityServiceCollectionExtensions).Assembly.GetReferencedAssemblies()
            .Should().NotContain(static name => name.Name!.Contains("EntityFramework"));
    }

    [Fact]
    public void Spec0139_FR009_ARecordOfAnotherTable_IsRefused() {
        var register = () => Builder<SqlUser, SqlRole>()
            .AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>(static options => options.TablePrefix = "acct_");

        register.Should().Throw<InvalidOperationException>().WithMessage("*[SqlRecord(\"acct_users\")]*");
    }

    [Fact]
    public void Spec0139_FR009_ARecordWithoutAnIdentityColumn_IsRefused() {
        var register = () => Builder<HidingUser, SqlRole>().AddElarionPostgreSqlStores<HidingUser, SqlRole, Guid>();

        register.Should().Throw<InvalidOperationException>().WithMessage("*HidingUser does not map security_stamp*");
    }

    [Fact]
    public void Spec0139_FR009_ANumberedKeyTheDatabaseDoesNotAssign_IsRefused() {
        var register = () => Builder<UnnumberedUser, SqlNumberedRole>().AddElarionPostgreSqlStores<UnnumberedUser, SqlNumberedRole, int>(
            static options => {
                options.Schema = "auth";
                options.TablePrefix = "acct_";
            });

        register.Should().Throw<InvalidOperationException>().WithMessage("*[SqlKey, SqlGenerated] public override int Id*");
    }

    [Fact]
    public void Spec0139_FR009_ABuilderForOtherTypes_ASecondStoreAndAnUnsafeName_AreRefused() {
        var other = () => Builder<ApplicationUser, ApplicationRole>().AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>();
        var twice = () => Builder<SqlUser, SqlRole>().AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>()
            .AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>();
        var unsafeName = () => Builder<SqlUser, SqlRole>()
            .AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>(static options => options.Schema = "a; DROP TABLE users");

        other.Should().Throw<InvalidOperationException>().WithMessage("*ApplicationUser*SqlUser*");
        twice.Should().Throw<InvalidOperationException>().WithMessage("*registered already*");
        unsafeName.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Spec0139_FR014_ADirectoryOverAccountsInTheCatalog_IsRefused() {
        var services = Builder<SqlUser, SqlRole>()
            .AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>(static options => options.Store = MigrationStore.Catalog).Services;

        services.Invoking(static s => s.AddElarionPostgreSqlIdentityPeopleDirectory()).Should().Throw<NotSupportedException>();
        services.Invoking(static s => s.AddElarionPostgreSqlIdentityPrincipalDirectory<Guid>()).Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Spec0139_FR010_ADirectoryTheHostRegistered_IsKept() {
        var services = Builder<SqlUser, SqlRole>().AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>().Services;
        services.AddSingleton<IPeopleDirectory>(new InMemoryPeopleDirectory());

        services.AddElarionPostgreSqlIdentityPeopleDirectory();

        services.Where(static descriptor => descriptor.ServiceType == typeof(IPeopleDirectory)).Should().ContainSingle()
            .Which.ImplementationInstance.Should().BeOfType<InMemoryPeopleDirectory>();
    }

    [Fact]
    public void Spec0139_FR011_ThePrincipalDirectory_HasTheKeyTypeOfTheStores() {
        var services = Builder<SqlUser, SqlRole>().AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>().Services;

        services.Invoking(static s => s.AddElarionPostgreSqlIdentityPrincipalDirectory<int>())
            .Should().Throw<InvalidOperationException>();
        new ServiceCollection().Invoking(static s => s.AddElarionPostgreSqlIdentityPeopleDirectory())
            .Should().Throw<InvalidOperationException>();
    }
}

/// <summary>A user record that leaves out a column the stores need.</summary>
[SqlRecord("users")]
public sealed partial class HidingUser : IdentityUser<Guid> {
    [SqlKey] public override Guid Id { get; set; }

    [SqlIgnore] public override string? SecurityStamp { get; set; }
}

/// <summary>A user record whose number nobody assigns.</summary>
[SqlRecord("auth.acct_users")]
public sealed partial class UnnumberedUser : IdentityUser<int> {
    [SqlKey] public override int Id { get; set; }
}
