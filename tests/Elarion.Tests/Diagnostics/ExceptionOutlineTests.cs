using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Elarion.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Diagnostics;

// ADR-0133: an outline names what failed and never what it failed on.
public sealed class ExceptionOutlineTests {
    private const string Secret = "jane.doe@example.org";

    [Fact]
    public void Outline_NamesTheTypesOutermostFirst_WithoutAnyMessage() {
        var exception = new InvalidOperationException($"saving {Secret} failed",
            new FormatException($"'{Secret}' is not a date"));

        var text = exception.Outline().ToString();

        text.Should().Be("System.InvalidOperationException <- System.FormatException");
    }

    [Fact]
    public void Outline_AddsTheCodeAProviderAttaches() {
        var database = new InvalidOperationException(Secret, new TestDbException($"Key (email)=({Secret}) exists", "23505"));
        var socket = new IOException(Secret, new SocketException((int)SocketError.ConnectionRefused));
        var http = new HttpRequestException(Secret, null, HttpStatusCode.BadGateway);

        database.Outline().ToString().Should().Be(
            $"System.InvalidOperationException <- {typeof(TestDbException).FullName} [SqlState 23505]");
        socket.Outline().ToString().Should().Be(
            "System.IO.IOException <- System.Net.Sockets.SocketException [ConnectionRefused]");
        http.Outline().ToString().Should().Be("System.Net.Http.HttpRequestException [502]");
    }

    [Fact]
    public void Outline_OfAnAggregate_FollowsTheFirstInner_AndSaysHowManyThereAre() {
        var exception = new AggregateException(Secret, new TimeoutException(Secret), new FormatException(Secret));

        exception.Outline().ToString().Should().Be(
            "System.AggregateException (first of 2) <- System.TimeoutException");
    }

    [Fact]
    public void Outline_CutsAChainThatIsTooDeep() {
        Exception exception = new FormatException(Secret);
        for (var i = 0; i < 20; i++) exception = new InvalidOperationException(Secret, exception);

        var text = exception.Outline().ToString();

        text.Split(" <- ").Should().HaveCount(9).And.EndWith("…");
    }

    [Fact]
    public void Outline_WithStackTrace_AddsTheFramesOfEveryThrownException_AndStillNoMessage() {
        Exception caught;
        try {
            try {
                throw new FormatException($"'{Secret}' is not a date");
            }
            catch (Exception inner) {
                throw new InvalidOperationException($"saving {Secret} failed", inner);
            }
        }
        catch (Exception outer) {
            caught = outer;
        }

        var text = caught.Outline(stackTrace: true).ToString();

        text.Should().StartWith("System.InvalidOperationException <- System.FormatException");
        text.Should().Contain("--- System.InvalidOperationException ---")
            .And.Contain("--- System.FormatException ---")
            .And.Contain(nameof(Outline_WithStackTrace_AddsTheFramesOfEveryThrownException_AndStillNoMessage))
            .And.NotContain(Secret);
    }

    [Fact]
    public void Outline_InALogLine_WritesNoMessage() {
        var logger = new RecordingLogger();
        var exception = new InvalidOperationException(Secret, new TestDbException(Secret, "23503"));

        logger.LogWarning("Mailbox {MailboxId}: the read state was not recorded: {Failure}", 7, exception.Outline());

        logger.Lines.Should().ContainSingle().Which.Should().Be(
            "Mailbox 7: the read state was not recorded: System.InvalidOperationException <- "
            + $"{typeof(TestDbException).FullName} [SqlState 23503]");
    }

    [Fact]
    public void DefaultOutline_IsEmpty() {
        default(ExceptionOutline).ToString().Should().BeEmpty();
    }

    private sealed class TestDbException(string message, string sqlState) : DbException(message) {
        public override string SqlState => sqlState;
    }

    private sealed class RecordingLogger : ILogger {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) {
            Lines.Add(formatter(state, exception));
        }
    }
}
