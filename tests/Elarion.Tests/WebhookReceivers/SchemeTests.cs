using System.Security.Cryptography;
using System.Text;
using Elarion.Abstractions.Webhooks;
using Xunit;

namespace Elarion.Tests.WebhookReceivers;

/// <summary>The two schemes the published page shows (spec 0160, SC-004), and the comparison they use.</summary>
[Trait("Category", "Integration")]
public sealed class SchemeTests(ReceiverFixture fixture) : IClassFixture<ReceiverFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A call in the format of GitHub.</summary>
    public static HttpRequestMessage GitHub(string body, string delivery = "72d3162e-cc78-11e3-81ab-4c9367dc0958") {
        var request = ReceiverTestHost.Request("/webhooks/forge", body);
        request.Headers.Add("X-GitHub-Delivery", delivery);
        request.Headers.Add("X-GitHub-Event", "push");
        request.Headers.Add("X-Hub-Signature-256", "sha256=" + Hex(ReceiverTestHost.ForgeSecret, Encoding.UTF8.GetBytes(body)));
        return request;
    }

    [Fact]
    public void Spec0160_SC004_TheExampleOfGitHubsDocumentation_IsTaken() {
        // https://docs.github.com/en/webhooks/using-webhooks/validating-webhook-deliveries
        var headers = new Dictionary<string, string> {
            ["X-Hub-Signature-256"] = "sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17", ["X-GitHub-Event"] = "ping"
        };
        var request = new WebhookRequest(headers.GetValueOrDefault) { ReceivedAt = DateTimeOffset.UnixEpoch, Body = "Hello, World!"u8.ToArray() };
        var scheme = new GitHubScheme();
        Assert.Null(scheme.CheckHeaders(request));
        var verified = scheme.Verify(request, ["another", "It's a Secret to Everybody"]);
        Assert.Equal(("ping", null), (verified!.Type, verified.SentAt));
        Assert.Null(scheme.Verify(request, ["another"]));
    }

    [Fact]
    public async Task Spec0160_FR009_FR012_ASenderThatSignsNoTime_IsTakenOnce_ByWhatItSigned() {
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        Assert.Equal(200, await host.SendAsync(GitHub("""{"ref":"main"}""")));
        // Recorded, and sent a month later under another id that nobody signed.
        host.Clock.Advance(TimeSpan.FromDays(31));
        Assert.Equal(200, await host.SendAsync(GitHub("""{"ref":"main"}""", "another")));
        Assert.Equal(200, await host.SendAsync(GitHub("""{"ref":"other"}""")));
        await host.RunAsync();
        Assert.Equal(["""{"ref":"main"}""", """{"ref":"other"}"""], host.Probe.Handled.Select(static call => call.Webhook.Body).Order());
        Assert.All(host.Probe.Handled, static call => Assert.Equal(("push", null), (call.Webhook.Type, call.Webhook.SentAt)));
    }

    [Fact]
    public async Task Spec0160_SC004_TheHeaderOfStripesDocumentation_IsTaken() {
        // https://docs.stripe.com/webhooks shows this form: a time, two signatures, one of a test scheme, and three entries that nobody signed. It has
        // no complete example, so the signature is made here as the page says.
        await using var host = await ReceiverTestHost.StartAsync(fixture);
        const string body = """{"id":"evt_1","object":"event","type":"payment_intent.succeeded"}""";
        Assert.Equal(200, await host.SendAsync(Stripe(host.Now)));
        Assert.Equal(401, await host.SendAsync(Stripe(host.Now.AddMinutes(-6))));
        Assert.Equal(401, await host.SendAsync(Stripe(host.Now, "t=1")));
        Assert.Equal(401, await host.SendAsync(ReceiverTestHost.Request("/webhooks/cards", body)));
        await host.RunAsync();
        var webhook = Assert.Single(host.Probe.Handled).Webhook;
        Assert.Equal(("evt_1", "payment_intent.succeeded", host.Now), (webhook.Id, webhook.Type, webhook.SentAt));

        HttpRequestMessage Stripe(DateTimeOffset at, string? time = null) {
            var seconds = at.ToUnixTimeSeconds();
            var request = ReceiverTestHost.Request("/webhooks/cards", body);
            request.Headers.TryAddWithoutValidation("Stripe-Signature",
                $"{time ?? $"t={seconds}"},v1=5257a869e7ecebeda32affa62cdca3fa51cad7e77a0e56ff536d0ce8e108d8bd,v1={Hex(ReceiverTestHost.CardSecret, Encoding.UTF8.GetBytes($"{seconds}.{body}"))},"
                + "v0=6ffbb59b2300aae63f272406069a9788598b792a944a07aba816edb039989a39,secret=whsec_****,destination=we_xyz,payload=a25aefc6");
            return request;
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("zz")]
    [InlineData("757107")]
    [InlineData("757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e1")]
    [InlineData("757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e1z")]
    [InlineData("757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e1700")]
    public void Spec0160_FR007_TextThatIsNoSignature_DoesNotMatch_AndDoesNotThrow(string text) {
        Assert.False(WebhookSignature.MatchesHex("It's a Secret to Everybody"u8, "Hello, World!"u8, text));
        Assert.False(WebhookSignature.MatchesBase64("It's a Secret to Everybody"u8, "Hello, World!"u8, text));
    }

    [Fact]
    public void ASignature_Matches_InBothForms() {
        const string hex = "757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17";
        Assert.True(WebhookSignature.MatchesHex("It's a Secret to Everybody"u8, "Hello, World!"u8, hex));
        Assert.True(WebhookSignature.MatchesHex("It's a Secret to Everybody"u8, "Hello, World!"u8, hex.ToUpperInvariant()));
        Assert.True(WebhookSignature.MatchesBase64("It's a Secret to Everybody"u8, "Hello, World!"u8, Convert.ToBase64String(Convert.FromHexString(hex))));
    }

    private static string Hex(string secret, byte[] content) {
        return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), content));
    }
}
