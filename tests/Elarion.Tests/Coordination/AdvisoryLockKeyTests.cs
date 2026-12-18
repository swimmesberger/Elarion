using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Devices.PostgreSql;
using Xunit;

namespace Elarion.Tests.Coordination;

public sealed class AdvisoryLockKeyTests {
    [Fact]
    public void Text_JoinsScopeAndKeyWithTheSeparator() {
        AdvisoryLockKey.Text("billing-account", "42").Should().Be("billing-account:42");
    }

    [Theory]
    [InlineData("")]
    [InlineData("a:b")]
    [InlineData("elarion.devices.pairing")]
    [InlineData("elarion.mine")]
    public void Text_RejectsEmptyAmbiguousAndReservedScopes(string scope) {
        var act = () => AdvisoryLockKey.Text(scope, "42");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void FrameworkScopes_AreReservedAndFormatLikeApplicationScopes() {
        AdvisoryLockKey.Scopes.DevicePairing.Should().StartWith(AdvisoryLockKey.ReservedScopePrefix);
        AdvisoryLockKey.Scopes.AuditSeal.Should().StartWith(AdvisoryLockKey.ReservedScopePrefix);
        AdvisoryLockKey.FrameworkText(AdvisoryLockKey.Scopes.AuditSeal, "chain")
            .Should().Be("elarion.auditing.seal:chain");
    }

    [Fact]
    public void DevicePairingStore_LocksTheDocumentedFrameworkKey() {
        PostgreSqlPairingCodeStore.PairingLockKey("device-7")
            .Should().Be("elarion.devices.pairing:device-7");
    }
}
