using System.Security.Cryptography;
using System.Text;
using Elarion.Abstractions.Webhooks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>
/// Answers the calls of one receiver (spec 0160, FR-005 to FR-016): checks the bytes as they arrived, stores what is signed, and says so. The
/// sender learns nothing about a refusal; the log says why.
/// </summary>
internal sealed partial class WebhookReceiverEndpoint(
    WebhookReceiverDescriptor receiver,
    WebhookReceiversOptions options,
    WebhookIntake intake,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<WebhookReceiverEndpoint> logger) {
    /// <summary>The account in the route.</summary>
    public const string AccountParameter = "account";

    private const int MaxAccountLength = 256;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // What an unknown account is checked with, so that its call takes the same way as one with a wrong signature.
    private static readonly string[] SecretOfNobody = ["whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))];

    /// <summary>What one webhook brought, to give its members to the record of the receiver.</summary>
    private sealed record Received : ReceivedWebhook;

    public async Task HandleAsync(HttpContext http) {
        try {
            http.Response.StatusCode = await TakeAsync(http).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) {
            // The sender is gone, nothing was stored, and it comes again.
        }
    }

    private async Task<int> TakeAsync(HttpContext http) {
        var ct = http.RequestAborted;
        var scheme = receiver.Scheme ?? StandardWebhooksScheme.Instance;
        var now = time.GetUtcNow();
        try {
            if (scheme.CheckHeaders(RequestOf(http, now, default)) is { } early) return Refuse(early);
        }
        catch (Exception e) {
            return RefuseScheme(scheme, e, null);
        }

        if (http.Request.ContentLength > options.MaxBodyBytes) return Refuse(WebhookRefusal.Size);

        var account = http.Request.RouteValues[AccountParameter] as string;
        WebhookSource? source = null;
        try {
            if (account is not { Length: > MaxAccountLength }) source = await FindSourceAsync(account, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) {
            return Fail(e);
        }

        using var bytes = new WebhookBytes();
        try {
            // The limit of the server may be lower, and it bounds what the server reads on behind an answer. The server counts the frames of a chunked
            // body too, so it gets room for them; what decides is the count of WebhookBytes.
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature) feature.MaxRequestBodySize = 2L * options.MaxBodyBytes + 1024;
            if (!await bytes.ReadAsync(http.Request.Body, options.MaxBodyBytes, ct).ConfigureAwait(false)) return Refuse(WebhookRefusal.Size);

            var body = bytes.Written;
            VerifiedWebhook? verified;
            try {
                verified = scheme.Verify(RequestOf(http, now, body), source?.Secrets ?? SecretOfNobody);
            }
            catch (Exception e) {
                // The scheme may not like the secret of nobody.
                return source is null ? Refuse(WebhookRefusal.Account, account) : RefuseScheme(scheme, e, account);
            }

            if (source is null) return Refuse(WebhookRefusal.Account, account);
            if (verified is null) return Refuse(WebhookRefusal.Signature, account);
            if (string.IsNullOrWhiteSpace(verified.Id)) return Refuse(WebhookRefusal.Scheme, account);
            if (verified.SentAt is { } sentAt && !WebhookTimes.IsNow(sentAt, now)) return Refuse(WebhookRefusal.Time, account);
            if (TextOf(body.Span) is not { } text) return Refuse(WebhookRefusal.Encoding, account);

            return await StoreAsync(new Received {
                Id = verified.Id, Type = verified.Type, SentAt = verified.SentAt, ReceivedAt = now, Account = account, Body = text
            }, source.TenantId, ct).ConfigureAwait(false);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge) {
            return Refuse(WebhookRefusal.Size);
        }
    }

    private async Task<WebhookSource?> FindSourceAsync(string? account, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        var found = await scope.ServiceProvider.GetRequiredService<IWebhookSources>().FindAsync(receiver.Name, account, ct).ConfigureAwait(false);
        if (found is null) return null;

        // Anybody can sign with an empty secret.
        var secrets = found.Secrets.Where(static secret => !string.IsNullOrWhiteSpace(secret)).ToArray();
        return secrets.Length == 0 ? null : found with { Secrets = secrets };
    }

    private async Task<int> StoreAsync(ReceivedWebhook webhook, string? tenantId, CancellationToken ct) {
        WebhookIntakeResult result;
        try {
            result = await intake.StoreAsync(receiver, webhook, tenantId, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) {
            return Fail(e);
        }

        if (result == WebhookIntakeResult.Busy) return Fail(null);

        WebhookReceiverTelemetry.Record(receiver.Name, result == WebhookIntakeResult.Stored ? "stored" : "repeated");
        if (result == WebhookIntakeResult.Stored) LogStored(webhook.Id, receiver.Name);
        else LogRepeated(webhook.Id, receiver.Name);
        return StatusCodes.Status200OK;
    }

    private static WebhookRequest RequestOf(HttpContext http, DateTimeOffset now, ReadOnlyMemory<byte> body) {
        var headers = http.Request.Headers;
        return new WebhookRequest(name => headers.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : null) {
            Method = http.Request.Method, ReceivedAt = now, Body = body
        };
    }

    private static string? TextOf(ReadOnlySpan<byte> body) {
        try {
            return StrictUtf8.GetString(body);
        }
        catch (DecoderFallbackException) {
            return null;
        }
    }

    // The text of the exception may repeat a part of the body or the signature, so the log gets its type and where it came from.
    private int RefuseScheme(IWebhookScheme scheme, Exception exception, string? account) {
        LogSchemeThrew(scheme.GetType().Name, receiver.Name, exception.GetType().Name, exception.StackTrace);
        return Refuse(WebhookRefusal.Scheme, account);
    }

    private int Refuse(WebhookRefusal reason, string? account = null) {
        WebhookReceiverTelemetry.Record(receiver.Name, "refused", reason);
        LogRefused(receiver.Name, reason, account is null ? "" : $" at the account '{Printable(account)}'");
        return reason == WebhookRefusal.Size ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status401Unauthorized;
    }

    private int Fail(Exception? exception) {
        WebhookReceiverTelemetry.Record(receiver.Name, "failed");
        if (exception is null) LogBusy(receiver.Name);
        else LogFailed(receiver.Name, exception);
        return StatusCodes.Status503ServiceUnavailable;
    }

    // Anybody writes the account of a refused call, so it gets no line of its own into the log.
    private static string Printable(string account) {
        return string.Concat(account.Take(64).Select(static letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_' or '.' ? letter : '?'));
    }

    [LoggerMessage(LogLevel.Debug, "Stored the webhook {WebhookId} of the receiver '{Receiver}'.")]
    private partial void LogStored(string webhookId, string receiver);

    [LoggerMessage(LogLevel.Debug, "The webhook {WebhookId} of the receiver '{Receiver}' was stored before.")]
    private partial void LogRepeated(string webhookId, string receiver);

    [LoggerMessage(LogLevel.Warning, "Refused a call of the webhook receiver '{Receiver}'{Account}: {Reason}.")]
    private partial void LogRefused(string receiver, WebhookRefusal reason, string account);

    [LoggerMessage(LogLevel.Warning, "The scheme {Scheme} of the webhook receiver '{Receiver}' threw {Exception}:\n{StackTrace}")]
    private partial void LogSchemeThrew(string scheme, string receiver, string exception, string? stackTrace);

    [LoggerMessage(LogLevel.Warning, "Another call with the id of this webhook of the receiver '{Receiver}' is not done; the sender has to come again.")]
    private partial void LogBusy(string receiver);

    [LoggerMessage(LogLevel.Error, "A webhook of the receiver '{Receiver}' could not be stored; the sender has to come again.")]
    private partial void LogFailed(string receiver, Exception exception);
}
