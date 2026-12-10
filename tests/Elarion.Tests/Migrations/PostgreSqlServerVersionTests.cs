using AwesomeAssertions;
using Elarion.Sql.PostgreSql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>ADR-0177: the database commands refuse a PostgreSQL server older than 16, naming the version found.</summary>
public sealed class PostgreSqlServerVersionTests {
    [Theory]
    [InlineData(15, 8, "15.8")]
    [InlineData(14, 0, "14.0 (Debian 14.0-1.pgdg110+1)")]
    [InlineData(9, 6, "9.6.24")]
    public void AServerOlderThan16_IsRefused_WithTheVersionFound(int major, int minor, string reported) {
        var check = () => PostgreSqlServerVersion.EnsureSupported(new Version(major, minor), reported);

        check.Should().Throw<NotSupportedException>()
            .WithMessage($"*PostgreSQL 16 or later*runs PostgreSQL {reported} (server_version_num {major * 10000 + minor})*");
    }

    [Theory]
    [InlineData(16, 0)]
    [InlineData(17, 4)]
    [InlineData(18, 1)]
    public void AServerOf16OrLater_IsAccepted(int major, int minor) {
        var check = () => PostgreSqlServerVersion.EnsureSupported(new Version(major, minor), $"{major}.{minor}");

        check.Should().NotThrow();
    }
}
