using AwesomeAssertions;
using Elarion.EntityFrameworkCore.Design;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore.Design;

/// <summary>
/// How many Designer files stay whole: the project's setting, never fewer than two.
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

    [Fact]
    public void Read_FallsBackToTheMinimumWhenNoAssemblyCarriesTheSetting() {
        MigrationDesignerSettings.Read().Whole.Should().Be(MigrationDesignerSettings.MinimumWhole);
    }
}
