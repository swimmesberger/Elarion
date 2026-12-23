using AwesomeAssertions;
using Elarion.Blobs;
using Xunit;

namespace Elarion.Tests.Blobs;

/// <summary>An expected digest is checked when it is set, before a store is asked (spec 0097, FR-004).</summary>
public sealed class ExpectedContentSha256Tests {
    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("gaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void AValueThatIsNo64HexCharacters_IsRefused(string value) {
        var save = () => new BlobUploadRequest {
            Container = "c", Name = "n", ContentType = "t", ExpectedContentSha256 = value
        };
        var completion = () => new StagedUploadCompletion {
            SessionExpiresAt = default, ExpectedContentSha256 = value
        };

        save.Should().Throw<ArgumentException>().WithParameterName("ExpectedContentSha256");
        completion.Should().Throw<ArgumentException>().WithParameterName("ExpectedContentSha256");
    }

    [Fact]
    public void UpperAndLowerCase_AreTheSameDigest() {
        var request = new BlobUploadRequest {
            Container = "c", Name = "n", ContentType = "t", ExpectedContentSha256 = new string('A', 64)
        };

        request.ExpectedContentSha256.Should().Be(new string('a', 64));
        (request with { ExpectedContentSha256 = null }).ExpectedContentSha256.Should().BeNull();
    }
}
