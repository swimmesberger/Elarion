using System.Text;
using AwesomeAssertions;
using Elarion.DataProtection.PostgreSql;
using Xunit;

namespace Elarion.Tests.KeyRing;

/// <summary>
/// The master key and version 1 of the encrypted form (spec 0100, FR-009 to FR-013). Both are stored data: the vectors were
/// computed outside .NET, and a change that breaks one makes every key ring unreadable.
/// </summary>
public sealed class MasterKeyTests {
    private const string Setting = "Elarion:KeyRing:MasterKey";

    // The bytes 0 to 31.
    private const string Text = "elmk1_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh9jDc0p";
    private const string Id = "d88a7c3edae1deec";
    private const string Name = "key-0193f3a0-0000-7000-8000-000000000001";
    private const string Application = "Shop";

    private const string Plaintext =
        """<key id="0193f3a0-0000-7000-8000-000000000001" version="1"><creationDate>2026-12-27T00:00:00Z</creationDate></key>""";

    private const string Payload =
        "AaChoqOkpaanqKmqqyNXYydcvDX5OW2BueXEttb6YCMFmxAUYYa/diy+En+XIn8Y5hw41oTfhlBcxu1OanvvH0wOJp7LmKBDLeelNm39KiHOStc7mr6A"
        + "aYOC0CP3NPVoGJ19XkWNPVG/Rnx7o5wB8yOfr/7tiryEwqeJK/m+ey1urT2/mZuocD4oNv/8YA4=";

    [Fact]
    public void Spec0100_FR010_TheIdOfAMasterKey_IsTheKnownOne() {
        MasterKey.Parse(Text, Setting).Id.Should().Be(Id);
    }

    [Fact]
    public void Spec0100_FR011_AStoredPayload_Opens_AndIsWrittenTheSameWay() {
        var key = MasterKey.Parse(Text, Setting);
        byte[] nonce = [.. Enumerable.Range(0xa0, 12).Select(static b => (byte)b)];

        Encoding.UTF8.GetString(KeyRingCipher.Decrypt(key, Name, Application, Convert.FromBase64String(Payload))!)
            .Should().Be(Plaintext);
        Convert.ToBase64String(KeyRingCipher.Encrypt(key, Name, Application, Encoding.UTF8.GetBytes(Plaintext), nonce))
            .Should().Be(Payload);
    }

    [Fact]
    public void Spec0100_FR009_APayload_OpensOnlyWithItsKeyItsNameAndItsApplication_AndUnchanged() {
        var key = MasterKey.Parse(Text, Setting);
        var payload = Convert.FromBase64String(Payload);

        KeyRingCipher.Decrypt(key, "key-other", Application, payload).Should().BeNull();
        KeyRingCipher.Decrypt(key, Name, "Other", payload).Should().BeNull();
        KeyRingCipher.Decrypt(MasterKey.Parse(MasterKey.Generate(), Setting), Name, Application, payload).Should().BeNull();
        KeyRingCipher.Decrypt(key, Name, Application, []).Should().BeNull();
        KeyRingCipher.Decrypt(key, Name, Application, payload.AsSpan(..20)).Should().BeNull();
        for (var i = 0; i < payload.Length; i++) {
            var changed = payload.ToArray();
            changed[i] ^= 1;
            KeyRingCipher.Decrypt(key, Name, Application, changed).Should().BeNull($"byte {i} was changed");
        }
    }

    [Fact]
    public void TheSameEntry_IsEncryptedDifferentlyEachTime() {
        var key = MasterKey.Parse(Text, Setting);

        KeyRingCipher.Encrypt(key, Name, Application, "a"u8).Should().NotEqual(KeyRingCipher.Encrypt(key, Name, Application, "a"u8));
    }

    [Fact]
    public void Spec0100_FR013_AGeneratedMasterKey_IsAccepted_ShortAndDifferentEachTime() {
        var first = MasterKey.Generate();
        var second = MasterKey.Generate();

        first.Should().HaveLength(54).And.StartWith("elmk1_").And.NotBe(second);
        MasterKey.Parse(first, Setting).Id.Should().MatchRegex("^[0-9a-f]{16}$").And.NotBe(MasterKey.Parse(second, Setting).Id);
        MasterKey.Parse(first + "\n", Setting).Id.Should().Be(MasterKey.Parse(first, Setting).Id, "a file ends with a line break");
    }

    public static TheoryData<string> NeverMasterKeys => ["correct horse battery staple", Convert.ToBase64String(new byte[32]), "elmk"];

    [Theory]
    [MemberData(nameof(NeverMasterKeys))]
    public void Spec0100_FR013_AnotherText_IsRefused_NamingTheCommand(string text) {
        var act = () => MasterKey.Parse(text, Setting);

        act.Should().Throw<KeyRingException>().Which.Message.Should().StartWith($"{Setting} is not a master key")
            .And.Contain("key-ring new-master-key").And.NotContain($"{text} ");
    }

    public static TheoryData<string> DamagedMasterKeys => [
        Text[..^1], Text[..10], "elmk1_", Text + "A", Text.Replace("AAEC", "AAED"), Text.Replace("AAEC", "AA C"), Text.Replace("AAEC", "AA+C")
    ];

    [Theory]
    [MemberData(nameof(DamagedMasterKeys))]
    public void Spec0100_FR013_AMasterKeyThatLostOrChangedACharacter_IsCalledDamaged(string text) {
        var act = () => MasterKey.Parse(text, Setting);

        act.Should().Throw<KeyRingException>().Which.Message.Should().StartWith($"{Setting} is a damaged master key")
            .And.NotContain(Text[6..20]);
    }

    [Fact]
    public void Spec0100_FR018_AMasterKey_PrintsAsItsId() {
        MasterKey.Parse(Text, Setting).ToString().Should().Be(Id);
    }
}
