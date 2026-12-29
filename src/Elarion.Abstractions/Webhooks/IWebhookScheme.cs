namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// How one sender signs its webhooks, for a sender that does not follow Standard Webhooks (<see cref="WebhookReceiverAttribute.Scheme"/>).
/// One instance serves all calls, so it keeps nothing between them.
/// </summary>
/// <remarks>
/// <para>
/// What it answers has to be covered by the signature. An id or a time from a header that is not signed can be changed by whoever recorded
/// a webhook, and the same one is then taken again. A sender that signs only the body gives no id: use a digest of the body, and answer
/// <see langword="null"/> as the time.
/// </para>
/// <para>
/// The endpoint compares the time with the clock, remembers the id, and tells the sender nothing about a refusal. An exception is a refusal.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class CodeHostScheme : IWebhookScheme {
///     public VerifiedWebhook? Verify(WebhookRequest request, IReadOnlyList&lt;string&gt; secrets) {
///         var signature = request.Header("X-Hub-Signature-256");
///         if (signature?.StartsWith("sha256=", StringComparison.Ordinal) != true) return null;
///
///         foreach (var secret in secrets)
///             if (WebhookSignature.Of(Encoding.UTF8.GetBytes(secret), request.Body.Span).MatchesHex(signature.AsSpan(7)))
///                 return new VerifiedWebhook(Convert.ToHexString(SHA256.HashData(request.Body.Span)), request.Header("X-GitHub-Event") ?? "", null);
///         return null;
///     }
/// }
/// </code>
/// </example>
public interface IWebhookScheme {
    /// <summary>
    /// Why the headers alone refuse the webhook, or <see langword="null"/> when the body has to be read. It spares the host the body of a call
    /// that cannot be valid; <see cref="WebhookRequest.Body"/> is empty here.
    /// </summary>
    /// <param name="request">The call, without its body.</param>
    WebhookRefusal? CheckHeaders(WebhookRequest request) {
        return null;
    }

    /// <summary>What the signature covers, or <see langword="null"/> when it is not that of one of the secrets.</summary>
    /// <param name="request">The call.</param>
    /// <param name="secrets">The secrets of the sender, several while one is replaced. Each has to be tried.</param>
    VerifiedWebhook? Verify(WebhookRequest request, IReadOnlyList<string> secrets);
}

/// <summary>What a scheme found signed.</summary>
/// <param name="Id">The id of the webhook, the same each time it is sent. Within 30 days it is taken once.</param>
/// <param name="Type">What happened, in the words of the sender; empty when it does not say it.</param>
/// <param name="SentAt">
/// The signed time, which the endpoint refuses when it is more than five minutes from now. <see langword="null"/> when the sender signs none:
/// the id is then remembered for a year, since nothing else stops a webhook that somebody recorded.
/// </param>
public sealed record VerifiedWebhook(string Id, string Type, DateTimeOffset? SentAt);

/// <summary>Why a webhook was refused. The log and the metrics have it; the sender gets the same answer for each.</summary>
public enum WebhookRefusal {
    /// <summary>A header is missing or cannot be read.</summary>
    Headers,

    /// <summary>The signed time is more than five minutes from now.</summary>
    Time,

    /// <summary>The signature is not that of one of the secrets.</summary>
    Signature,

    /// <summary>The account in the URL is not known.</summary>
    Account,

    /// <summary>The body is larger than the host allows.</summary>
    Size,

    /// <summary>The body is not UTF-8.</summary>
    Encoding,

    /// <summary>The scheme failed, or answered no id.</summary>
    Scheme
}
