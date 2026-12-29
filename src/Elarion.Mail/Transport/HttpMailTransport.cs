using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Elarion.Abstractions.Mail;

namespace Elarion.Mail;

/// <summary>
/// The calls of Resend's API, for Resend and for a relay that speaks its request shape. The two differ in what they say of a mail and in
/// how long they know its key.
/// </summary>
internal sealed class HttpMailTransport(MailService service, IHttpClientFactory clients, TimeProvider time) : IMailTransport {
    public static readonly Uri ResendAddress = new("https://api.resend.com");

    private const int MaxError = 8 * 1024;
    private const int MaxReceipt = 256 * 1024;
    private const int MaxMessage = 500;

    private bool IsRelay => service == MailService.Relay;

    /// <inheritdoc />
    /// <remarks>Resend forgets a key after 24 hours. An hour less, for clocks that differ and the time of the call.</remarks>
    public TimeSpan? KeyLifetime => IsRelay ? null : TimeSpan.FromHours(23);

    /// <inheritdoc />
    public bool ChecksKeyFirst => IsRelay;

    /// <inheritdoc />
    public async ValueTask<MailSendResult> SendAsync(MailAccount account, MailToSend mail, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(mail);
        using var content = new MailRequestContent(MailBody.Write(service, mail));
        using var request = Request(HttpMethod.Post, account, "/emails");
        request.Content = content;
        request.Headers.TryAddWithoutValidation("Idempotency-Key", mail.Id.ToString("D"));
        try {
            using var response = await clients.CreateClient(MailOptions.HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return await ReadSentAsync(response, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNoAnswer(ex, ct)) {
            return content.WasAskedFor
                ? MailSendResult.NoAnswer($"The mail service did not answer: {Reason(ex)}")
                : MailSendResult.NotReached($"The mail service was not reached: {Reason(ex)}");
        }
    }

    /// <inheritdoc />
    public async ValueTask<MailReceiptResult> GetReceiptAsync(MailAccount account, string serviceMailId, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(account);
        using var request = Request(HttpMethod.Get, account, $"/emails/{Uri.EscapeDataString(serviceMailId)}");
        try {
            using var response = await clients.CreateClient(MailOptions.HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) {
                using var receipt = await ReadJsonAsync(response, MaxReceipt, ct).ConfigureAwait(false);
                return receipt is not null && MailReceiptReader.Read(service, receipt.RootElement) is { } read
                    ? MailReceiptResult.Read(read)
                    : MailReceiptResult.NotRead("The mail service answered a receipt that cannot be read.");
            }

            var error = await ReadErrorAsync(response, ct).ConfigureAwait(false);
            var said = Said(response, error);
            return response.StatusCode switch {
                _ when error?.Name == "restricted_api_key" => MailReceiptResult.NotRead(said, MailSendLayer.AccountRest, true),
                HttpStatusCode.Unauthorized => MailReceiptResult.NotRead(said, MailSendLayer.AccountRest),
                _ when error?.Name is "invalid_api_key" or "missing_api_key" => MailReceiptResult.NotRead(said, MailSendLayer.AccountRest),
                HttpStatusCode.TooManyRequests => MailReceiptResult.NotRead(said, RetryAfter(response) ?? MailSendLayer.LimitRest),
                _ => MailReceiptResult.NotRead(said)
            };
        }
        catch (Exception ex) when (IsNoAnswer(ex, ct)) {
            return MailReceiptResult.NotRead($"The mail service did not answer: {Reason(ex)}", TimeSpan.Zero);
        }
    }

    private async Task<MailSendResult> ReadSentAsync(HttpResponseMessage response, CancellationToken ct) {
        if (response.IsSuccessStatusCode) {
            using var receipt = await ReadJsonAsync(response, MaxReceipt, ct).ConfigureAwait(false);
            return receipt is not null && MailReceiptReader.Read(service, receipt.RootElement) is { ServiceMailId: not null } read
                ? MailSendResult.Taken(read)
                : MailSendResult.NoAnswer($"The mail service answered {(int)response.StatusCode} without an id.");
        }

        var error = await ReadErrorAsync(response, ct).ConfigureAwait(false);
        var said = Said(response, error);
        var code = error?.CodeOf(service);
        switch (response.StatusCode) {
            case HttpStatusCode.TooManyRequests:
                return MailSendResult.Limited(RetryAfter(response), said);
            case HttpStatusCode.Unauthorized:
                return MailSendResult.AccountRefused(said, code);
            case HttpStatusCode.Forbidden:
                return MailSendResult.Forbidden(said, code);
            case HttpStatusCode.Conflict:
                return error is { Name: "invalid_idempotent_request" } or { Code: "invalid_idempotent_request" }
                    ? MailSendResult.KeyReused(said, code)
                    : MailSendResult.Busy(said);
            // They speak of the way to the service: a proxy that does not know it, a connection that was slow or went elsewhere.
            case HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.RequestTimeout
                or HttpStatusCode.MisdirectedRequest or (HttpStatusCode)425:
                return MailSendResult.NoAnswer(said);
        }

        return (int)response.StatusCode is >= 400 and < 500 && code is not null
            ? MailSendResult.Refused(code, error!.Value.Message ?? said)
            : MailSendResult.NoAnswer(said);
    }

    private static HttpRequestMessage Request(HttpMethod method, MailAccount account, string path) {
        var request = new HttpRequestMessage(method, (account.Address ?? ResendAddress).AbsoluteUri.TrimEnd('/') + path);
        // On the request and not on the client, which all accounts share.
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("Elarion.Mail");
        return request;
    }

    // Everything but the end of the host: a time-out is a cancelled task whose token is not ours.
    private static bool IsNoAnswer(Exception ex, CancellationToken ct) {
        return !ct.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException;
    }

    private static string Reason(Exception ex) {
        return OneLine(ex switch {
            HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } http => $"{http.HttpRequestError} ({http.Message})",
            OperationCanceledException => "it took too long",
            _ => ex.Message
        });
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response) {
        return response.Headers.RetryAfter switch {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - time.GetUtcNow(),
            _ => null
        };
    }

    private static string Said(HttpResponseMessage response, ServiceError? error) {
        var status = $"The mail service answered {(int)response.StatusCode}";
        return error is not { } known
            ? $"{status} without an error of its own."
            : OneLine($"{status} {known.Code ?? known.Name}{(known.Message is null ? "" : $": {known.Message}")}");
    }

    /// <summary>What somebody else said, as the record of a mail and the log can have it: PostgreSQL takes no NUL in a text.</summary>
    internal static string OneLine(string text) {
        var line = string.Join(' ', string.Concat(text.Select(static letter => char.IsControl(letter) ? ' ' : letter))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= MaxMessage) return line;

        return line[..(char.IsHighSurrogate(line[MaxMessage - 1]) ? MaxMessage - 1 : MaxMessage)];
    }

    /// <summary>
    /// The error in the format of the service: JSON with a <c>name</c>, or with a <c>code</c> from a relay. A page of a proxy, an empty
    /// body and a problem document are none, and say nothing of the mail.
    /// </summary>
    private static async Task<ServiceError?> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct) {
        using var json = await ReadJsonAsync(response, MaxError, ct).ConfigureAwait(false);
        if (json is null || json.RootElement.ValueKind != JsonValueKind.Object) return null;

        var error = new ServiceError(TextOf(json.RootElement, "name"), TextOf(json.RootElement, "code"), TextOf(json.RootElement, "message"));
        return error.Name is null && error.Code is null ? null : error;
    }

