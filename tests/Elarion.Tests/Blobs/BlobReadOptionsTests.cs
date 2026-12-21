using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Blobs;
using Xunit;

namespace Elarion.Tests.Blobs;

/// <summary>How every store settles the part it is asked for against the size of the blob (spec 0096, FR-003, FR-004).</summary>
public sealed class BlobReadOptionsTests {
    [Theory]
    [InlineData(10, 0, null, 0, 10)]
    [InlineData(10, 3, null, 3, 7)]
    [InlineData(10, 3, 4L, 3, 4)]
    [InlineData(10, 3, 7L, 3, 7)]
    [InlineData(10, 3, 8L, 3, 7)]
    [InlineData(10, 3, long.MaxValue, 3, 7)]
    [InlineData(10, 3, 0L, 3, 0)]
    [InlineData(10, 9, 1L, 9, 1)]
    [InlineData(10, 10, null, 10, 0)]
    [InlineData(10, 11, 5L, 10, 0)]
    [InlineData(10, long.MaxValue, long.MaxValue, 10, 0)]
    [InlineData(0, 0, null, 0, 0)]
    [InlineData(0, 5, 5L, 0, 0)]
    [InlineData(long.MaxValue, 1, null, 1, long.MaxValue - 1)]
    public void Within_CutsThePartAtTheEndOfTheBlob(long size, long offset, long? length, long from, long count) {
        var options = new BlobReadOptions { Offset = offset, Length = length };

        options.Within(size).Should().Be(new ByteRange { Offset = from, Length = count });
    }

    [Fact]
    public void ANegativeOffsetOrLength_IsRefused() {
        var offset = () => new BlobReadOptions { Offset = -1 };
        var length = () => new BlobReadOptions { Length = -1 };
        var rangeOffset = () => new ByteRange { Offset = -1, Length = 0 };
        var rangeLength = () => new ByteRange { Offset = 0, Length = -1 };

        offset.Should().Throw<ArgumentOutOfRangeException>();
        length.Should().Throw<ArgumentOutOfRangeException>();
        rangeOffset.Should().Throw<ArgumentOutOfRangeException>();
        rangeLength.Should().Throw<ArgumentOutOfRangeException>();
    }
}
