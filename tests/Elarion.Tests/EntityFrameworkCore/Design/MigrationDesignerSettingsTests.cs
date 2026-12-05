using AwesomeAssertions;
using Elarion.EntityFrameworkCore.Design;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore.Design;

/// <summary>
/// Whether the newest Designer file takes its model from the snapshot: yes, unless the project says no. And how
/// many stay whole when it does not: the project's setting, never fewer than two.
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
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("true", true)]
    [InlineData("anything", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData(" false ", false)]
    public void FromMetadata_TakesTheNewestDesignerFromTheSnapshotUnlessToldNotTo(string? metadata, bool expected) {
        MigrationDesignerSettings.FromMetadata(null, metadata).NewestFromSnapshot.Should().Be(expected);
    }

    [Fact]
    public void Read_FallsBackToTheMinimumWhenNoAssemblyCarriesTheSetting() {
        MigrationDesignerSettings.Read().Should().Be(new MigrationDesignerSettings(MigrationDesignerSettings.MinimumWhole));
    }
}