    private static async Task<JsonDocument?> ReadJsonAsync(HttpResponseMessage response, int most, CancellationToken ct) {
        if (response.Content.Headers.ContentLength > most) return null;

        var buffer = new MemoryStream();
        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false)) {
            var chunk = new byte[8 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0) {
                if (buffer.Length + read > most) return null;
                buffer.Write(chunk, 0, read);
            }
        }

        try {
            return JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer.GetBuffer(), 0, (int)buffer.Length));
        }
        catch (JsonException) {
            return null;
        }
    }

    internal static string? TextOf(JsonElement json, string name) {
        if (!json.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;

        try {
            return OneLine(value.GetString()!) is { Length: > 0 } line ? line : null;
        }
        catch (InvalidOperationException) {
            // Half of a character, where somebody cut the text: it is no text, and what else the service says still counts.
            return null;
        }
    }

    private readonly record struct ServiceError(string? Name, string? Code, string? Message) {
        public string? CodeOf(MailService service) {
            return service == MailService.Relay ? Code ?? Name : Name;
        }
    }
}

/// <summary>What the words of a receipt mean (FR-033), for the poll and for Resend's webhooks.</summary>
internal static class MailReceiptReader {
    /// <summary>The receipt, or <see langword="null"/> when the answer is none.</summary>
    public static MailReceipt? Read(MailService service, JsonElement json) {
        if (json.ValueKind != JsonValueKind.Object || HttpMailTransport.TextOf(json, "id") is not { } id) return null;

        var (word, meaning) = service == MailService.Relay
            ? (HttpMailTransport.TextOf(json, "status"), OfRelay(HttpMailTransport.TextOf(json, "status")))
            : (HttpMailTransport.TextOf(json, "last_event"), OfResend(HttpMailTransport.TextOf(json, "last_event")));
        // The answer to a send has the id alone at Resend.
        var (state, isFinal) = meaning ?? (word is null ? MailState.Accepted : null, false);
        var failed = state is MailState.Failed or MailState.Bounced or MailState.Expired or MailState.Uncertain;
        return new MailReceipt {
            ServiceMailId = id, State = state, IsFinal = isFinal, Complained = word == "complained",
            FailureCode = failed ? HttpMailTransport.TextOf(json, "failure_code") ?? word : null,
            SentAgainAs = HttpMailTransport.TextOf(json, "resent_as")
        };
    }

    public static (MailState? State, bool IsFinal)? OfRelay(string? status) {
        return status switch {
            "queued" or "submitting" => (MailState.Accepted, false),
            "providerAccepted" => (MailState.Sent, true),
            "failed" => (MailState.Failed, true),
            "expired" => (MailState.Expired, true),
            // Somebody may find out, so it is asked for again.
            "uncertain" => (MailState.Uncertain, false),
            _ => null
        };
    }

    public static (MailState? State, bool IsFinal)? OfResend(string? lastEvent) {
        return lastEvent switch {
            "queued" or "scheduled" => (MailState.Accepted, false),
            "sent" or "delivery_delayed" => (MailState.Sent, false),
            "delivered" or "opened" or "clicked" or "complained" => (MailState.Delivered, true),
            "bounced" => (MailState.Bounced, true),
            "failed" or "suppressed" or "canceled" => (MailState.Failed, true),
            _ => null
        };
    }
}
