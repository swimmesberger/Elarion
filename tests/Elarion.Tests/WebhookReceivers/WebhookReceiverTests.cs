using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Elarion.Abstractions;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Webhooks;
using Elarion.Webhooks;
using Elarion.WebhookReceivers.AspNetCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Elarion.Tests.WebhookReceivers;

/// <summary>What becomes of a webhook that arrives (spec 0160): checked, stored once, answered, and handled from the queue.</summary>
[Trait("Category", "Integration")]
public sealed class WebhookReceiverTests(ReceiverFixture fixture) : IClassFixture<ReceiverFixture> {
    private const string Body = """{ "type": "payment.succeeded",  "timestamp": "2026-03-02T08:00:00Z", "data": { "id": "pay_1", "note": "Größe \u0000 ✓" } }""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0160_FR001_FR013_FR014_ASignedWebhook_IsAnsweredBeforeItsHandlerRuns_WhichGetsTheBodyAsItWasSent() {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        using var answer = await host.Client.SendAsync(host.Signed(Body, "msg_17", at: host.Now.AddSeconds(-3)), Ct);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Empty(await answer.Content.ReadAsByteArrayAsync(Ct));
        Assert.Empty(host.Probe.Handled);
        Assert.Equal(1, await host.CountAsync("SELECT count(*) FROM elarion_queue_messages WHERE name = 'webhooks.payments'"));

        await host.RunAsync();
        var webhook = Assert.IsType<PaymentWebhook>(Assert.Single(host.Probe.Handled).Webhook);
        Assert.Equal(new PaymentWebhook {
            Id = "msg_17", Type = "payment.succeeded", SentAt = host.Now.AddSeconds(-3), ReceivedAt = host.Now, Account = null, Body = Body
        }, webhook);
        Assert.Equal(0, await host.MessagesAsync());
    }

    [Fact]
    public async Task Spec0160_FR007_TheHeadersOfSvix_AreTakenToo_AndAMixIsNot() {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, prefix: "svix-")));

        var mixed = host.Signed(Body, "msg_2");
        var signature = mixed.Headers.GetValues("webhook-signature").Single();
        mixed.Headers.Remove("webhook-signature");
        mixed.Headers.Add("svix-signature", signature);
        Assert.Equal(401, await host.SendAsync(mixed));
        Assert.Equal(1, await host.MessagesAsync());
    }

    [Fact]
    public async Task Spec0160_FR007_TheVectorOfTheStandard_IsTaken() {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        // Of the reference implementation: secret, id, time, body and signature.
        host.Clock.SetUtcNow(host.Now.AddDays(1));
        var scheme = new StandardWebhooksScheme();
        var headers = new Dictionary<string, string> {
            ["webhook-id"] = "msg_p5jXN8AQM9LWM0D4loKWxJek", ["webhook-timestamp"] = "1614265330",
            ["webhook-signature"] = "v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE="
        };
        var request = new WebhookRequest(headers.GetValueOrDefault) {
            ReceivedAt = DateTimeOffset.FromUnixTimeSeconds(1614265330), Body = """{"test": 2432232314}"""u8.ToArray()
        };
        Assert.Null(scheme.CheckHeaders(request));
        Assert.Equal("msg_p5jXN8AQM9LWM0D4loKWxJek", scheme.Verify(request, [ReceiverTestHost.Secret])!.Id);
        Assert.Null(scheme.Verify(request, [ReceiverTestHost.OtherSecret]));
    }

    [Fact]
    public async Task Spec0160_FR007_WhileASecretIsReplaced_EitherSigns() {
        var settings = ReceiverTestHost.Settings;
        settings["Elarion:WebhookReceivers:payments:Secrets:1"] = ReceiverTestHost.OtherSecret;
        await using var host = await ReceiverTestHost.StartAsync(fixture, settings: settings);
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, "msg_1")));
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, "msg_2", ReceiverTestHost.OtherSecret)));

        // A sender in its own rotation signs twice, and one of another version is skipped.
        var twice = host.Signed(Body, "msg_3");
        var good = twice.Headers.GetValues("webhook-signature").Single();
        twice.Headers.Remove("webhook-signature");
        twice.Headers.Add("webhook-signature", $"v1a,{Convert.ToBase64String(new byte[64])} v1,{Convert.ToBase64String(new byte[32])} {good}");
        Assert.Equal(200, await host.SendAsync(twice));
    }

    [Fact]
    public async Task Spec0160_FR007_ASecretThatCannotBeRead_DoesNotKeepTheOthersFromBeingTried() {
        // Changed after the start, which would have refused it.
        await using var host = await ReceiverTestHost.StartAsync(fixture, static services => services.AddSingleton<IWebhookSources>(new HalfTypedSecrets()), settings: []);
        Assert.Equal(200, await host.SendAsync(Body));
        Assert.Equal(401, await host.SendAsync(host.Signed(Body, "msg_2", secret: ReceiverTestHost.OtherSecret)));
        Assert.Contains(host.Log, static line => line.Level == LogLevel.Warning && line.Text.Contains(nameof(FormatException)));
        Assert.DoesNotContain(host.Log, static line => line.Text.Contains("not base64"));
    }

    private sealed class HalfTypedSecrets : IWebhookSources {
        public ValueTask<WebhookSource?> FindAsync(string receiver, string? account, CancellationToken ct) {
            return ValueTask.FromResult<WebhookSource?>(new WebhookSource(["whsec_not base64", ReceiverTestHost.Secret]));
        }
    }

    [Fact]
    public void Spec0160_FR007_HundredsOfSignatures_CostNoMoreThanOne() {
        // As many as the headers of a call can have, over the largest body: anybody can send that.
        const int count = 600;
        var body = new byte[1024 * 1024];
        var wrong = $"v1,{Convert.ToBase64String(new byte[32])}";
        var one = Fastest(wrong);
        var many = Fastest(string.Join(' ', Enumerable.Repeat(wrong, count)));
        Assert.True(many < one * 50, $"One signature took {one.TotalMilliseconds:0.0} ms, and {count} took {many.TotalMilliseconds:0.0} ms.");

        TimeSpan Fastest(string signature) {
            var headers = new Dictionary<string, string> {
                ["webhook-id"] = "msg_1", ["webhook-timestamp"] = "1614265330", ["webhook-signature"] = signature
            };
            var request = new WebhookRequest(headers.GetValueOrDefault) { ReceivedAt = DateTimeOffset.UnixEpoch, Body = body };
            return Enumerable.Range(0, 5).Min(_ => {
                var started = Stopwatch.GetTimestamp();
                Assert.Null(StandardWebhooksScheme.Instance.Verify(request, [ReceiverTestHost.Secret]));
                return Stopwatch.GetElapsedTime(started);
            });
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("acme")]
    public async Task Spec0160_FR011_AWebhookTakenBeforeARename_IsNotTakenAgain(string? account) {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        var before = host.App.Services.GetServices<WebhookReceiverDescriptor>().Single(static receiver => receiver.Name == "forge");
        var after = before with { Name = "code", Aliases = ["forge"] };
        // The sender got no answer, and comes again after the deployment. Without a signed time the memory is all that stops it (FR-012).
        Assert.Equal(WebhookIntakeResult.Stored, await TakeAsync(before, "push_1"));
        Assert.Equal(WebhookIntakeResult.Repeated, await TakeAsync(after, "push_1"));
        // While both run, either may be the first.
        Assert.Equal(WebhookIntakeResult.Stored, await TakeAsync(after, "push_2"));
        Assert.Equal(WebhookIntakeResult.Repeated, await TakeAsync(before, "push_2"));
        Assert.Equal(WebhookIntakeResult.Repeated, await TakeAsync(after, "push_2"));
        // The former name goes one day, and what was taken since the rename is still known.
        Assert.Equal(WebhookIntakeResult.Repeated, await TakeAsync(after with { Aliases = [] }, "push_2"));
        Assert.Equal(2, await host.MessagesAsync());

        Task<WebhookIntakeResult> TakeAsync(WebhookReceiverDescriptor receiver, string id) {
            return host.App.Services.GetRequiredService<WebhookIntake>()
                .StoreAsync(receiver, new ForgeWebhook { Id = id, Type = "push", ReceivedAt = host.Now, Account = account, Body = "{}" }, null, Ct);
        }
    }

    [Fact]
    public async Task Spec0160_FR011_AWebhookThatArrivesThreeTimes_IsHandledOnce() {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        var both = await Task.WhenAll(host.SendAsync(Body), host.SendAsync(Body));
        Assert.Equal([200, 200], both);
        await host.RunAsync();
        // The sender signs each attempt anew, and one it repeats has another body.
        host.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(200, await host.SendAsync(Body + " "));
        await host.RunAsync();
        Assert.Single(host.Probe.Handled);
    }

    [Fact]
    public async Task Spec0160_FR001_AHandlerThatFails_IsTriedAgain_WithoutTheSender() {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        host.Probe.During = (_, _) => Task.FromResult(host.Probe.Handled.Count == 1 ? AppError.Internal("The ledger is away.") : null);
        await host.SendAsync(Body);
        await host.RunAsync();
        Assert.Single(host.Probe.Handled);
        host.Clock.Advance(TimeSpan.FromHours(1));
        await host.RunAsync();
        Assert.Equal(2, host.Probe.Handled.Count);
        Assert.Equal(0, await host.MessagesAsync());
    }

    [Fact]
    public async Task Spec0160_FR013_AHandlerThatHangs_DelaysNoAnswer() {
        await using var host = await ReceiverTestHost.StartAsync(fixture, runsWorker: true);
        var hangs = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        host.Probe.During = async (_, ct) => {
            started.TrySetResult();
            await hangs.Task.WaitAsync(ct);
            return null;
        };
        Assert.Equal(200, await host.SendAsync(Body, "msg_1"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(200, await host.SendAsync(Body, "msg_2").WaitAsync(TimeSpan.FromSeconds(30), Ct));
        hangs.SetResult();
    }

    public static TheoryData<string, string> Forgeries => new() {
        { "body", "Signature" }, { "id", "Signature" }, { "time", "Signature" }, { "secret", "Signature" }, { "version", "Signature" }, { "old", "Time" },
        { "future", "Time" }, { "no id", "Headers" }, { "no time", "Headers" }, { "no signature", "Headers" }, { "two ids", "Headers" }, { "bad time", "Headers" },
        { "account", "Account" }, { "long account", "Account" }, { "bytes", "Encoding" }
    };

    [Theory]
    [MemberData(nameof(Forgeries))]
    public async Task Spec0160_FR005_FR008_FR010_FR014_FR015_WhatIsWrong_IsRefusedAlike_AndOnlyTheLogSaysWhy(string fault, string reason) {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        var request = Forge(host, fault);
        using var answer = await host.Client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
        Assert.Empty(await answer.Content.ReadAsByteArrayAsync(Ct));
        Assert.Empty(answer.Headers);
        Assert.Equal(0, await host.MessagesAsync());
        Assert.Equal(0, await host.RememberedAsync());
        var line = Assert.Single(host.Log, static line => line.Text.StartsWith("Refused a call")).Text;
        Assert.Contains($"receiver 'payments'", line);
        Assert.EndsWith($": {reason}.", line);
        Assert.DoesNotContain(host.Log, static line => line.Text.Contains("pay_1") || line.Text.Contains(ReceiverTestHost.Secret[6..]));
    }

    private static HttpRequestMessage Forge(ReceiverTestHost host, string fault) {
        switch (fault) {
            case "old":
                return host.Signed(Body, at: host.Now.AddMinutes(-5).AddSeconds(-1));
            case "future":
                return host.Signed(Body, at: host.Now.AddMinutes(5).AddSeconds(1));
            case "secret":
                return host.Signed(Body, secret: ReceiverTestHost.OtherSecret);
            case "account":
                return host.Signed(Body, url: "/webhooks/payments/acme%0AForged");
            case "long account":
                return host.Signed(Body, url: "/webhooks/payments/" + new string('a', 300));
            case "bytes":
                // The library signs text, so the bytes are signed here.
                byte[] bytes = [.. "{\"type\":\"pay_1"u8, 0xC3, 0x28, .. "\"}"u8];
                var time = host.Now.ToUnixTimeSeconds().ToString();
                var raw = ReceiverTestHost.Request("/webhooks/payments", "");
                raw.Content = new ByteArrayContent(bytes);
                raw.Headers.Add("webhook-id", "msg_1");
                raw.Headers.Add("webhook-timestamp", time);
                byte[] signedBytes = [.. Encoding.UTF8.GetBytes($"msg_1.{time}."), .. bytes];
                raw.Headers.Add("webhook-signature",
                    "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(ReceiverTestHost.Secret[6..]), signedBytes)));
                return raw;
        }

        var signed = host.Signed(Body);
        var changed = ReceiverTestHost.Request("/webhooks/payments", fault == "body" ? Body.Replace("pay_1", "pay_2") : Body);
        foreach (var (name, values) in signed.Headers) {
            var value = values.Single();
            switch (fault, name) {
                case ("id", "webhook-id"):
                    value = "msg_2";
                    break;
                case ("time", "webhook-timestamp"):
                    value = (long.Parse(value) + 1).ToString();
                    break;
                case ("bad time", "webhook-timestamp"):
                    value = "99999999999999999";
                    break;
                case ("version", "webhook-signature"):
                    value = value.Replace("v1,", "v2,");
                    break;
                case ("no id", "webhook-id") or ("no time", "webhook-timestamp") or ("no signature", "webhook-signature"):
                    continue;
                case ("two ids", "webhook-id"):
                    changed.Headers.Add(name, "msg_0");
                    break;
            }

            changed.Headers.Add(name, value);
        }

        return changed;
    }

    [Fact]
    public async Task Spec0160_FR008_FiveMinutes_AreTaken_InBothDirections() {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, "msg_1", at: host.Now.AddMinutes(-5))));
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, "msg_2", at: host.Now.AddMinutes(5))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0160_FR006_ABodyAboveTheLimit_IsRefused_AndOneOfTheLimitIsNot(bool usesKestrel) {
        var settings = ReceiverTestHost.Settings;
        settings["Elarion:WebhookReceivers:MaxBodyBytes"] = "40000";
        await using var host = await ReceiverTestHost.StartAsync(fixture, settings: settings, usesKestrel: usesKestrel);
        Assert.Equal(200, await host.SendAsync(Sized(40_000), "msg_1"));
        Assert.Equal(413, await host.SendAsync(Sized(40_001), "msg_2"));

        // Without a length the host counts.
        var unsized = host.Signed(Sized(40_001), "msg_3");
        unsized.Headers.TransferEncodingChunked = true;
        unsized.Content!.Headers.ContentLength = null;
        Assert.Equal(413, await host.SendAsync(unsized));
        var exact = host.Signed(Sized(40_000), "msg_4");
        exact.Headers.TransferEncodingChunked = true;
        Assert.Equal(200, await host.SendAsync(exact));
        Assert.Equal(2, await host.MessagesAsync());

        static string Sized(int length) {
            return $"{{\"data\":\"{new string('x', length - 11)}\"}}";
        }
    }

    [Fact]
    public async Task Spec0160_FR006_WhatTheHeadersRefuse_IsRefusedWithoutReadingTheBody_AndAnUnknownAccountIsNotToldBefore() {
        await using var host = await ReceiverTestHost.StartAsync(fixture, usesKestrel: true);
        // The body never comes, so an answer says that nobody waited for it.
        Assert.Equal(HttpStatusCode.Unauthorized, await AnswerWithoutBodyAsync("/webhooks/payments", host.Now.AddHours(-1), TimeSpan.FromSeconds(30)));
        Assert.Null(await AnswerWithoutBodyAsync("/webhooks/payments", host.Now, TimeSpan.FromSeconds(1)));
        Assert.Null(await AnswerWithoutBodyAsync("/webhooks/payments/nobody", host.Now, TimeSpan.FromSeconds(1)));

        async Task<HttpStatusCode?> AnswerWithoutBodyAsync(string url, DateTimeOffset at, TimeSpan patience) {
            var request = host.Signed(Body, at: at, url: url);
            request.Content = new NeverEndingContent();
            // Without it the client reads no answer before it has sent the body.
            request.Headers.ExpectContinue = true;
            using var enough = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            enough.CancelAfter(patience);
            try {
                using var answer = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, enough.Token);
                return answer.StatusCode;
            }
            catch (OperationCanceledException) when (!Ct.IsCancellationRequested) {
                return null;
            }
        }
    }

    private sealed class NeverEndingContent : HttpContent {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) {
            return SerializeToStreamAsync(stream, context, CancellationToken.None);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) {
            await stream.WriteAsync("{"u8.ToArray(), cancellationToken);
            await stream.FlushAsync(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        protected override bool TryComputeLength(out long length) {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task Spec0160_FR014_AReceiverNobodyDeclared_IsNotFound_AndAFormerNameIsStillAnswered() {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        Assert.Equal(404, await host.SendAsync(host.Signed(Body, url: "/webhooks/invoices")));
        Assert.Equal(200, await host.SendAsync(host.Signed(Body, url: "/webhooks/old-payments")));
        Assert.Equal(200, await host.SendAsync(host.Signed(Body)));
        await host.RunAsync();
        Assert.Single(host.Probe.Handled);
    }

    [Theory]
    [InlineData("elarion_queue_messages")]
    [InlineData("elarion_idempotency_keys")]
    public async Task Spec0160_FR011_FR014_WhatCannotBeStored_IsAskedForAgain_AndLeavesNothingBehind(string table) {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        await host.ExecuteAsync($"ALTER TABLE {table} RENAME TO away");
        Assert.Equal(503, await host.SendAsync(Body));
        await host.ExecuteAsync($"ALTER TABLE away RENAME TO {table}");
        Assert.Equal((0, 0), (await host.MessagesAsync(), await host.RememberedAsync()));
        Assert.Single(host.Log, static line => line.Level == LogLevel.Error && line.Text.Contains("could not be stored"));

        Assert.Equal(200, await host.SendAsync(Body));
        Assert.Equal((1, 1), (await host.MessagesAsync(), await host.RememberedAsync()));
    }

    // Under each of its names: a node of the version before a rename claims the former one alone.
    [Fact]
    public async Task Spec0160_FR014_WhileAnotherCallWithItsId_IsNotDone_TheSenderIsAskedToComeAgain_AfterSeconds() {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        await using (var other = new NpgsqlConnection(host.ConnectionString)) {
            await other.OpenAsync(Ct);
            await using var transaction = await other.BeginTransactionAsync(Ct);
            await using var claim = new NpgsqlCommand(
                """
                INSERT INTO elarion_idempotency_keys (operation, scope, owner, key, fingerprint, completed, is_failure, created_on_utc, version)
                VALUES ('webhooks.receive', 'global', 'old-payments', 'msg_1', '', false, false, now(), 1),
                       ('webhooks.receive', 'global', 'payments', 'msg_2', '', false, false, now(), 1)
                """, other, transaction);
            await claim.ExecuteNonQueryAsync(Ct);
            var started = Stopwatch.GetTimestamp();
            var answers = await Task.WhenAll(host.SendAsync(Body), host.SendAsync(Body, "msg_2"));
            Assert.Equal([503, 503], answers);
            // Well under the 30 seconds after which the driver gives up by itself.
            Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(20));
        }

        Assert.Equal(200, await host.SendAsync(Body));
        Assert.Equal(200, await host.SendAsync(Body, "msg_2"));
        Assert.Equal(2, await host.MessagesAsync());
    }

    [Theory]
    [InlineData("/webhooks/payments", 29, 31)]
    [InlineData("/webhooks/forge", 364, 366)]
    public async Task Spec0160_FR012_AnId_IsRemembered_ForThirtyDays_AndForAYearWithoutASignedTime(string url, int stillKnown, int forgotten) {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        var start = host.Now;
        Assert.Equal(200, await SendAsync());
        host.Clock.SetUtcNow(start.AddDays(stillKnown));
        await PurgeAsync();
        Assert.Equal(200, await SendAsync());
        Assert.Equal(1, await host.MessagesAsync());

        host.Clock.SetUtcNow(start.AddDays(forgotten));
        await PurgeAsync();
        Assert.Equal(200, await SendAsync());
        Assert.Equal(2, await host.MessagesAsync());

        Task<int> SendAsync() {
            return host.SendAsync(url.EndsWith("forge") ? SchemeTests.GitHub(Body) : host.Signed(Body));
        }

        async Task PurgeAsync() {
            await using var scope = host.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().PurgeCompletedAsync(host.Now, Ct);
        }
    }

    [Theory]
    [InlineData("throws", "Scheme")]
    [InlineData("throws early", "Scheme")]
    [InlineData("no id", "Scheme")]
    [InlineData("old", "Time")]
    [InlineData("nothing", "Signature")]
    [InlineData("early", "Headers")]
    public async Task Spec0160_FR009_FR014_ASchemeThatFails_IsARefusal_AndItCannotForgetTheTime(string fault, string reason) {
        await using var host = await ReceiverTestHost.StartAsync(fixture, services => WithScheme(services, new FaultyScheme(fault)));
        Assert.Equal(401, await host.SendAsync(Body));
        Assert.Contains(host.Log, line => line.Text.StartsWith("Refused a call") && line.Text.Contains($": {reason}."));
        Assert.Equal(fault.StartsWith("throws"), host.Log.Any(static line => line.Text.Contains("FaultyScheme of the webhook receiver 'payments' threw FormatException")));
        Assert.DoesNotContain(host.Log, static line => line.Text.Contains("is no number"));
        Assert.Equal(0, await host.MessagesAsync());
    }

    private static void WithScheme(IServiceCollection services, IWebhookScheme scheme) {
        var payments = services.Single(static service => service.ImplementationInstance is WebhookReceiverDescriptor { Name: "payments" });
        services.Remove(payments);
        services.AddSingleton((WebhookReceiverDescriptor)payments.ImplementationInstance! with { Scheme = scheme });
    }

    private sealed class FaultyScheme(string fault) : IWebhookScheme {
        public WebhookRefusal? CheckHeaders(WebhookRequest request) {
            Assert.True(request.Body.IsEmpty);
            return fault switch {
                "throws early" => throw new FormatException("No header."),
                "early" => WebhookRefusal.Headers,
                _ => null
            };
        }

        public VerifiedWebhook? Verify(WebhookRequest request, IReadOnlyList<string> secrets) {
            return fault switch {
                "throws" => throw new FormatException($"'{request.Header("webhook-signature")}' is no number."),
                "no id" => new VerifiedWebhook(" ", "", null),
                "old" => new VerifiedWebhook("a", "", request.ReceivedAt.AddMinutes(-6)),
                _ => null
            };
        }
    }

    [Fact]
    public async Task Spec0160_FR009_ABodyThatIsNoJson_IsForTheHandler() {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        foreach (var (body, index) in new[] { "", "plain", "[1]", "{\"type\":7}", "{\"data\":{\"type\":\"inner\"}}", "{\"type\":\"a\",", "{\"data\"" }.Select(static (body, index) => (body, index)))
            Assert.Equal(200, await host.SendAsync(body, $"msg_{index}"));
        await host.RunAsync();
        Assert.Equal(["", "", "", "", "", "a", ""], host.Probe.Handled.OrderBy(static call => call.Webhook.Id, StringComparer.Ordinal).Select(static call => call.Webhook.Type));
    }

    [Fact]
    public async Task Spec0160_FR011_ALongIdAndALongAccount_AreToldApart() {
        await using var host = await ReceiverTestHost.StartAsync(fixture, static services => services.AddSingleton<IWebhookSources>(new AnyAccount()));
        var account = new string('a', 200);
        var id = new string('i', 1000);
        foreach (var url in new[] { $"/webhooks/payments/{account}", $"/webhooks/payments/{account}b" })
        foreach (var one in new[] { id, id + "2", id })
            Assert.Equal(200, await host.SendAsync(host.Signed(Body, one, url: url)));
        Assert.Equal(4, await host.MessagesAsync());
        await host.RunAsync();
        Assert.Contains(host.Probe.Handled, call => call.Webhook.Id == id && call.Webhook.Account == account);
    }

    private sealed class AnyAccount : IWebhookSources {
        public ValueTask<WebhookSource?> FindAsync(string receiver, string? account, CancellationToken ct) {
            return ValueTask.FromResult<WebhookSource?>(new WebhookSource([ReceiverTestHost.Secret]));
        }
    }

    [Fact]
    public async Task Spec0160_FR004_AModuleThatIsSwitchedOff_HasNoReceiver() {
        await using var host = await ReceiverTestHost.StartAsync(ReceiverTestHost.Build(static services => services.AddElarionPostgreSql("Host=unused"), hasModule: false), "");
        Assert.Equal(404, await host.SendAsync(Body));
        Assert.Empty(host.App.Services.GetRequiredService<IWebhookReceivers>().All);
    }
}
