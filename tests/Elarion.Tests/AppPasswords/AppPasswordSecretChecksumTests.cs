using System.Text.RegularExpressions;
using AwesomeAssertions;
using Elarion.AppPasswords;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// The checksum at the end of a new secret (spec 0108). The expected values come from Python's <c>zlib.crc32</c>, with the
/// lines the published page shows, so they hold the format and not this implementation.
/// </summary>
public sealed class AppPasswordSecretChecksumTests {
    private const string Published = "elap_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA0ghnEZ";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(Published)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA0DofJ8")]
    [InlineData("elap_02AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAC0pkwAf")]
    public void Spec0108_FR002_FR004_AChecksumComputedElsewhere_IsRight(string secret) {
        AppPasswordSecrets.HasValidChecksum(secret).Should().BeTrue();
    }

    [Theory]
    [InlineData("elap_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA0ghnEz")] // the checksum differs by case
    [InlineData("elap_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB0ghnEZ")] // a random character differs
    [InlineData("acme_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA0ghnEZ")] // the prefix differs
    [InlineData("elap_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // issued before
    [InlineData(Published + " ")]
    [InlineData("elap_0ghnEZ")]
    [InlineData("0ghnEZ")]
    [InlineData("")]
    [InlineData(null)]
    public void Spec0108_FR004_AnythingElse_IsNot(string? text) {
        AppPasswordSecrets.HasValidChecksum(text).Should().BeFalse();
    }

    [Fact]
    public void Spec0108_FR004_ATextWithOtherCharacters_IsNot_EvenWithTheRightChecksum() {
        // zlib.crc32 over the UTF-8 bytes of "elap." + 43 * "A"; a secret holds no dot.
        AppPasswordSecrets.HasValidChecksum("elap.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA0HP8Pb").Should().BeFalse();
    }

    [Theory]
    [InlineData("elap_")]
    [InlineData("")]
    [InlineData("an-application-s_prefix_of_32_ch")]
    public void Spec0108_FR001_FR003_AGeneratedSecret_HasTheForm_AndItsChecksum(string prefix) {
        for (var i = 0; i < 200; i++) {
            var secret = AppPasswordSecrets.Generate(prefix);

            secret.Should().MatchRegex($"^{Regex.Escape(prefix)}[A-Za-z0-9_-]{{43}}[0-4][0-9A-Za-z]{{5}}$");
            AppPasswordSecrets.HasValidChecksum(secret).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData("elap_c3RvcmVkLWJ5LWFuLWVhcmxpZXItdmVyc2lvbi1vZi1pdA")] // issued before secrets had a checksum
    [InlineData("elap_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA0ghnEz")] // the form of a new one, a wrong checksum
    [InlineData("legacy password äöü")] // moved over from an application's own store
    public async Task Spec0108_FR005_FR006_AStoredSecret_Verifies_WhateverItsChecksum_AndIsRotatedToOneWithIt(string secret) {
        await using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddElarionAppPasswords()
            .AddElarionInMemoryAppPasswordStore()
            .BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var appPasswords = scope.ServiceProvider.GetRequiredService<IAppPasswords>();
        var id = Guid.CreateVersion7();
        await provider.GetRequiredService<IAppPasswordStore>().AddAsync(new AppPasswordRecord {
            Id = id, UserId = "user-1", Name = "Phone", Scope = AppPasswordScope.Dav,
            Hash = AppPasswordSecrets.ComputeHash(secret), CreatedAt = DateTimeOffset.UtcNow,
        }, 10, Ct);

        AppPasswordSecrets.HasValidChecksum(secret).Should().BeFalse();
        (await appPasswords.VerifyAsync(secret, AppPasswordScope.Dav, Ct))!.Id.Should().Be(id.ToString());

        var successor = (await appPasswords.RotateAsync("user-1", id, cancellationToken: Ct)).Value;
        AppPasswordSecrets.HasValidChecksum(successor.Secret).Should().BeTrue();
        (await appPasswords.VerifyAsync(successor.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();
    }
}
