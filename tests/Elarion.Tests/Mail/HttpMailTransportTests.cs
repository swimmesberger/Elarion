using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Elarion.Abstractions.Mail;
using Elarion.Mail;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Mail;

/// <summary>
/// The HTTP client as the package registers it, against a socket: what the application learns when a connection fails, and what it sends
/// (spec 0158, FR-011, FR-018, FR-020).
/// </summary>
public sealed class HttpMailTransportTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly MailToSend Mail = new() {
        Id = Guid.Parse("0198c0de-0000-7000-8000-000000000001"), To = "ada@example.com", From = "billing@acme.example", Subject = "Invoice", Text = "Dear Ada",
        ExpiresAt = new DateTimeOffset(2026, 3, 8, 8, 0, 0, TimeSpan.Zero)
    };

    [Fact]
    public async Task FR020_WithoutAConnection_TheServiceWasNotReached() {
        using var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        Assert.Equal(MailSendOutcome.NotReached, (await SendAsync(new Uri($"http://127.0.0.1:{port}"))).Outcome);
        Assert.Equal(MailSendOutcome.NotReached, (await SendAsync(new Uri("http://no-such-host.invalid"))).Outcome);
    }

    [Fact]
    public async Task FR020_AConnectionThatEndsBeforeTheAnswer_LeavesTheMailInDoubt() {
        await using var server = new CannedServer(null);
        var result = await SendAsync(server.Address);
        Assert.Equal(MailSendOutcome.NoAnswer, result.Outcome);
        Assert.Contains("\"to\":\"ada@example.com\"", server.Request);
    }

    [Theory]
    [InlineData("200 OK", """{"id":"4ef9"}""", MailSendOutcome.Taken)]
    [InlineData("200 OK", "<html>Sign in to the hotel's network</html>", MailSendOutcome.NoAnswer)]
    [InlineData("204 No Content", "", MailSendOutcome.NoAnswer)]
    [InlineData("302 Found", "", MailSendOutcome.NoAnswer)]
    [InlineData("400 Bad Request", """{"name":"validation_error","message":"no"}""", MailSendOutcome.Refused)]
    [InlineData("400 Bad Request", """{"title":"Bad Request","status":400}""", MailSendOutcome.NoAnswer)]
    [InlineData("401 Unauthorized", """{"name":"restricted_api_key"}""", MailSendOutcome.AccountRefused)]
    [InlineData("401 Unauthorized", "", MailSendOutcome.AccountRefused)]
    [InlineData("403 Forbidden", """{"name":"invalid_from_address"}""", MailSendOutcome.Forbidden)]
    [InlineData("404 Not Found", """{"name":"not_found"}""", MailSendOutcome.NoAnswer)]
    [InlineData("408 Request Timeout", "", MailSendOutcome.NoAnswer)]
    [InlineData("409 Conflict", """{"name":"invalid_idempotent_request"}""", MailSendOutcome.KeyReused)]
    [InlineData("409 Conflict", """{"code":"invalid_idempotent_request"}""", MailSendOutcome.KeyReused)]
    [InlineData("409 Conflict", """{"name":"concurrent_idempotent_requests"}""", MailSendOutcome.Busy)]
    [InlineData("421 Misdirected Request", """{"name":"x"}""", MailSendOutcome.NoAnswer)]
    [InlineData("422 Unprocessable Content", """{"name":"invalid_attachment"}""", MailSendOutcome.Refused)]
    [InlineData("425 Too Early", """{"name":"x"}""", MailSendOutcome.NoAnswer)]
    [InlineData("429 Too Many Requests", """{"name":"daily_quota_exceeded"}""", MailSendOutcome.Limited)]
    [InlineData("500 Internal Server Error", """{"name":"internal_server_error"}""", MailSendOutcome.NoAnswer)]
    [InlineData("503 Service Unavailable", "", MailSendOutcome.NoAnswer)]
    public async Task FR015_ToFR019_WhatEachAnswerMeans(string status, string body, object expected) {
        await using var server = new CannedServer($"HTTP/1.1 {status}\r\nLocation: http://127.0.0.1:1/\r\nContent-Type: application/json\r\n"
                                                  + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
        Assert.Equal((MailSendOutcome)expected, (await SendAsync(server.Address)).Outcome);
    }

    [Fact]
    public async Task FR011_FR027_TheRequest_HasTheIdAsItsKey_AndNothingOfTheApplicationsTrace() {
        await using var server = new CannedServer("HTTP/1.1 200 OK\r\nContent-Length: 11\r\nConnection: close\r\n\r\n{\"id\":\"4e\"}");
        using var source = new ActivitySource("Elarion.Tests.Mail");
        using var listener = new ActivityListener {
            ShouldListenTo = static s => s.Name == "Elarion.Tests.Mail", Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        using (var activity = source.StartActivity("request")) {
            Assert.NotNull(activity);
            var result = await SendAsync(new Uri(server.Address, "/mail/"));
            Assert.Equal(("4e", MailState.Accepted), (result.Receipt!.ServiceMailId, result.Receipt.State));
        }

        Assert.StartsWith("POST /mail/emails HTTP/1.1", server.Request);
        Assert.Contains("Idempotency-Key: 0198c0de-0000-7000-8000-000000000001", server.Request);
        Assert.Contains("Authorization: Bearer test_key", server.Request);
        Assert.Contains("Content-Type: application/json\r\n", server.Request);
        Assert.DoesNotContain("traceparent", server.Request, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FR016_ALimit_CarriesTheTimeOfTheService() {
        await using var server = new CannedServer("HTTP/1.1 429 Too Many Requests\r\nRetry-After: 17\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        Assert.Equal(TimeSpan.FromSeconds(17), (await SendAsync(server.Address)).RetryAfter);
    }

    [Theory]
    [InlineData("queued", MailState.Accepted, false)]
    [InlineData("scheduled", MailState.Accepted, false)]
    [InlineData("sent", MailState.Sent, false)]
    [InlineData("delivery_delayed", MailState.Sent, false)]
    [InlineData("delivered", MailState.Delivered, true)]
    [InlineData("complained", MailState.Delivered, true)]
    [InlineData("bounced", MailState.Bounced, true)]
    [InlineData("suppressed", MailState.Failed, true)]
    [InlineData("a_word_of_tomorrow", null, false)]
    public async Task FR033_TheReceiptsOfResend(string word, MailState? state, bool isFinal) {
        var body = $$"""{"object":"email","id":"4ef9","last_event":"{{word}}","subject":"Invoice"}""";
        await using var server = new CannedServer($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
        var receipt = await WithTransportAsync(server.Address, static (transport, account) => transport.GetReceiptAsync(account, "4ef9", Ct));
        Assert.StartsWith("GET /emails/4ef9 HTTP/1.1", server.Request);
        Assert.Equal((state, isFinal, word == "complained"), (receipt.Receipt!.State, receipt.Receipt.IsFinal, receipt.Receipt.Complained));
    }

    private static ValueTask<MailSendResult> SendAsync(Uri address) {
        return WithTransportAsync(address, static (transport, account) => transport.SendAsync(account, Mail, Ct));
    }

    private static async ValueTask<T> WithTransportAsync<T>(Uri address, Func<IMailTransport, MailAccount, ValueTask<T>> call) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionMail();
        await using var provider = services.BuildServiceProvider();
        var account = new MailAccount { Service = MailService.Resend, Name = "acme", ApiKey = "test_key", Address = address, From = "billing@acme.example" };
        return await call(provider.GetRequiredService<MailTransports>().For(account, provider), account);
    }

    /// <summary>Reads one request and answers one text, or closes the connection.</summary>
    private sealed class CannedServer : IAsyncDisposable {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _serving;

        public CannedServer(string? answer) {
            _listener.Start();
            Address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
            _serving = ServeAsync(answer);
        }

        public Uri Address { get; }

        public string Request { get; private set; } = "";

        private async Task ServeAsync(string? answer) {
            using var client = await _listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buffer = new byte[16 * 1024];
            var text = new StringBuilder();
            do text.Append(Encoding.UTF8.GetString(buffer, 0, await stream.ReadAsync(buffer)));
            while (!IsWhole(text.ToString()));
            Request = text.ToString();
            if (answer is null) return;
            await stream.WriteAsync(Encoding.UTF8.GetBytes(answer));
        }

        private static bool IsWhole(string request) {
            var end = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            return end >= 0 && (request.StartsWith("GET", StringComparison.Ordinal) || request.EndsWith('}'));
        }

        public async ValueTask DisposeAsync() {
            _listener.Stop();
            await _serving;
        }
    }
}
