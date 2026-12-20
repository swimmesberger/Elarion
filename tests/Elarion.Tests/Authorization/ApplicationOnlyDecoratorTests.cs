using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// An application-only handler (<c>[ApplicationOnly]</c>, a <c>[Job]</c>'s handler) runs only inside an application
/// call; a caller that reaches it by type from outside the application is refused, as a missing permission is.
/// </summary>
public sealed class ApplicationOnlyDecoratorTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OutsideAnApplicationCall_TheCallIsRefusedAsForbidden_AndTheHandlerDoesNotRun() {
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var logs = new CapturingLoggerFactory();

        var result = await Decorate(inner, logs: logs).HandleAsync(new GuardedCommand(1), Ct);

        result.IsSuccess.Should().BeFalse();
        result.Error.Kind.Should().Be(ErrorKind.Forbidden);
        result.Error.Message.Should().Be("Access denied.");
        inner.WasInvoked.Should().BeFalse();
        logs.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, string Message)>(entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(typeof(WritePageHandler).FullName!, StringComparison.Ordinal)
            && entry.Message.Contains("application-only", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InsideAnApplicationCall_TheHandlerRuns() {
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));

        Result<string> result;
        using (ApplicationCall.Begin())
            result = await Decorate(inner).HandleAsync(new GuardedCommand(1), Ct);

        result.Value.Should().Be("ok");
        inner.WasInvoked.Should().BeTrue();
    }

    [Fact]
    public async Task TheRefusal_UsesTheHostsForbiddenMessage_NamingTheRequirement() {
        var inner = new StubInnerHandler<GuardedCommand, Result<string>>(Result<string>.Success("ok"));
        var options = new AuthorizationOptions { ForbiddenMessageFormat = "Missing: {0}" };

        var result = await Decorate(inner, options).HandleAsync(new GuardedCommand(1), Ct);

        result.Error.Message.Should().Be("Missing: application-only");
    }

    private static ApplicationOnlyDecorator<GuardedCommand, Result<string>> Decorate(
        IHandler<GuardedCommand, Result<string>> inner, AuthorizationOptions? options = null,
        ILoggerFactory? logs = null) {
        return new ApplicationOnlyDecorator<GuardedCommand, Result<string>>(
            inner,
            new HandlerMetadata(typeof(WritePageHandler), typeof(GuardedCommand), typeof(Result<string>)),
            options,
            logs);
    }

    [ApplicationOnly]
    private sealed class WritePageHandler;

    private sealed class CapturingLoggerFactory : ILoggerFactory, ILogger {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) {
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
