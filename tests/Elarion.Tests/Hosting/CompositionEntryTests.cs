using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Resilience;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Validation;
using Elarion.AspNetCore;
using Elarion.Caching;
using Elarion.Hosting;
using Elarion.Resilience;
using Elarion.Validation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// The composition entry (ADR-0152, spec 0025): one test per row of the table of forgotten calls, and the rules every
/// composition keeps. The generated <c>AddElarion</c> of a host calls <see cref="ElarionComposition.Compose"/> with its
/// bootstrapper's composition; these tests hand it a composition that records what a module's generated registration
/// records, and call the package defaults the generated composition calls.
/// </summary>
public sealed class CompositionEntryTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A capability without its provider refuses to build the provider, naming the handler, its module and the remedy.
    [Theory]
    [InlineData(ElarionCapability.Validation, "validates its request", "IRequestValidator", "reference Elarion.Validation")]
    [InlineData(ElarionCapability.Resilience, "is [Resilient]", "IResiliencePipelineRunner", "reference Elarion.Resilience")]
    [InlineData(ElarionCapability.Idempotency, "is idempotent", "IIdempotencyStore", "reference Elarion.Idempotency.PostgreSql")]
    [InlineData(ElarionCapability.Auditing, "is [Auditable]", "IAuditTrail", "reference Elarion.Auditing.PostgreSql")]
    [InlineData(ElarionCapability.RateLimiting, "names a rate limit policy ([RateLimit])", "IOperationRateLimiter", "reference Elarion.RateLimiting")]
    [InlineData(ElarionCapability.ClientCommands, "is a client command", "IClientCommands", "reference Elarion.ClientCommands")]
    [InlineData(ElarionCapability.Mail, "sends mails", "IMailer", "reference Elarion.Mail")]
    [InlineData(ElarionCapability.Webhooks, "sends webhooks", "IWebhookPublisher", "reference Elarion.Webhooks")]
    [InlineData(ElarionCapability.FeatureFlags, "is behind a feature gate", "IFeatureFlagService", "declare the flag")]
    public void ACapabilityWithoutItsProvider_RefusesToBuild_NamingTheHandler(
        ElarionCapability capability, string description, string service, string remedy) {
        var builder = Builder();
        Compose(builder, elarion => elarion.UseDatabase(new ElarionDatabase {
            Kind = ElarionDatabaseKind.PostgreSql, ConnectionString = "Host=unused"
        }), elarion => Use(elarion, capability));

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"The host cannot start:*Handler PlaceOrder of module Orders {description}, and no {service} is registered: {remedy}*");
    }

    [Fact]
    public void ACapabilityUsedByTwoHandlers_IsSaidOnce_NamingTheFirst() {
        var builder = Builder();
        Compose(builder, elarion => elarion.UseInMemory(), elarion => {
            Use(elarion, ElarionCapability.Resilience);
            Use(elarion, ElarionCapability.Resilience, "ListOrders");
        });

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Handler PlaceOrder of module Orders (and 1 more) is [Resilient]");
    }

    // The package defaults register what the composed modules use, without a call of their own.
    [Fact]
    public void TheReferencedPackagesDefaults_RegisterTheProvidersTheModulesUse() {
        var builder = Builder();
        Compose(builder, elarion => elarion.UseInMemory(), elarion => {
            Use(elarion, ElarionCapability.Validation);
            Use(elarion, ElarionCapability.Resilience);
            Use(elarion, ElarionCapability.Idempotency);
            Use(elarion, ElarionCapability.Transactions);
            ValidationPackageDefaults.Register(elarion);
            ResiliencePackageDefaults.Register(elarion);
        });

        using var host = builder.Build();

        host.Services.GetService<IRequestValidator>().Should().NotBeNull();
        host.Services.GetService<IResiliencePipelineRunner>().Should().NotBeNull();
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetService<IIdempotencyStore>().Should().NotBeNull();
        scope.ServiceProvider.GetService<IUnitOfWork>().Should().NotBeNull();
    }

    [Fact]
    public void APackageDefault_ReadsWhichCapabilitiesTheModulesUse() {
        var unused = Builder();
        Compose(unused, elarion => elarion.UseInMemory(), ResiliencePackageDefaults.Register);
        var used = Builder();
        Compose(used, elarion => elarion.UseInMemory(), elarion => {
            Use(elarion, ElarionCapability.Resilience);
            ResiliencePackageDefaults.Register(elarion);
        });

        unused.Services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IResiliencePipelineRunner),
            "no composed module is resilient, so the package registers nothing");
        used.Services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IResiliencePipelineRunner));
    }

    // Spec 0150, FR-028 and FR-029.
    [Fact]
    public void EveryHost_HasTheHandlerCache_WithoutAPackage_AndOneOfTheApplicationReplacesIt() {
        var plain = Builder();
        Compose(plain, elarion => elarion.UseInMemory(), static _ => { });
        var own = Builder();
        own.Services.AddScoped<IHandlerCache, ApplicationsCache>();
        Compose(own, elarion => elarion.UseInMemory(), static _ => { });

        using var host = plain.Build();
        using var other = own.Build();
        using var scope = host.Services.CreateScope();
        using var otherScope = other.Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<IHandlerCache>().Should().BeOfType<HandlerCache>();
        otherScope.ServiceProvider.GetServices<IHandlerCache>().Should().ContainSingle().Which.Should().BeOfType<ApplicationsCache>();
    }

    private sealed class ApplicationsCache : IHandlerCache {
        public ValueTask<TResponse> GetOrCreateAsync<TRequest, TResponse>(IHandlerCachePolicy<TRequest, TResponse> policy, TRequest request,
            Func<CancellationToken, ValueTask<TResponse>> factory, CancellationToken ct) {
            return factory(ct);
        }

        public ValueTask InvalidateWithCommitAsync(IHandlerCacheInvalidationPolicy policy, CancellationToken ct) {
            return ValueTask.CompletedTask;
        }
    }

    // A command in a host that names no database: no unit of work that commits nothing stands in.
    [Fact]
    public void ACommand_InAHostThatNamesNoDatabase_RefusesToBuild_AndNoInMemoryUnitOfWorkStandsIn() {
        var builder = Builder();
        Compose(builder, null, elarion => {
            Use(elarion, ElarionCapability.Transactions);
            Use(elarion, ElarionCapability.Idempotency);
        });

        builder.Services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IUnitOfWork));
        builder.Services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IIdempotencyStore));
        var act = () => builder.Build();

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain(
            "The host names no database: call UsePostgreSql, UseSqlite or UseInMemory in AddElarion.");
        message.Should().NotContain("runs in a transaction", "the missing database is said once, as the database's gap");
    }

    [Fact]
    public void AHostThatNamesNoDatabase_RefusesToBuild() {
        var builder = Builder();
        Compose(builder, null, static _ => { });

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage("*The host names no database*");
    }

    [Fact]
    public void NamingTwoDatabases_Throws() {
        var builder = Builder();

        var act = () => Compose(builder, elarion => elarion.UseInMemory().UsePostgreSql("Host=unused"), static _ => { });

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task UseInMemory_RegistersTheInMemoryStandIns_AndTheHostStarts() {
        var builder = Builder();
        Compose(builder, elarion => elarion.UseInMemory(), elarion => {
            Use(elarion, ElarionCapability.Transactions);
            Use(elarion, ElarionCapability.Idempotency);
        });

        using var host = builder.Build();
        await host.StartAsync(Ct);

        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IUnitOfWork>().GetType().Name.Should().Be("InMemoryUnitOfWork");
        scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().GetType().Name.Should().Be("InMemoryIdempotencyStore");
        await host.StopAsync(Ct);
    }

    // The schema export builds the host without its connection string and never connects; the start refuses.
    [Fact]
    public async Task UsePostgreSqlWithoutAConnectionString_Builds_AndRefusesToStart() {
        var builder = Builder();
        Compose(builder, elarion => elarion.UsePostgreSql(null), elarion => Use(elarion, ElarionCapability.Transactions));

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*The host names a PostgreSql database without a connection string.*");
    }

    [Fact]
    public void AddElarionTwice_Throws() {
        var builder = Builder();
        Compose(builder, elarion => elarion.UseInMemory(), static _ => { });

        var act = () => Compose(builder, elarion => elarion.UseInMemory(), static _ => { });

        act.Should().Throw<InvalidOperationException>().WithMessage("AddElarion composes the host once*");
    }

    // A handler that requires a permission in a host that never says who holds one: authorization is registered
    // anyway, grants nothing, and the host warns at start; the requirement is never skipped.
    [Fact]
    public async Task AHostWithoutUseAuthorization_RegistersAuthorization_ThatGrantsNothing_AndWarnsAtStart() {
        var builder = Builder();
        var log = new CapturingLoggerProvider();
        builder.Logging.AddProvider(log);
        Compose(builder, elarion => elarion.UseInMemory(), RequirePermission);

        using var host = builder.Build();
        await host.StartAsync(Ct);

        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetService<IPermissionChecker>().Should().NotBeNull();
        log.Warnings.Should().Contain(warning => warning.StartsWith("No permission is granted", StringComparison.Ordinal));
        await host.StopAsync(Ct);
    }

    // An application whose operations are all [AllowAnonymous] has no permission in its catalog: nothing to grant, no
    // warning.
    [Fact]
    public async Task AHostWithoutUseAuthorization_WhoseOperationsRequireNoPermission_DoesNotWarn() {
        var builder = Builder();
        var log = new CapturingLoggerProvider();
        builder.Logging.AddProvider(log);
        Compose(builder, elarion => elarion.UseInMemory(), static _ => { });

        using var host = builder.Build();
        await host.StartAsync(Ct);

        log.Warnings.Should().NotContain(warning => warning.StartsWith("No permission is granted", StringComparison.Ordinal));
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task UseAuthorization_GrantsAndDoesNotWarn() {
        var builder = Builder();
        var log = new CapturingLoggerProvider();
        builder.Logging.AddProvider(log);
        Compose(builder, elarion => elarion.UseInMemory().UseAuthorization(grants => grants.GrantAll("admin")),
            RequirePermission);

        using var host = builder.Build();
        await host.StartAsync(Ct);

        log.Warnings.Should().NotContain(warning => warning.StartsWith("No permission is granted", StringComparison.Ordinal));
        await host.StopAsync(Ct);
    }

    // The request half: UseElarion carries the caller into every generated route, MapElarion maps them once.
    [Fact]
    public async Task UseElarion_CarriesTheAuthenticatedCaller_IntoTheRoutesMapElarionMaps() {
        await using var app = WebHost();
        app.Use((context, next) => {
            if (context.Request.Headers.Authorization is [{ } user])
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user)], "Test"));
            return next(context);
        });
        app.UseElarion();
        app.MapElarion();
        await app.StartAsync(Ct);

        using var client = new HttpClient { BaseAddress = Address(app) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/whoami");
        request.Headers.TryAddWithoutValidation("Authorization", "ada");
        using var response = await client.SendAsync(request, Ct);

        (await response.Content.ReadAsStringAsync(Ct)).Should().Be("ada");
        await app.StopAsync(Ct);
    }

    [Fact]
    public async Task MapElarion_WithoutUseElarion_Throws() {
        await using var app = WebHost();

        var act = () => app.MapElarion();

        act.Should().Throw<InvalidOperationException>().WithMessage("MapElarion needs Elarion's middleware*");
    }

    [Fact]
    public async Task MapElarion_Twice_Throws() {
        await using var app = WebHost();
        app.UseElarion();
        app.MapElarion();

        var act = () => app.MapElarion();

        act.Should().Throw<InvalidOperationException>().WithMessage("MapElarion maps the host's routes once*");
    }

    [Fact]
    public async Task AWebHostThatNeverMapsElarion_RefusesToStart() {
        await using var app = WebHost();
        app.UseElarion();

        var act = () => app.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*The host serves HTTP, and maps none of its operations: call app.MapElarion() after app.UseElarion().*");
    }

    // ADR-0161: MapElarion maps the operation wire at /rpc, unless the host mapped it already.
    [Fact]
    public async Task MapElarion_MapsTheOperationsAtRpc() {
        await using var app = WebHost(operations: true);
        app.UseElarion();
        app.MapElarion();
        await app.StartAsync(Ct);

        using var client = new HttpClient { BaseAddress = Address(app) };
        using var response = await client.PostAsync("/rpc/orders.ping",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), Ct);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("pong");
        await app.StopAsync(Ct);
    }

    [Fact]
    public async Task MapElarion_LeavesTheOperations_ToAnEarlierMapElarionOperations() {
        await using var app = WebHost(operations: true);
        app.UseElarion();
        app.MapElarionOperations("/api");
        app.MapElarion();

        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>().Select(static endpoint => endpoint.RoutePattern.RawText).ToList();

        routes.Should().Contain("/api/orders.ping").And.NotContain("/rpc/orders.ping");
    }

    [Fact]
    public async Task TheSession_StaysAnonymous_UnderTheGroupsRequireAuthorization() {
        await using var app = WebHost();
        app.UseElarion();
        app.MapElarion().RequireAuthorization();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>().ToList();

        var session = endpoints.Single(endpoint => endpoint.RoutePattern.RawText == "/session");
        session.Metadata.GetMetadata<IAllowAnonymous>().Should().NotBeNull();
        var whoami = endpoints.Single(endpoint => endpoint.RoutePattern.RawText == "/whoami");
        whoami.Metadata.GetMetadata<IAllowAnonymous>().Should().BeNull();
        whoami.Metadata.GetOrderedMetadata<IAuthorizeData>().Should().NotBeEmpty();
    }

    private static HostApplicationBuilder Builder() {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
        builder.Services.AddLogging();
        return builder;
    }

    private static IElarionBuilder Compose(
        IHostApplicationBuilder builder,
        Action<IElarionBuilder>? configure,
        Action<IElarionBuilder> compose) {
        return ElarionComposition.Compose(builder, configure, compose, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }

    // What a module's generated registration records for a handler that uses a capability.
    private static void Use(IElarionBuilder elarion, ElarionCapability capability, string handler = "PlaceOrder") {
        elarion.Services.AddSingleton(new ElarionCapabilityUse { Capability = capability, Module = "Orders", Handler = handler });
    }

    // What a module's generated registration records for an operation that takes its implicit permission.
    private static void RequirePermission(IElarionBuilder elarion) {
        elarion.Services.AddSingleton(new PermissionCatalogModule {
            Module = "Orders",
            Permissions = [new PermissionCatalogEntry { Permission = "orders.placeOrder", Resource = "orders", Verb = "placeOrder" }],
            Roles = [],
            Commands = ["orders.placeOrder"]
        });
    }

    // A web host composed like a generated one: an in-memory database, one route, and the ASP.NET package's default.
    private static WebApplication WebHost(bool operations = false) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        Compose(builder, static e => e.UseInMemory(), e => {
            if (operations) {
                // What a module with an operation on the wire records, and the bus its generated registration builds.
                Use(e, ElarionCapability.Rpc, "Ping");
                e.Services.ConfigureElarionJson(static o => o.EnableReflectionFallback = true);
                e.Services.AddSingleton(new OperationDispatcher()
                    .MapDelegate<PingCommand, PingResponse>("orders.ping",
                        static (_, _, _) => ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("pong"))),
                        OperationTransports.Rpc)
                    .Freeze());
            }

            e.Services.AddSingleton(new ElarionEndpointMap(static (endpoints, _) => {
                var group = endpoints.MapGroup(string.Empty);
                group.MapGet("/whoami", (RequestDelegate)(static context =>
                    context.Response.WriteAsync(
                        context.RequestServices.GetRequiredService<ICurrentUser>().UserId ?? "anonymous",
                        context.RequestAborted)));
                return group;
            }));
            AspNetCorePackageDefaults.Register(e);
        });
        return builder.Build();
    }

    public sealed record PingCommand;

    public sealed record PingResponse(string Value);

    private static Uri Address(WebApplication app) {
        return new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings {
            get {
                lock (_warnings) return [.. _warnings];
            }
        }

        public ILogger CreateLogger(string categoryName) {
            return new Logger(this);
        }

        public void Dispose() {
        }

        private sealed class Logger(CapturingLoggerProvider owner) : ILogger {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) {
                return true;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) {
                if (logLevel != LogLevel.Warning) return;
                lock (owner._warnings) owner._warnings.Add(formatter(state, exception));
            }
        }
    }
}
