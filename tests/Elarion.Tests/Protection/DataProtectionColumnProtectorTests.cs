using AwesomeAssertions;
using Elarion.Abstractions.Protection;
using Elarion.DataProtection;
using Elarion.Settings;
using Elarion.Settings.DataProtection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Protection;

/// <summary>The Data Protection column protector and the protected value (spec 0056): purposes, tampering, rotation.</summary>
public sealed class DataProtectionColumnProtectorTests : IDisposable {
    private const string Purpose = "gw.upstreams.secret/A";
    private const string Plaintext = "sk-live-123";

    private readonly ProtectionTestKeys _keys = new();

    public void Dispose() {
        _keys.Dispose();
    }

    [Fact]
    public void Protect_RoundTrips_AndTheStoredTextHoldsNoPlaintext() {
        using var provider = _keys.BuildProvider();
        var protector = provider.GetRequiredService<IColumnProtector>();

        var value = protector.Protect(Purpose, Plaintext);
        var result = protector.Unprotect(Purpose, value);

        result.Plaintext.Should().Be(Plaintext);
        result.RequiresReprotection.Should().BeFalse();
        value.Stored.Should().StartWith(DataProtectionColumnProtector.SchemeId + ":").And.NotContain(Plaintext);
        value.Scheme.Should().Be(DataProtectionColumnProtector.SchemeId);
    }

    [Fact]
    public void TwoProtectionsOfOnePlaintext_Differ() {
        var protector = ProtectionTestKeys.Ephemeral();

        protector.Protect(Purpose, Plaintext).Should().NotBe(protector.Protect(Purpose, Plaintext));
    }

    [Fact]
    public void Unprotect_ForAnotherPurpose_Throws_WithoutTheValue() {
        var protector = ProtectionTestKeys.Ephemeral();
        var value = protector.Protect(Purpose, Plaintext);

        var act = () => protector.Unprotect("gw.upstreams.secret/B", value);

        act.Should().Throw<ColumnProtectionException>()
            .Which.Message.Should().NotContain(Plaintext).And.NotContain(value.Stored);
    }

    [Fact]
    public void Unprotect_AnAlteredPayload_Throws() {
        var protector = ProtectionTestKeys.Ephemeral();
        var stored = protector.Protect(Purpose, Plaintext).Stored;
        var altered = ProtectedValue.FromStored(stored[..^2] + (stored[^2] == 'A' ? "BB" : "AA"));

        var act = () => protector.Unprotect(Purpose, altered);

        act.Should().Throw<ColumnProtectionException>().Which.Message.Should().NotContain(altered.Stored);
    }

    [Fact]
    public void Unprotect_ATextThatWasNeverProtected_Throws() {
        var protector = ProtectionTestKeys.Ephemeral();

        var ofOurScheme = () => protector.Unprotect(Purpose, ProtectedValue.FromStored("aspnet-dp.v1:c2stbGl2ZS0xMjM"));
        var ofAnotherScheme = () => protector.Unprotect(Purpose, ProtectedValue.FromStored("kms.v1:abc"));

        ofOurScheme.Should().Throw<ColumnProtectionException>();
        ofAnotherScheme.Should().Throw<ColumnProtectionException>().WithMessage("*scheme 'kms.v1'*");
    }

    [Theory]
    [InlineData("sk-live-123")]
    [InlineData("")]
    [InlineData("aspnet-dp.v1:")]
    [InlineData(":abc")]
    [InlineData("Scheme:payload")]
    [InlineData("aspnet-dp.v1:not base64!")]
    public void FromStored_RefusesATextThatIsNotAPayload_WithoutTheText(string text) {
        var act = () => ProtectedValue.FromStored(text);

        var thrown = act.Should().Throw<ArgumentException>().Which;
        if (text.Length > 0) thrown.Message.Should().NotContain(text);
        ProtectedValue.IsStoredForm(text).Should().BeFalse();
    }

