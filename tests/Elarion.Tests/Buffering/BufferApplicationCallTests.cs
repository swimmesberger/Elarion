using System.Threading.Channels;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Buffering;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Buffering;

/// <summary>
/// Spec 0086, FR-042: a buffer's flush, a conflater's publish and a staged batch's write are the application's own code,
/// which the framework runs by itself, for every producer's items. They run inside an application call whoever created
/// the buffer or added to it: a buffer created at start-up, outside any call, and one created inside an operation give
/// the delegate the same standing, and the producer's own mark is left as it was.
/// </summary>
public sealed class BufferApplicationCallTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0086_FR042_AWriteBehindFlush_RunsAsTheApplication_OnTheBatchSize(bool createdInsideACall) {
        var seen = Channel.CreateUnbounded<bool>();
        await using var buffer = Create(createdInsideACall, () => new WriteBehindBuffer<int>(
            async (_, _) => await seen.Writer.WriteAsync(ApplicationCall.IsActive, Ct),
            new WriteBehindBufferOptions { MaxItems = 2, FlushInterval = Timeout.InfiniteTimeSpan }));

        buffer.Add(1);
        buffer.Add(2);

        (await seen.Reader.ReadAsync(Ct)).Should().BeTrue();
        ApplicationCall.IsActive.Should().BeFalse("the producer's mark is its own");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0086_FR042_AWriteBehindFlush_RunsAsTheApplication_OnItsTimer(bool createdInsideACall) {
        var seen = Channel.CreateUnbounded<bool>();
        await using var buffer = Create(createdInsideACall, () => new WriteBehindBuffer<int>(
            async (_, _) => await seen.Writer.WriteAsync(ApplicationCall.IsActive, Ct),
            new WriteBehindBufferOptions { MaxItems = 100, FlushInterval = TimeSpan.FromMilliseconds(10) }));

        buffer.Add(1);

        (await seen.Reader.ReadAsync(Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task Spec0086_FR042_AnExplicitFlush_RunsAsTheApplication_AndLeavesTheCallerAsItWas() {
        bool? seen = null;
        await using var buffer = new WriteBehindBuffer<int>((_, _) => {
            seen = ApplicationCall.IsActive;
            return ValueTask.CompletedTask;
        }, new WriteBehindBufferOptions { MaxItems = 100, FlushInterval = Timeout.InfiniteTimeSpan });

        buffer.Add(1);
        await buffer.FlushAsync(Ct);

        seen.Should().BeTrue();
        ApplicationCall.IsActive.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0086_FR042_AConflatedPublish_RunsAsTheApplication_AtOnceAndOnTheTrailingEdge(
        bool createdInsideACall) {
        var time = new FakeTimeProvider();
        var seen = Channel.CreateUnbounded<(int Value, bool AsApplication)>();
        await using var conflater = Create(createdInsideACall, () => new KeyedConflater<string, int>(
            async (_, value, _) => await seen.Writer.WriteAsync((value, ApplicationCall.IsActive), Ct),
            new KeyedConflaterOptions { MinInterval = TimeSpan.FromSeconds(1), TimeProvider = time }));

        conflater.Post("a", 1);
        (await seen.Reader.ReadAsync(Ct)).Should().Be((1, true));
        conflater.Post("a", 2);
        time.Advance(TimeSpan.FromSeconds(1));

        (await seen.Reader.ReadAsync(Ct)).Should().Be((2, true));
        ApplicationCall.IsActive.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0086_FR042_AStagedBatchWrite_RunsAsTheApplication(bool createdInsideACall) {
        var seen = Channel.CreateUnbounded<bool>();
        await using var flusher = Create(createdInsideACall, () => new StagedBatchFlusher<object>(
            async (_, _) => await seen.Writer.WriteAsync(ApplicationCall.IsActive, Ct)));

        flusher.TrySubmit(new object()).Should().BeTrue();

        (await seen.Reader.ReadAsync(Ct)).Should().BeTrue();
        ApplicationCall.IsActive.Should().BeFalse();
    }

    private static T Create<T>(bool insideACall, Func<T> create) {
        if (!insideACall) return create();

        using var call = ApplicationCall.Begin();
        return create();
    }
}
