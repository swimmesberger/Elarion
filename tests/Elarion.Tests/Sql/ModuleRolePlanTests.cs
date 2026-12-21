using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Modules;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The database roles of a host with module roles (ADR-0172, ADR-0248): their names, the grants derived from the
/// migration plan as modules are added, disabled, removed and change their read surface, and the role the SQL session
/// takes on for a type of module code.
/// </summary>
public sealed class ModuleRolePlanTests {
    [Fact]
    public void AModuleRole_IsThePrefixAndTheSchema_AndTheApplicationRoleCannotCollideWithAnySchema() {
        ModuleRoleNames.Module("shop", "billing").Should().Be("shop_billing");
        ModuleRoleNames.Application("shop").Should().Be("shop$app");
        // A schema called app gets shop_app, never the application's role.
        ModuleRoleNames.Module("shop", "app").Should().NotBe(ModuleRoleNames.Application("shop"));
    }

    [Fact]
    public void ALongName_KeepsItsStartAndEndsInAHashOfTheWholeName_WithinSixtyThreeBytes() {
        var schema = new string('s', 80);

        var name = ModuleRoleNames.Module("shop", schema);
        var other = ModuleRoleNames.Module("shop", schema + "x");

        Encoding.UTF8.GetByteCount(name).Should().Be(ModuleRoleNames.MaxNameBytes);
        name.Should().StartWith("shop_sss").And.MatchRegex("_[0-9a-f]{8}$");
        other.Should().NotBe(name);
        ModuleRoleNames.Module("shop", schema).Should().Be(name);
    }

    [Fact]
    public void ALongName_IsCutAtAWholeCharacter() {
        var name = ModuleRoleNames.Module("shop", new string('ä', 40));

        Encoding.UTF8.GetByteCount(name).Should().BeLessThanOrEqualTo(ModuleRoleNames.MaxNameBytes);
        name[..^9].Should().MatchRegex("^shop_ä+$");
    }

    [Fact]
    public void ARoleName_IsQuotedAsAnIdentifier() {
        ModuleRoleNames.Quote("shop$app").Should().Be("\"shop$app\"");
        ModuleRoleNames.Quote("a\"b").Should().Be("\"a\"\"b\"");
    }

    [Fact]
    public void EveryStreamWithASchema_GetsARole_AndTheApplicationStreamRunsAsTheApplication() {
        var plan = Derive(Stream("billing", "billing"), Stream("shipping", "shipping"), new MigrationSessionStream());

        plan.Modules.Select(static m => m.Role).Should().Equal("shop_billing", "shop_shipping");
        plan.AllRoles.Should().Equal("shop$app", "shop_billing", "shop_shipping");
        plan.RoleOf("billing").Should().Be("shop_billing");
        plan.RoleOf(null).Should().Be("shop$app");
    }

    [Fact]
    public void TheLogin_InheritsEveryRole() {
        var plan = Derive(Stream("billing", "billing"), Stream("shipping", "shipping"));

        plan.MembershipStatements().Should().Equal(
            "GRANT \"shop$app\" TO \"app_login\" WITH INHERIT TRUE, SET TRUE",
            "GRANT \"shop_billing\" TO \"app_login\" WITH INHERIT TRUE, SET TRUE",
            "GRANT \"shop_shipping\" TO \"app_login\" WITH INHERIT TRUE, SET TRUE");
    }

    [Fact]
    public void AModuleSchema_IsTheModulesOwn_AndUsableByEveryOtherRole() {
        var plan = Derive(Stream("billing", "billing"), Stream("shipping", "shipping"));

        plan.SchemaStatements(plan.Modules[0]).Should().Equal(
            "GRANT USAGE, CREATE ON SCHEMA \"billing\" TO \"shop_billing\"",
            "GRANT USAGE ON SCHEMA \"billing\" TO \"shop$app\", \"shop_shipping\"");
    }

    [Fact]
    public void TheReadSurface_IsRevokedThenGranted_SoARelationThatLeftItIsTakenBack() {
        var plan = Derive(
            Stream("billing", "billing", "billing.invoice_totals", "billing.open_items", "shipping.parcels"),
            Stream("shipping", "shipping"));

        // Only the surface relations in the module's own schema, and only those that exist.
        plan.SurfaceStatements(plan.Modules[0], ["invoice_totals"]).Should().Equal(
            "REVOKE ALL ON ALL TABLES IN SCHEMA \"billing\" FROM \"shop$app\", \"shop_shipping\"",
            "REVOKE ALL ON ALL SEQUENCES IN SCHEMA \"billing\" FROM \"shop$app\", \"shop_shipping\"",
            "GRANT SELECT ON \"billing\".\"invoice_totals\" TO \"shop$app\", \"shop_shipping\"");
    }

    [Fact]
    public void ASurfaceChange_ChangesOnlyTheGrant() {
        var before = Derive(Stream("billing", "billing", "billing.invoice_totals"), Stream("shipping", "shipping"));
        var after = Derive(Stream("billing", "billing", "billing.open_items"), Stream("shipping", "shipping"));

        var granted = before.SurfaceStatements(before.Modules[0], ["invoice_totals", "open_items"]).Last();
        var regranted = after.SurfaceStatements(after.Modules[0], ["invoice_totals", "open_items"]).Last();

        granted.Should().EndWith("ON \"billing\".\"invoice_totals\" TO \"shop$app\", \"shop_shipping\"");
        regranted.Should().EndWith("ON \"billing\".\"open_items\" TO \"shop$app\", \"shop_shipping\"");
    }