    [Fact]
    public void AProtectedValue_ComparesByItsPayload_AndPrintsAPlaceholder() {
        var protector = ProtectionTestKeys.Ephemeral();
        var value = protector.Protect(Purpose, Plaintext);
        var same = ProtectedValue.FromStored(value.Stored);
        var result = protector.Unprotect(Purpose, value);

        same.Should().Be(value);
        (same == value).Should().BeTrue();
        same.GetHashCode().Should().Be(value.GetHashCode());
        value.ToString().Should().Be(ProtectedValue.Placeholder);
        result.ToString().Should().NotContain(Plaintext);
        System.Text.Json.JsonSerializer.Serialize(value, ProtectionTestJson.Default.ProtectedValue)
            .Should().Be("{}");
    }

    [Fact]
    public void ASecretSettingsPayload_DoesNotUnprotectAsAColumn_NorTheOtherWay() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().SetApplicationName("elarion-tests").PersistKeysToFileSystem(_keys.Directory);
        services.AddElarionSettingsDataProtection(o => o.ReprotectOnStartup = false);
        services.AddElarionColumnProtection();
        using var provider = services.BuildServiceProvider();
        var settings = provider.GetRequiredService<ISettingValueProtector>();
        var columns = provider.GetRequiredService<IColumnProtector>();

        var settingPayload = settings.Protect(Purpose, Plaintext);
        var asColumn = () => columns.Unprotect(Purpose, ProtectedValue.FromStored("aspnet-dp.v1:" + settingPayload));
        var column = columns.Protect(Purpose, Plaintext);
        var asSetting = () => settings.Unprotect(Purpose, column.Stored[(column.Scheme.Length + 1)..]);

        asColumn.Should().Throw<ColumnProtectionException>();
        asSetting.Should().Throw<SettingProtectionException>();
    }

    [Fact]
    public void APayloadUnderARetiredKey_Unprotects_AndAsksToBeProtectedAgain() {
        ProtectedValue value;
        using (var first = _keys.BuildProvider()) {
            value = first.GetRequiredService<IColumnProtector>().Protect(Purpose, Plaintext);
            var now = DateTimeOffset.UtcNow;
            first.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90));
        }

        using var second = _keys.BuildProvider();
        var protector = second.GetRequiredService<IColumnProtector>();
        var result = protector.Unprotect(Purpose, value);

        result.Plaintext.Should().Be(Plaintext);
        result.RequiresReprotection.Should().BeTrue();
        protector.Unprotect(Purpose, protector.Protect(Purpose, Plaintext)).RequiresReprotection.Should().BeFalse();
    }

    [Fact]
    public void APayloadUnderARevokedKey_Unprotects_AndAsksToBeProtectedAgain() {
        ProtectedValue value;
        using (var first = _keys.BuildProvider()) {
            value = first.GetRequiredService<IColumnProtector>().Protect(Purpose, Plaintext);
            first.GetRequiredService<IKeyManager>().RevokeAllKeys(DateTimeOffset.UtcNow, "test rotation");
        }

        using var second = _keys.BuildProvider();
        var result = second.GetRequiredService<IColumnProtector>().Unprotect(Purpose, value);

        result.Plaintext.Should().Be(Plaintext);
        result.RequiresReprotection.Should().BeTrue();
    }

    [Fact]
    public void APayload_DoesNotUnprotectUnderAnotherKeyRing() {
        ProtectedValue value;
        using (var first = _keys.BuildProvider())
            value = first.GetRequiredService<IColumnProtector>().Protect(Purpose, Plaintext);

        using var other = new ProtectionTestKeys();
        using var second = other.BuildProvider();
        var act = () => second.GetRequiredService<IColumnProtector>().Unprotect(Purpose, value);

        act.Should().Throw<ColumnProtectionException>();
    }

    [Fact]
    public void AnEarlierProtectorRegistration_Wins() {
        var services = new ServiceCollection();
        var custom = ProtectionTestKeys.Ephemeral();
        services.AddSingleton(custom);
        services.AddElarionColumnProtection();
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IColumnProtector>().Should().BeSameAs(custom);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(ProtectedValue))]
internal sealed partial class ProtectionTestJson : System.Text.Json.Serialization.JsonSerializerContext;
