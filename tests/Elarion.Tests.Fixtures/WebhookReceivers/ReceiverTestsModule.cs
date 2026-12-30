using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Stores;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Webhooks;

namespace Elarion.Tests.WebhookReceivers;

/// <summary>
/// The module of the webhook receivers the tests of spec 0160 send to. Its generated registration (<c>ConfigureDefaultServices</c>) adds the
/// receivers, the queues of their handlers and their JSON metadata, as a host's bootstrapper does for an application's module.
/// </summary>
[AppModule("ReceiverTests")]
public static partial class ReceiverTestsModule;

/// <summary>A sender that follows Standard Webhooks.</summary>
[WebhookReceiver("payments", Aliases = ["old-payments"])]
public sealed record PaymentWebhook : ReceivedWebhook;

/// <summary>A sender that signs only the body, in the format of GitHub.</summary>
[WebhookReceiver("forge", Scheme = typeof(GitHubScheme))]
public sealed record ForgeWebhook : ReceivedWebhook;

/// <summary>A sender with a header of its own, in the format of Stripe.</summary>
[WebhookReceiver("cards", Scheme = typeof(StripeScheme))]
public sealed record CardWebhook : ReceivedWebhook;

/// <summary>What the handlers got, and what they do.</summary>
public sealed class ReceiverProbe {
    /// <summary>Every call of a handler, with the store it ran in.</summary>
    public ConcurrentQueue<(ReceivedWebhook Webhook, string? Store)> Handled { get; } = new();

    /// <summary>Runs in the handler, and answers its error.</summary>
    public Func<ReceivedWebhook, CancellationToken, Task<AppError?>>? During { get; set; }

    public async ValueTask<Result> HandleAsync(ReceivedWebhook webhook, IServiceProvider services, CancellationToken ct) {
        Handled.Enqueue((webhook, StoreScope.In(services).Key));
        return During is { } during && await during(webhook, ct) is { } error ? error : Result.Success();
    }
}

[ConsumeQueue(MaxAttempts = 3)]
public sealed class BookPayment(ReceiverProbe probe, IServiceProvider services) : IHandler<PaymentWebhook> {
    public ValueTask<Result> HandleAsync(PaymentWebhook webhook, CancellationToken ct) {
        return probe.HandleAsync(webhook, services, ct);
    }
}

public sealed class BuildCommit(ReceiverProbe probe, IServiceProvider services) : IHandler<ForgeWebhook> {
    public ValueTask<Result> HandleAsync(ForgeWebhook webhook, CancellationToken ct) {
        return probe.HandleAsync(webhook, services, ct);
    }
}

public sealed class BookCard(ReceiverProbe probe, IServiceProvider services) : IHandler<CardWebhook> {
    public ValueTask<Result> HandleAsync(CardWebhook webhook, CancellationToken ct) {
        return probe.HandleAsync(webhook, services, ct);
    }
}

// The two schemes the page "Webhooks" shows.

/// <summary>
/// <c>X-Hub-Signature-256: sha256=…</c> over the body alone: neither the id in the headers nor a time is signed, so the digest of the body is
/// the id.
/// </summary>
public sealed class GitHubScheme : IWebhookScheme {
    private const string Prefix = "sha256=";

    public WebhookRefusal? CheckHeaders(WebhookRequest request) {
        return request.Header("X-Hub-Signature-256")?.StartsWith(Prefix, StringComparison.Ordinal) == true ? null : WebhookRefusal.Headers;
    }

    public VerifiedWebhook? Verify(WebhookRequest request, IReadOnlyList<string> secrets) {
        var signature = request.Header("X-Hub-Signature-256")![Prefix.Length..];
        foreach (var secret in secrets)
            if (WebhookSignature.Of(Encoding.UTF8.GetBytes(secret), request.Body.Span).MatchesHex(signature))
                return new VerifiedWebhook(Convert.ToHexStringLower(SHA256.HashData(request.Body.Span)), request.Header("X-GitHub-Event") ?? "", null);
        return null;
    }
}

/// <summary><c>Stripe-Signature: t=…,v1=…</c> over the time, a dot and the body. The id and the type are in the body.</summary>
public sealed class StripeScheme : IWebhookScheme {
    public VerifiedWebhook? Verify(WebhookRequest request, IReadOnlyList<string> secrets) {
        var parts = (request.Header("Stripe-Signature") ?? "").Split(',').Select(static part => part.Trim().Split('=', 2)).Where(static part => part.Length == 2).ToArray();
        var time = parts.FirstOrDefault(static part => part[0] == "t")?[1];
        if (!long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return null;

        byte[] signed = [.. Encoding.UTF8.GetBytes(time + "."), .. request.Body.Span];
        foreach (var secret in secrets) {
            var expected = WebhookSignature.Of(Encoding.UTF8.GetBytes(secret), signed);
            if (!parts.Any(part => part[0] == "v1" && expected.MatchesHex(part[1]))) continue;

            using var body = JsonDocument.Parse(request.Body);
            return new VerifiedWebhook(body.RootElement.GetProperty("id").GetString()!, body.RootElement.GetProperty("type").GetString()!,
                DateTimeOffset.FromUnixTimeSeconds(seconds));
        }

        return null;
    }
}