    [Fact]
    public void AnEmptySurface_RevokesEverything() {
        var plan = Derive(Stream("billing", "billing"), Stream("shipping", "shipping"));

        plan.SurfaceStatements(plan.Modules[0], []).Should().HaveCount(2)
            .And.AllSatisfy(static statement => statement.Should().StartWith("REVOKE ALL"));
    }

    [Fact]
    public void AnAddedModule_BecomesAReaderOfTheOthers() {
        var before = Derive(Stream("billing", "billing"));
        var after = Derive(Stream("billing", "billing"), Stream("shipping", "shipping"));

        before.ReadersOf(before.Modules[0]).Should().Equal("shop$app");
        after.ReadersOf(after.Modules[0]).Should().Equal("shop$app", "shop_shipping");
    }

    [Fact]
    public void ADisabledModule_KeepsItsRole_AndARemovedOneLeavesThePlan() {
        // A disabled module's stream stays in the plan (its schema stays), so it keeps its role and its grants.
        var disabled = Derive(Stream("billing", "billing"), Stream("shipping", "shipping") with { Runs = false });
        var removed = Derive(Stream("billing", "billing"));

        disabled.Modules.Should().Contain(static m => m.Role == "shop_shipping" && !m.Runs);
        disabled.ReadersOf(disabled.Modules[0]).Should().Contain("shop_shipping");
        removed.AllRoles.Should().NotContain("shop_shipping");
    }

    [Fact]
    public void TheApplicationSchema_IsSharedWithTheModules_ButNotItsHistory() {
        var plan = Derive(Stream("billing", "billing"));

        plan.ApplicationSchemaStatements().Should().Equal(
            "GRANT USAGE, CREATE ON SCHEMA \"public\" TO \"shop$app\"",
            "GRANT USAGE ON SCHEMA \"public\" TO \"shop_billing\"");
        plan.SharedStatements(historyExists: true).Should().Equal(
            "GRANT SELECT, INSERT, UPDATE, DELETE, REFERENCES ON ALL TABLES IN SCHEMA \"public\" TO \"shop_billing\"",
            "GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA \"public\" TO \"shop_billing\"",
            "ALTER DEFAULT PRIVILEGES FOR ROLE \"shop$app\" IN SCHEMA \"public\" GRANT SELECT, INSERT, UPDATE, DELETE, " +
            "REFERENCES ON TABLES TO \"shop_billing\"",
            "ALTER DEFAULT PRIVILEGES FOR ROLE \"shop$app\" IN SCHEMA \"public\" GRANT USAGE, SELECT, UPDATE ON " +
            "SEQUENCES TO \"shop_billing\"",
            "REVOKE ALL ON TABLE \"public\".\"elarion_schema_history\" FROM \"shop_billing\"");
    }

    [Fact]
    public void AHostWithoutModuleSchemas_SharesNothing() {
        var plan = Derive(new MigrationSessionStream());

        plan.Modules.Should().BeEmpty();
        plan.SharedStatements(historyExists: true).Should().BeEmpty();
    }

    [Fact]
    public void TheSessionRole_IsTheRoleOfTheModuleWhoseStreamScopesTheType_TheLongestNamespaceWinning() {
        var assembly = typeof(ModuleRolePlanTests).Assembly;
        var roles = new PostgreSqlModuleRoles("shop", [
            new MigrationStream { Name = "tests", Schema = "tests", Scopes = [new MigrationStreamScope(assembly, "Elarion.Tests")] },
            new MigrationStream {
                Name = "sql", Schema = "sql", Scopes = [new MigrationStreamScope(assembly, "Elarion.Tests.SqlMapping")]
            },
            new MigrationStream { Name = "app", Scopes = [new MigrationStreamScope(typeof(string).Assembly)] }
        ]);

        roles.RoleOf(typeof(ModuleRolePlanTests)).Should().Be("\"shop_sql\"");
        roles.RoleOf(typeof(Elarion.Tests.Migrations.PostgreSqlMigrationsFixture)).Should().Be("\"shop_tests\"");
        // A stream without a schema has no role of its own: its code runs as the application's role.
        roles.RoleOf(typeof(string)).Should().BeNull();
        using (ModuleCode.Enter(typeof(string)))
            roles.CurrentRole().Should().Be("\"shop$app\"");
    }

    [Fact]
    public void TheSessionRole_FollowsTheModuleCodeThatRunsNow() {
        var roles = new PostgreSqlModuleRoles("shop", [
            new MigrationStream {
                Name = "sql", Schema = "sql",
                Scopes = [new MigrationStreamScope(typeof(ModuleRolePlanTests).Assembly, "Elarion.Tests.SqlMapping")]
            }
        ]);

        // Code in no module fails closed: it runs as the application's role, never as the login.
        roles.CurrentRole().Should().Be("\"shop$app\"");
        using (ModuleCode.Enter(typeof(ModuleRolePlanTests)))
            roles.CurrentRole().Should().Be("\"shop_sql\"");
        roles.CurrentRole().Should().Be("\"shop$app\"");
    }

    private static MigrationSessionStream Stream(string name, string schema, params string[] surface) {
        return new MigrationSessionStream { Name = name, Schema = schema, ReadSurface = surface, Runs = true };
    }

    private static ModuleRolePlan Derive(params MigrationSessionStream[] streams) {
        return ModuleRolePlan.Derive("shop", "app_login", new MigrationSessionPlan { Streams = streams }, "public",
            "elarion_schema_history");
    }
}
