using AwesomeAssertions;
using Elarion.Abstractions.Serialization;
using Elarion.Settings;
using Elarion.Settings.DataProtection;
using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>
/// Secret settings over the SQL settings store on PostgreSQL with ASP.NET Core Data Protection, in an EF Core host and
/// an EF-free host: the row holds only the protected payload plus the scheme column, and re-protection converges legacy
/// plaintext. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecretSettingsIntegrationTests(PostgreSqlSettingsStoreFixture fixture)
    : IClassFixture<PostgreSqlSettingsStoreFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<StoreTestHost> CreateHostAsync(StoreHost kind) {
        return fixture.CreateHostAsync(kind, services => {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(SettingsTestJsonContext.Default));
            services.AddElarionSettings(o => o.AddDefinitions(TestSettings.All));
            services.AddElarionSettingsDataProtection(o => o.ReprotectOnStartup = false);
        });
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SecretValue_IsOnlyStoredProtected_WithSchemeColumn_AndReadsBackAsPlaintext(StoreHost kind) {
        await using var host = await CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        var manager = scope.Get<ISettingsManager>();
        var owner = SettingsScope.User($"it-{Guid.CreateVersion7():N}");

        var write = await manager.SetAsync(TestSettings.UserToken, "s3cr3t", owner, cancellationToken: Ct);

        write.IsSuccess.Should().BeTrue();
        var protection = await host.ScalarAsync<string>(
            "SELECT protection FROM elarion_settings WHERE owner = $1 AND key = 'user:token'", owner.Owner!);
        var value = await host.ScalarAsync<string>(
            "SELECT value FROM elarion_settings WHERE owner = $1 AND key = 'user:token'", owner.Owner!);
        protection.Should().Be(DataProtectionSettingValueProtector.SchemeId);
        value.Should().NotContain("s3cr3t");
        (await manager.GetAsync(TestSettings.UserToken, owner, Ct)).Should().Be("s3cr3t");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Reprotect_ConvergesLegacyPlaintextInTheDatabase(StoreHost kind) {
        await using var host = await CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<ISettingsStore>();
        var owner = SettingsScope.User($"it-{Guid.CreateVersion7():N}");
        await store.SetAsync(owner, "user:token", "\"plain\"", null, cancellationToken: Ct);
        var reprotector = scope.Get<ISettingReprotector>();

        var first = await reprotector.ReprotectAsync(owner, cancellationToken: Ct);
        var second = await reprotector.ReprotectAsync(owner, cancellationToken: Ct);

        first.Reprotected.Should().Be(1);
        second.Reprotected.Should().Be(0);
        (await store.GetAsync(owner, "user:token", Ct))!.Value.Protection.Should()
            .Be(DataProtectionSettingValueProtector.SchemeId);
        (await scope.Get<ISettingsManager>().GetAsync(TestSettings.UserToken, owner, Ct)).Should().Be("plain");
    }
}
