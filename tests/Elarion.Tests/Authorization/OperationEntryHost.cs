using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Pipeline;
using Elarion.Authorization;
using Elarion.Identity;
using Elarion.Tests.Operations;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Tests.Authorization;

/// <summary>
/// A host of the module <see cref="OperationEntryTestsModule"/>, whose pipelines and registration the generators wrote,
/// with the framework's authorization, the claims user and the handler sender, as a host composes them; no database.
/// A test reaches the module through the framework's transports and observes what a caller or the application observes:
/// the answer, which handlers ran (<see cref="Runs"/>), what was logged (<see cref="Logs"/>) and what the authorizer was
/// asked (<see cref="Asked"/>).
/// </summary>
internal sealed class OperationEntryHost : IAsyncDisposable {
    private OperationEntryHost(ServiceProvider services, HandlerRuns runs, CapturedLogs logs, AskedAuthorizer.Record asked) {
        Services = services;
        Runs = runs;
        Logs = logs;
        Asked = asked;
    }

    public ServiceProvider Services { get; }

    public HandlerRuns Runs { get; }

    public CapturedLogs Logs { get; }

    /// <summary>The handlers whose requirements the authorizer evaluated for a caller, one entry per evaluation.</summary>
    public AskedAuthorizer.Record Asked { get; }

