using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Elarion.Tests.Devices;

/// <summary>
/// The server's side of one vector: it takes what a device says in the order of the file, and answers from it. What the device
/// says beyond the vector is allowed; what the vector says and the device does not is a <see cref="Problem"/>.
/// </summary>
internal sealed class VectorServer(DeviceVector vector) : HttpMessageHandler {
    public const string Device = "north-3";
    public const string Token = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private static readonly Dictionary<string, string> Known = new() {
        ["<code>"] = "K7QF-2M9D", ["<token>"] = Token, ["<device>"] = Device,
        ["<command>"] = "0198c7e3-0a4b-7d0e-8a51-6f0c2b9d1e44", ["<release>"] = "0198c7e3-0a4b-7d0e-8a51-6f0c2b9d1e55",
        ["\"<time>\""] = "1785000000000", ["<text>"] = "It went wrong."
    };

    // Among the messages of a link: the end of it.
    private const string Broken = "";

    private readonly Lock _gate = new();
    private int _next;

    public bool IsDone {
        get {
            lock (_gate) return _next == vector.Steps.Count;
        }
    }

    public string? Problem { get; private set; }

    /// <summary>The first text a device says under this name anywhere in the vector.</summary>
    public string? TextOf(string name) {
        return vector.Steps.Where(static step => step.From == "device" && step.Message is JsonObject)
            .Select(step => step.Message!["params"]?[name]).FirstOrDefault(static value => value is not null) is { } text
            ? Fill(text).GetValue<string>()
            : name == "code" ? Known["<code>"] : null;
    }

    public JsonNode? First(string method) {
        return All(method).FirstOrDefault();
    }

    /// <summary>The parameters of each message of this method the device sends.</summary>
    public IEnumerable<JsonNode> All(string method) {
        return vector.Steps.Where(step => step.From == "device" && step.Message is JsonObject message
                                                               && message["method"]?.GetValue<string>() == method)
            .Select(static step => Fill(step.Message!["params"]!));
    }

    /// <summary>Opens a link to it.</summary>
    public WebSocket Open() {
        return new Socket(this);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        var answers = Take(await request.Content!.ReadAsStringAsync(cancellationToken));
        return new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new StringContent(answers.Single(), Encoding.UTF8, "application/json")
        };
    }

    // What the server says next; a hello the vector does not show is answered all the same.
    private IReadOnlyList<string> Take(string text) {
        lock (_gate) {
            var said = JsonNode.Parse(text)!;
            var id = said["id"]!.GetValue<long>();
            while (_next < vector.Steps.Count && vector.Steps[_next].When is not null) _next++;
            // Without a method it is the answer to a call.
            var method = said["method"]?.GetValue<string>();
            if (method == "devices.hello" && First(method) is null)
                return [$$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"time":1,"reportSeconds":300,"reconnectSeconds":30,"maxMessageBytes":65536}}"""];

            var expected = _next < vector.Steps.Count ? Fill(vector.Steps[_next].Message!) : null;
            if (expected is null || expected["method"]?.GetValue<string>() != method || Missing(expected["params"], said["params"])
                || Missing(expected["result"], said["result"]) || Missing(expected["error"], said["error"])) {
                Problem ??= $"The device said {text}, the vector {expected?.ToJsonString() ?? "nothing"}.";
                return [$$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32603,"message":"unexpected"}}"""];
            }

            _next++;
            var answers = new List<string>();
            for (; _next < vector.Steps.Count && vector.Steps[_next].From != "device"; _next++)
                if (vector.Steps[_next].Message is { } message) {
                    var answer = Fill(message);
                    if (answer["id"] is not null && answer["method"] is null) answer["id"] = id;
                    // The device returns at once, not within the time a fleet spreads its return over.
                    if (answer["result"]?["reconnectSeconds"] is not null) answer["result"]!["reconnectSeconds"] = 0;
                    answers.Add(answer.ToJsonString());
                }
                else if (vector.Steps[_next].When == "break") answers.Add(Broken);

            return answers;
        }
    }

    // A token the device makes is its own.
    private static bool Missing(JsonNode? expected, JsonNode? said) {
        return expected switch {
            null => false,
            // A sentence for people is the device's own.
            JsonValue text when text.TryGetValue(out string? sentence) && sentence == Known["<text>"] => said is null,
            JsonObject members when said is JsonObject others => members.Any(member =>
                member.Key is not ("token" or "uptimeSeconds" or "moonPhase" or "softwareVersion") && Missing(member.Value, others[member.Key])),
            _ => !JsonNode.DeepEquals(expected, said)
        };
    }

    private static JsonNode Fill(JsonNode message) {
        return JsonNode.Parse(DeviceVectors.Fill(message, Known))!;
    }

    private sealed class Socket(VectorServer server) : WebSocket {
        private readonly Channel<string> _toDevice = Channel.CreateUnbounded<string>();
        private readonly MemoryStream _pending = new();
        private WebSocketState _state = WebSocketState.Open;

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => _state;

        public override string? SubProtocol => "elarion.device.v1";

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
            CancellationToken cancellationToken) {
            foreach (var answer in server.Take(Encoding.UTF8.GetString(buffer))) _toDevice.Writer.TryWrite(answer);
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) {
            if (_pending.Position == _pending.Length) {
                var next = Encoding.UTF8.GetBytes(await _toDevice.Reader.ReadAsync(cancellationToken));
                if (next.Length == 0) throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
                _pending.SetLength(0);
                _pending.Write(next);
                _pending.Position = 0;
            }

            var count = _pending.Read(buffer);
            return new WebSocketReceiveResult(count, WebSocketMessageType.Text, _pending.Position == _pending.Length);
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) {
            return CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
        }

        public override void Abort() {
            _state = WebSocketState.Aborted;
        }

        public override void Dispose() {
            _state = WebSocketState.Closed;
        }
    }
}
