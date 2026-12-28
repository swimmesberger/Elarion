using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;

namespace Elarion.Tests.Mail;

/// <summary>One request a mail service got.</summary>
internal sealed record ServiceRequest(HttpMethod Method, string Address, string? Authorization, string? Key, byte[] Body) {
    public JsonElement Json => JsonDocument.Parse(Body).RootElement;

    public string? Text(string name) {
        return Json.TryGetProperty(name, out var value) ? value.GetString() : null;
    }
}

/// <summary>
/// A mail service in the test (spec 0158, FR-041): Resend, which forgets a key after a day, or a relay, which keeps it for good. It does
/// what the published page asks of a service and no more. A test says what goes wrong with the next calls, or with all of them.
/// </summary>
internal sealed class MailServiceStandIn(FakeTimeProvider clock, bool isRelay) : HttpMessageHandler {
    public const string ApiKey = "test_mail_key";

    private readonly Queue<Fault> _next = [];
    private readonly Dictionary<string, (string Id, byte[] Body, DateTimeOffset At)> _keys = [];
    private readonly Dictionary<string, string> _failureCodes = [];

    public string AcceptedKey { get; set; } = ApiKey;

    public List<ServiceRequest> Requests { get; } = [];

    /// <summary>The mails the service took, each once, by its id.</summary>
    public Dictionary<string, ServiceRequest> Taken { get; } = [];

    /// <summary>What the service says of a mail it took.</summary>
    public Dictionary<string, string> Status { get; } = [];

    /// <summary>The mail a person at the relay sent in place of another one.</summary>
    public Dictionary<string, string> SentAgainAs { get; } = [];

    /// <summary>The id it gives to every mail, as a broken service would.</summary>
    public string? OnlyId { get; set; }

    /// <summary>What goes wrong with every call until a test takes it away.</summary>
    public Fault? Always { get; set; }

    /// <summary>What happens at the service while a call is open.</summary>
    public Func<ServiceRequest, Task>? During { get; set; }

    public IEnumerable<ServiceRequest> Sends => Requests.Where(static request => request.Method == HttpMethod.Post);

    public IEnumerable<ServiceRequest> Polls => Requests.Where(static request => request.Method == HttpMethod.Get);

    public void Next(params Fault[] faults) {
        foreach (var fault in faults) _next.Enqueue(fault);
    }

    public void Fails(string id, string status, string code) {
        Status[id] = status;
        _failureCodes[id] = code;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        var fault = _next.TryDequeue(out var next) ? next : Always;
        if (fault?.Takes is { } takes) clock.Advance(takes);
        // Without a connection nobody asks for the body.
        if (fault?.Kind == FaultKind.NotReached) {
            Requests.Add(new ServiceRequest(request.Method, request.RequestUri!.AbsoluteUri, null, null, []));
            throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused");
        }

        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var key = request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null;
        var got = new ServiceRequest(request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), key, body);
        Requests.Add(got);
        if (During is { } during) await during(got);
        if (fault?.Kind == FaultKind.Lost) throw new HttpRequestException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
        if (fault?.Kind == FaultKind.Answer) return fault.Response!();

        var answer = Answer(got);
        return fault?.Kind == FaultKind.AnswerLost
            ? throw new HttpRequestException(HttpRequestError.ResponseEnded, "The response ended prematurely.")
            : answer;
    }

    private HttpResponseMessage Answer(ServiceRequest request) {
        if (request.Authorization != $"Bearer {AcceptedKey}") return Error(401, "invalid_api_key", "API key is invalid");
        if (request.Method == HttpMethod.Get) {
            var id = request.Address[(request.Address.LastIndexOf('/') + 1)..];
            return Taken.ContainsKey(id) ? Json(200, Receipt(id)) : Error(404, "not_found", "Email not found");
        }

        if (_keys.TryGetValue(request.Key!, out var known) && (isRelay || clock.GetUtcNow() - known.At < TimeSpan.FromHours(24)))
            return known.Body.AsSpan().SequenceEqual(request.Body)
                ? Sent(known.Id)
                : Error(409, "invalid_idempotent_request", "This key was used with another body");

        // It looks at the key first, so an old mail it has is answered, and an old one it does not know is refused.
        if (isRelay && DateTimeOffset.Parse(request.Text("expires_at")!, CultureInfo.InvariantCulture) <= clock.GetUtcNow())
            return Error(422, "invalid_expiry", "expires_at is over");

        var taken = OnlyId ?? Guid.NewGuid().ToString();
        _keys[request.Key!] = (taken, request.Body, clock.GetUtcNow());
        Taken[taken] = request;
        Status.TryAdd(taken, isRelay ? "queued" : "sent");
        return Sent(taken);
    }

    private HttpResponseMessage Sent(string id) {
        return isRelay ? Json(202, Receipt(id)) : Json(200, $$"""{"id":"{{id}}"}""");
    }

    private string Receipt(string id) {
        var code = _failureCodes.TryGetValue(id, out var known) ? $",\"failure_code\":\"{known}\"" : "";
        var again = SentAgainAs.TryGetValue(id, out var other) ? $",\"resent_as\":\"{other}\"" : "";
        return $$"""{"object":"email","id":"{{id}}","{{(isRelay ? "status" : "last_event")}}":"{{Status[id]}}"{{code}}{{again}}}""";
    }

    public static HttpResponseMessage Json(int status, string json) {
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private HttpResponseMessage Error(int status, string name, string message) {
        return Json(status, isRelay
            ? $$"""{"statusCode":{{status}},"code":"{{name}}","message":"{{message}}"}"""
            : $$"""{"statusCode":{{status}},"name":"{{name}}","message":"{{message}}"}""");
    }

    protected override void Dispose(bool disposing) {
        // The client factory ends its handlers after a while; the service stays.
    }
}

internal enum FaultKind {
    /// <summary>No connection.</summary>
    NotReached,

    /// <summary>The connection ends before the service took the mail.</summary>
    Lost,

    /// <summary>The service takes the mail, and its answer does not come back.</summary>
    AnswerLost,

    /// <summary>Another answer, of the service or of something between.</summary>
    Answer
}

/// <summary>What goes wrong with a call.</summary>
internal sealed record Fault(FaultKind Kind, Func<HttpResponseMessage>? Response = null) {
    public static readonly Fault NotReached = new(FaultKind.NotReached);
    public static readonly Fault Lost = new(FaultKind.Lost);
    public static readonly Fault AnswerLost = new(FaultKind.AnswerLost);

    /// <summary>How long the call takes on the clock of the application.</summary>
    public TimeSpan? Takes { get; init; }

    /// <summary>An error in the format of the service.</summary>
    public static Fault Error(int status, string name, TimeSpan? retryAfter = null) {
        return new Fault(FaultKind.Answer, () => {
            var response = MailServiceStandIn.Json(status, $$"""{"statusCode":{{status}},"name":"{{name}}","message":"The service says {{name}}."}""");
            if (retryAfter is { } after) response.Headers.RetryAfter = new RetryConditionHeaderValue(after);
            return response;
        });
    }

    /// <summary>A page of something between the application and the service.</summary>
    public static Fault Page(int status) {
        return new Fault(FaultKind.Answer, () => new HttpResponseMessage((HttpStatusCode)status) {
            Content = new StringContent($"<html><body>{status}</body></html>", Encoding.UTF8, "text/html")
        });
    }
}