    /// <summary>
    /// Builds the host. <paramref name="relay"/> is the code <see cref="Relay"/> runs once its caller was admitted;
    /// <paramref name="configure"/> adds what one test needs.
    /// </summary>
    public static OperationEntryHost Start(
        Func<IServiceProvider, CancellationToken, ValueTask<string>>? relay = null,
        Action<IServiceCollection>? configure = null) {
        var runs = new HandlerRuns();
        var logs = new CapturedLogs();
        var asked = new AskedAuthorizer.Record();
        var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(logs))
            .AddSingleton(runs)
            .AddSingleton(asked)
            .AddSingleton(new RelayCall(relay ?? (static (_, _) => ValueTask.FromResult("nothing to relay"))))
            // A host's authorizer that decorates the default one, registered before it as the authorization page says.
            .AddScoped<IAuthorizer, AskedAuthorizer>();
        // Before the framework's registrations, which a host's own replace (a resource authorizer, a bus).
        configure?.Invoke(services);
        services
            .AddElarionClaimsCurrentUser()
            .AddElarionAuthorization()
            .AddElarionHandlerSender()
            .AddElarionGrpcTransport(static context => context.UserState.TryGetValue(nameof(ClaimsPrincipal), out var user)
                ? (ClaimsPrincipal)user!
                : new ClaimsPrincipal(new ClaimsIdentity()));
        OperationEntryTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        return new OperationEntryHost(services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }),
            runs, logs, asked);
    }

    public ValueTask DisposeAsync() {
        return Services.DisposeAsync();
    }

    /// <summary>A dispatch context whose caller is <paramref name="user"/>.</summary>
    public static DispatchScopeContext Caller(ClaimsPrincipal user) {
        var context = new DispatchScopeContext();
        context.Set(user);
        return context;
    }

    /// <summary>A signed-in user who holds <paramref name="permissions"/> and the role <paramref name="role"/>.</summary>
    public static ClaimsPrincipal User(string id, string[] permissions, string? role = null) {
        var claims = new List<Claim> { new("sub", id) };
        claims.AddRange(permissions.Select(static permission => new Claim("permission", permission)));
        if (role is not null)
            claims.Add(new Claim(ClaimTypes.Role, role));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    /// <summary>A caller who is not signed in.</summary>
    public static ClaimsPrincipal Anonymous { get; } = new(new ClaimsIdentity());

    /// <summary>A gRPC call whose principal (through the host's principal factory) is <paramref name="user"/>.</summary>
    public static ServerCallContext GrpcCall(ClaimsPrincipal user, CancellationToken ct) {
        var call = new TestServerCallContext(ct);
        call.UserState[nameof(ClaimsPrincipal)] = user;
        return call;
    }

    /// <summary>A connection whose authenticated principal is <paramref name="user"/>.</summary>
    public static IClientConnectionSink Connection(ClaimsPrincipal user) {
        return new Sink(user);
    }

    /// <summary>
    /// Asserts that a caller who reached a handler that is no operation was refused (spec 0086, FR-014, FR-015): the
    /// handler did not run, the caller got a refusal, and a warning of the category <c>Elarion.Authorization</c> named
    /// the handler. What the refusal and the warning say is <see cref="ShouldBeTheRefusalOfAHandlerThatIsNoOperation"/>'s.
    /// </summary>
    public void ShouldHaveRefused(string handler, AppError? refusal) {
        ShouldHaveRefused(handler, refusal, Runs.Ran.Contains(handler), Logs);
    }

    /// <summary>
    /// As <see cref="ShouldHaveRefused(string, AppError?)"/>, for a host of another kind: whether the handler ran, and
    /// the host's log.
    /// </summary>
    public static void ShouldHaveRefused(string handler, AppError? refusal, bool ran, CapturedLogs logs) {
        refusal.Should().NotBeNull($"a caller cannot reach {handler}, which is no operation");
        ran.Should().BeFalse($"{handler} is no operation");
        var warning = logs.Entries.Should().Contain(entry => entry.Category == "Elarion.Authorization"
                                                             && entry.Level == LogLevel.Warning
                                                             && entry.Message.Contains($".{handler}", StringComparison.Ordinal))
            .Which.Message;
        ShouldBeTheRefusalOfAHandlerThatIsNoOperation(refusal!, warning);
    }

    /// <summary>As <see cref="ShouldHaveRefused(string, AppError?)"/>, for a gRPC call, whose refusal is a status.</summary>
    public void ShouldHaveRefused(string handler, RpcException? refusal) {
        refusal.Should().NotBeNull($"a caller cannot reach {handler}, which is no operation");
        ShouldHaveRefused(handler, new AppError {
            Kind = refusal!.StatusCode == StatusCode.PermissionDenied ? ErrorKind.Forbidden : ErrorKind.Internal,
            Message = refusal.Status.Detail
        });
    }

    /// <summary>
    /// Asserts that a transport found no way in to a handler that is no operation (spec 0088, FR-002, FR-010): the
    /// transport resolves the way in, which only an operation has, so it threw naming the way in it looked for, and the
    /// handler did not run.
    /// </summary>
    public void ShouldHaveFoundNoWayIn(string handler, Exception thrown) {
        thrown.Should().BeOfType<InvalidOperationException>();
        thrown.Message.Should().MatchRegex(@"Elarion\.Abstractions\.I(Stream)?Operation`2",
            "the transport resolves the way in, which a handler that is no operation has not");
        Runs.Ran.Should().NotContain(handler, $"{handler} is no operation");
    }

    /// <summary>
    /// What a caller gets today from a handler that is no operation, and what the warning says: the error
    /// <c>forbidden</c>, and the way in, <c>[Operation]</c>, named in the warning.
    /// </summary>
    public static void ShouldBeTheRefusalOfAHandlerThatIsNoOperation(AppError refusal, string warning) {
        refusal.Kind.Should().Be(ErrorKind.Forbidden);
        warning.Should().Contain("[Operation]");
    }

    /// <summary>
    /// The authorizer a host decorates the default one with: it records which handler's requirements it evaluated for a
    /// caller and answers as the default authorizer does.
    /// </summary>
    internal sealed class AskedAuthorizer(ClaimsAuthorizer inner, AskedAuthorizer.Record record) : IAuthorizer {
        public ValueTask<AppError?> AuthorizeAsync(AuthorizationRequirements requirements, object? resource,
            CancellationToken ct) {
            record.Add(requirements);
            return inner.AuthorizeAsync(requirements, resource, ct);
        }

        public ValueTask<AppError?> AuthorizeGateAsync(AuthorizationRequirements requirements, CancellationToken ct) {
            record.Add(requirements);
            return inner.AuthorizeGateAsync(requirements, ct);
        }

        internal sealed class Record {
            private readonly System.Collections.Concurrent.ConcurrentQueue<AuthorizationRequirements> _asked = new();

            /// <summary>The names of the handlers whose requirements were evaluated, in order.</summary>
            public IReadOnlyList<string> Handlers => [.. _asked.Select(static asked => asked.HandlerType?.Name ?? "?")];

            /// <summary>Everything the authorizer was asked, in order.</summary>
            public IReadOnlyList<AuthorizationRequirements> All => [.. _asked];

            public void Add(AuthorizationRequirements requirements) {
                _asked.Enqueue(requirements);
            }
        }
    }

    /// <summary>The log entries of the host, with their category.</summary>
    internal sealed class CapturedLogs : ILoggerProvider {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(string Category, LogLevel Level, string Message)>
            _entries = new();

        public IReadOnlyList<(string Category, LogLevel Level, string Message)> Entries => [.. _entries];

        public ILogger CreateLogger(string categoryName) {
            return new Logger(categoryName, _entries);
        }

        public void Dispose() { }

        private sealed class Logger(
            string category,
            System.Collections.Concurrent.ConcurrentQueue<(string Category, LogLevel Level, string Message)> entries)
            : ILogger {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) {
                return true;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) {
                entries.Enqueue((category, logLevel,
                    exception is null ? formatter(state, null) : $"{formatter(state, exception)} {exception}"));
            }
        }
    }

    private sealed class Sink(ClaimsPrincipal principal) : IClientConnectionSink {
        public ValueTask CloseAsync(
            ClientConnectionCloseReason reason = ClientConnectionCloseReason.Requested, CancellationToken ct = default) {
            throw new NotSupportedException();
        }

        public DateTimeOffset LastHeardAt => default;

        public ClientConnectionState ConnectionState { get; } = new(new ClientConnection {
            ConnectionId = "c1",
            Transport = "test",
            Principal = principal,
            PrincipalId = principal.FindFirst("sub")?.Value,
            ConnectedAt = DateTimeOffset.UnixEpoch
        });

        public ValueTask SendAsync<TPayload>(string name, TPayload payload, CancellationToken ct = default)
            where TPayload : class {
            throw new NotSupportedException();
        }

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            string name, TRequest request, ClientInvokeOptions? options = null, CancellationToken ct = default)
            where TRequest : class {
            throw new NotSupportedException();
        }
    }

    private sealed class TestServerCallContext(CancellationToken cancellationToken) : ServerCallContext {
        protected override string MethodCore => "/test.Service/Method";

        protected override string HostCore => "localhost";

        protected override string PeerCore => "ipv4:127.0.0.1:1";

        protected override DateTime DeadlineCore => DateTime.MaxValue;

        protected override Metadata RequestHeadersCore { get; } = [];

        protected override CancellationToken CancellationTokenCore => cancellationToken;

        protected override Metadata ResponseTrailersCore { get; } = [];

        protected override Status StatusCore { get; set; }

        protected override WriteOptions? WriteOptionsCore { get; set; }

        protected override AuthContext AuthContextCore { get; } = new("insecure", []);

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) {
            throw new NotSupportedException();
        }

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) {
            return Task.CompletedTask;
        }
    }
}
