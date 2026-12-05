using AwesomeAssertions;
using Elarion.EntityFrameworkCore.Design;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore.Design;

/// <summary>
/// How many Designer files stay whole: the project's setting, never fewer than two. And whether the newest
/// takes its model from the snapshot: only when the project says so.
/// </summary>
public sealed class MigrationDesignerSettingsTests {
    [Theory]
    [InlineData(null, 2)]
    [InlineData("", 2)]
    [InlineData("not a number", 2)]
    [InlineData("0", 2)]
    [InlineData("1", 2)]
    [InlineData("-3", 2)]
    [InlineData("2", 2)]
    [InlineData("10", 10)]
    public void FromMetadata_KeepsAtLeastTwoDesignerFilesWhole(string? metadata, int whole) {
        MigrationDesignerSettings.FromMetadata(metadata).Whole.Should().Be(whole);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("false", false)]
    [InlineData("yes", false)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    public void FromMetadata_TakesTheNewestDesignerFromTheSnapshotOnlyWhenAskedTo(string? metadata, bool expected) {
        MigrationDesignerSettings.FromMetadata(null, metadata).NewestFromSnapshot.Should().Be(expected);
    }

    [Fact]
    public void Read_FallsBackToTheMinimumWhenNoAssemblyCarriesTheSetting() {
        MigrationDesignerSettings.Read().Should().Be(new MigrationDesignerSettings(MigrationDesignerSettings.MinimumWhole));
    }
}
