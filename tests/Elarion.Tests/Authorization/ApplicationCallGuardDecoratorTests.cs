using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Pipeline;
using Elarion.Diagnostics;
using Elarion.Pipeline;
using Elarion.Tests.Services;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Spec 0086, FR-014 to FR-017: a handler that is no operation runs only inside an application call. A caller that
/// reaches it by its type from outside one is refused as a missing permission is, with a warning that names the handler
/// and both ways out, the denied outcome on the activity and the denial counter; a handler that cannot carry the refusal
/// throws, and a stream handler is refused before its stream starts.
/// </summary>
public sealed class ApplicationCallGuardDecoratorTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0086_FR014_FR015_OutsideAnApplicationCall_TheCallIsRefusedAsForbidden_WithWarningActivityAndCounter() {
        using var meters = new MeterCollector(HandlerTelemetry.MeterName);
        using var activity = new Activity("handle").Start();
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var logs = new CapturingLoggerFactory();

        var result = await Decorate(inner, logs: logs).HandleAsync(new GuardedCommand(1), Ct);

        result.IsSuccess.Should().BeFalse();
        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
        result.Error.Message.Should().Be("Access denied.");
        inner.WasInvoked.Should().BeFalse();
        logs.Categories.Should().ContainSingle().Which.Should().Be("Elarion.Authorization");
        logs.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, string Message)>(entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(typeof(WritePageHandler).FullName!, StringComparison.Ordinal)
            && entry.Message.Contains("Add [Operation]", StringComparison.Ordinal)
            && entry.Message.Contains("inside an application call", StringComparison.Ordinal));
        activity.GetTagItem("elarion.authorization.outcome").Should().Be("forbidden");
        meters.Measurements.Should().Contain(m =>
            m.InstrumentName == "handler.authorization.denied.count" &&
            m.HasTag("elarion.handler", nameof(WritePageHandler)) &&
            m.HasTag("elarion.authorization.outcome", "forbidden"));
    }

    [Fact]
    public async Task Spec0086_FR017_InsideAnApplicationCall_TheHandlerRuns() {
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));

        Result<string> result;
        using (ApplicationCall.Begin())
            result = await Decorate(inner).HandleAsync(new GuardedCommand(1), Ct);

        result.Value.Should().Be("ok");
        inner.WasInvoked.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0086_FR014_TheRefusal_UsesTheHostsForbiddenMessage_NamingTheRequirement() {
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var options = new AuthorizationOptions { ForbiddenMessageFormat = "Missing: {0}" };

        var result = await Decorate(inner, options).HandleAsync(new GuardedCommand(1), Ct);

        result.Error.Message.Should().Be("Missing: an operation");
    }

    [Fact]
    public async Task Spec0086_FR016_AHandlerThatCannotRefuse_Throws_NamingTheHandlerAndBothWaysOut() {
        using var meters = new MeterCollector(HandlerTelemetry.MeterName);
        var inner = new StubInnerHandler<GuardedCommand, string>("ok");
        var logs = new CapturingLoggerFactory();
        var guard = new ApplicationCallThrowingGuardDecorator<GuardedCommand, string>(
            inner, new HandlerMetadata(typeof(CountPagesHandler), typeof(GuardedCommand), typeof(string)), logs);

        var call = async () => await guard.HandleAsync(new GuardedCommand(1), Ct);

        (await call.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(typeof(CountPagesHandler).FullName!).And.Contain("Add [Operation]")
            .And.Contain("inside an application call");
        inner.WasInvoked.Should().BeFalse();
        logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning);
        meters.Measurements.Should().Contain(m =>
            m.InstrumentName == "handler.authorization.denied.count" &&
            m.HasTag("elarion.handler", nameof(CountPagesHandler)));

        string answer;
        using (ApplicationCall.Begin())
            answer = await guard.HandleAsync(new GuardedCommand(1), Ct);
        answer.Should().Be("ok");
    }

    [Fact]
    public async Task Spec0086_FR014_AStreamHandlerThatIsNoOperation_IsRefusedBeforeItsStreamStarts() {
        using var meters = new MeterCollector(HandlerTelemetry.MeterName);
        var inner = new CountingStream();
        var logs = new CapturingLoggerFactory();
        var guard = new StreamApplicationCallGuardDecorator<GuardedCommand, int>(
            inner, new StreamHandlerMetadata(typeof(TailPagesHandler), typeof(GuardedCommand), typeof(int)), null, logs);

        var refused = await guard.HandleAsync(new GuardedCommand(3), Ct);

        refused.IsSuccess.Should().BeFalse();
        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        inner.Started.Should().BeFalse();
        logs.Entries.Should().ContainSingle().Which.Message.Should().Contain(typeof(TailPagesHandler).FullName!);
        meters.Measurements.Should().Contain(m =>
            m.InstrumentName == "handler.authorization.denied.count" &&
            m.HasTag("elarion.handler", nameof(TailPagesHandler)));

        Result<IAsyncEnumerable<int>> started;
        using (ApplicationCall.Begin())
            started = await guard.HandleAsync(new GuardedCommand(3), Ct);
        started.IsSuccess.Should().BeTrue();
        inner.Started.Should().BeTrue();
    }

    private static ApplicationCallGuardDecorator<GuardedCommand, Result<string>> Decorate(
        IHandler<GuardedCommand, Result<string>> inner, AuthorizationOptions? options = null,
        ILoggerFactory? logs = null) {
        return new ApplicationCallGuardDecorator<GuardedCommand, Result<string>>(
            inner,
            new HandlerMetadata(typeof(WritePageHandler), typeof(GuardedCommand), typeof(Result<string>)),
            options,
            logs);
    }

    private sealed class WritePageHandler;

    private sealed class CountPagesHandler;

    private sealed class TailPagesHandler;

    private sealed class CountingStream : IStreamHandler<GuardedCommand, int> {
        public bool Started { get; private set; }

        public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(GuardedCommand request, CancellationToken ct) {
            Started = true;
            return ValueTask.FromResult(Result<IAsyncEnumerable<int>>.Success(Items(request.Id)));
        }

        private static async IAsyncEnumerable<int> Items(int count) {
            for (var i = 0; i < count; i++) {
                await Task.Yield();
                yield return i;
            }
        }
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory, ILogger {
        public List<string> Categories { get; } = [];

        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) {
            Categories.Add(categoryName);
            return this;
        }

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
