using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Coordination;
using Elarion.Settings;
using Elarion.Tests.Coordination;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>Keeps the settings that were said to have changed, in order.</summary>
internal sealed class SettingsChangeLog : INodeHintListener {
    private readonly ConcurrentQueue<(SettingsScope Scope, string Key)> _changed = new();

    public IReadOnlyList<(SettingsScope Scope, string Key)> Changed => [.. _changed];

    public IReadOnlyList<string> Keys => [.. _changed.Select(static change => change.Key)];

    public void Clear() {
        _changed.Clear();
    }

    public void Received(string text) {
        SettingsChangeHint.TryRead(text, out var scope, out var key).Should().BeTrue();
        _changed.Enqueue((scope, key));
    }

    public void Listening() {
    }
}

/// <summary>Which watches a changed setting fires, on the only node of a host and on one of several (ADR-0300).</summary>
public sealed class SettingsChangeSourceTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (SettingsChangeSource Source, INodeHints Hints) OneNode(ILogger<SettingsChangeSource>? logger = null) {
        var hints = new InProcessNodeHints(NullLogger<InProcessNodeHints>.Instance);
        return (new SettingsChangeSource(hints, logger ?? NullLogger<SettingsChangeSource>.Instance), hints);
    }

    private static void Change(INodeHints hints, SettingsScope scope, string key) {
        hints.Send(SettingsChangeHint.Channel, SettingsChangeHint.Write(scope, key));
    }

    [Theory]
    [InlineData("app", "app:title", true)]
    [InlineData("app:smtp", "app:smtp:host", true)]
    [InlineData("app:title", "app:title", true)]
    [InlineData(null, "anything", true)]
    [InlineData("app", "other:title", false)]
    // Shares the leading text, and is not below it.
    [InlineData("app", "application:x", false)]
    public void AWatch_FiresForAKeyAtOrBelowItsPrefix(string? prefix, string changed, bool fires) {
        var (source, hints) = OneNode();
        var token = source.Watch(SettingsScope.Global, prefix);

        Change(hints, SettingsScope.Global, changed);

        token.HasChanged.Should().Be(fires);
    }

    [Fact]
    public void AWatch_DoesNotFire_ForAnotherScope() {
        var (source, hints) = OneNode();
        var global = source.Watch(SettingsScope.Global, "app");
        var alice = source.Watch(SettingsScope.User("alice"), "app");

        Change(hints, SettingsScope.User("bob"), "app:title");
        global.HasChanged.Should().BeFalse();
        alice.HasChanged.Should().BeFalse();

        Change(hints, SettingsScope.User("alice"), "app:title");
        global.HasChanged.Should().BeFalse();
        alice.HasChanged.Should().BeTrue();
    }

    [Fact]
    public void AfterItFired_TheNextWatchIsAFreshOne_InTheCallbackToo() {
        var (source, hints) = OneNode();
        var calls = 0;
        // Watches again from within each callback, as a configuration reload does.
        using var watching = ChangeToken.OnChange(() => source.Watch(SettingsScope.Global, "app"), () => calls++);

        Change(hints, SettingsScope.Global, "app:title");
        Change(hints, SettingsScope.Global, "app:title");

        calls.Should().Be(2);
        source.Watch(SettingsScope.Global, "app").HasChanged.Should().BeFalse();
    }

    // The mistake of a watcher is not that of the command that changed a setting, nor another watcher's.
    [Fact]
    public void AWatcherThatFails_KeepsNeitherTheWriterNorTheOthers() {
        var logs = new JobLogs();
        using var logging = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var (source, hints) = OneNode(logging.CreateLogger<SettingsChangeSource>());
        var others = 0;
        using var before = source.Watch(SettingsScope.Global, "app").RegisterChangeCallback(_ => others++, null);
        using var failing = source.Watch(SettingsScope.Global, "app")
            .RegisterChangeCallback(static _ => throw new InvalidOperationException("the watcher's"), null);
        using var after = source.Watch(SettingsScope.Global, "app").RegisterChangeCallback(_ => others++, null);
        using var elsewhere = source.Watch(SettingsScope.Global).RegisterChangeCallback(_ => others++, null);

        FluentActions.Invoking(() => Change(hints, SettingsScope.Global, "app:title")).Should().NotThrow();

        others.Should().Be(3);
        logs.Has(LogLevel.Error, "watcher").Should().BeTrue();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"Kind":"global","Owner":null}""")]
    public void Spec0150_FR030_AHintThatCannotBeRead_FiresEveryWatch(string text) {
        var (source, hints) = OneNode();
        var global = source.Watch(SettingsScope.Global, "app");
        var alice = source.Watch(SettingsScope.User("alice"));

        hints.Send(SettingsChangeHint.Channel, text);

        global.HasChanged.Should().BeTrue();
        alice.HasChanged.Should().BeTrue();
    }

    // A node of the build before reads and writes exactly this, on this channel.
    [Fact]
    public void Spec0150_FR028_TheChannelAndTheText_AreThoseOfTheBuildBefore() {
        SettingsChangeHint.Channel.Should().Be("elarion_settings_changed");
        SettingsChangeHint.Write(SettingsScope.User("u-1"), "app:theme").Should().Be("""{"Kind":"user","Owner":"u-1","Key":"app:theme"}""");
        SettingsChangeHint.Write(SettingsScope.Global, "app:theme").Should().Be("""{"Kind":"global","Owner":null,"Key":"app:theme"}""");
    }

    [Fact]
    public async Task ANodeThatWatchesNothing_DoesNotListen() {
        await using var node = new OutsideChannel().AddNode();
        await using var source = new SettingsChangeSource(node, NullLogger<SettingsChangeSource>.Instance);
        node.IsListening.Should().BeFalse();

        source.Watch(SettingsScope.Global);
        node.IsListening.Should().BeTrue();

        await source.DisposeAsync();
        node.IsListening.Should().BeFalse();
    }

    // What tells a node the hints does so for all of its listeners, the cache among them.
    [Fact]
    public async Task AWatcherThatTakesItsTime_HoldsNoOtherHintBack() {
        var channel = new OutsideChannel();
        await using var here = channel.AddNode();
        await using var there = channel.AddNode();
        await using var source = new SettingsChangeSource(there, NullLogger<SettingsChangeSource>.Instance);
        source.Watch(SettingsScope.Global);
        using var release = new ManualResetEventSlim();
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var slow = source.Watch(SettingsScope.Global, "app").RegisterChangeCallback(_ => {
            called.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30));
        }, null);
        try {
            Change(here, SettingsScope.Global, "app:title");
            await called.Task.WaitAsync(Wait.Default, Ct);

            (await there.CatchUpAsync(Ct)).Should().BeTrue();
        }
        finally {
            release.Set();
        }
    }
}
