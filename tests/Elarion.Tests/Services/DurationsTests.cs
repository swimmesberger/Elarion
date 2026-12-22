using AwesomeAssertions;
using Elarion.Scheduling;
using Xunit;

namespace Elarion.Tests.Services;

/// <summary>
/// The duration format of <c>[Schedule(Every = …)]</c> and <c>[NodeTimer]</c> as the host reads a configured value: invariant
/// time span text, or a number with ms, s, m, h or d.
/// </summary>
public sealed class DurationsTests {
    [Theory]
    [InlineData("50ms", 50)]
    [InlineData("250MS", 250)]
    [InlineData("1.5s", 1_500)]
    [InlineData("30s", 30_000)]
    [InlineData("15m", 900_000)]
    [InlineData("6h", 21_600_000)]
    [InlineData("1d", 86_400_000)]
    [InlineData("00:00:00.050", 50)]
    [InlineData("01:30:00", 5_400_000)]
    [InlineData("-5m", -300_000)]
    public void ATimeSpanOrANumberWithAUnit_IsRead(string text, double expectedMilliseconds) {
        Durations.Parse(text).TotalMilliseconds.Should().Be(expectedMilliseconds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ms")]
    [InlineData("50xs")]
    [InlineData("abc")]
    [InlineData("m5")]
    [InlineData("0 3 * * *")]
    public void AnythingElse_IsRefused_SayingWhatIsRead(string text) {
        var act = () => Durations.Parse(text);

        act.Should().Throw<FormatException>().WithMessage("*TimeSpan text or a number with the suffix ms, s, m, h, or d*");
    }
}
