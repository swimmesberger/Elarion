using AwesomeAssertions;
using Elarion.AppPasswords;
using Elarion.AppPasswords.PostgreSql;
using Elarion.AppPasswords.PostgreSql.Migrations;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>What <c>AddElarionPostgreSqlAppPasswords</c> registers (ADR-0145).</summary>
public sealed class AppPasswordPostgreSqlRegistrationTests {
    [Fact]
    public void Registration_ReplacesTheInMemoryStore_WithTheSessionStore() {
        var services = new ServiceCollection();
        services.AddElarionInMemoryAppPasswordStore();

        services.AddElarionPostgreSqlAppPasswords();

        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(IAppPasswordStore))
            .Which.ImplementationType.Should().Be<PostgreSqlAppPasswordStore>();
    }

    [Fact]
    public void Registration_RegistersItsMigrationStreamAndTableStep_Once() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlAppPasswords();
        services.AddElarionPostgreSqlAppPasswords();

        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Name.Should().Be("Elarion.AppPasswords");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_app_passwords_schema_history");
        provider.GetServices<ICodeMigration>().Should().ContainSingle()
            .Which.Should().BeOfType<AppPasswordsTableMigration>()
            .Which.Version.Should().Be("1");
    }
}
