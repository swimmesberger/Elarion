using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// Spec 0088, FR-021 and FR-022: code that serves an HTTP request and takes the handler the application resolves, in
/// place of the way in, is warned with <c>ELAUTH021</c>; code that is not request code is not.
/// </summary>
public sealed class HandlerInRequestCodeAnalyzerTests {
    private const string Preamble =
        """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Http;
        using Microsoft.AspNetCore.Mvc;
        using Microsoft.AspNetCore.Routing;
        using Microsoft.Extensions.DependencyInjection;

        namespace Sample.App {
            public sealed record Ping : ICommand;
            public sealed record Tail;
        }

        namespace Sample.App {
        """;

    public static TheoryData<string, string, string> Shapes => new() {
        {
            "a route handler delegate's parameter", "IHandlerSender",
            """
            public static class Routes {
                public static void Map(IEndpointRouteBuilder app) {
                    app.MapPost("/ping", (IHandlerSender sender, CancellationToken ct) =>
                        sender.SendAsync<Ping, string>(new Ping(), ct));
                }
            }
            """
        }, {
            "a route handler delegate's handler", "IHandler<Ping, Result<string>>",
            """
            public static class Routes {
                public static void Map(IEndpointRouteBuilder app) {
                    app.MapGet("/ping", async (IHandler<Ping, Result<string>> handler) =>
                        (await handler.HandleAsync(new Ping(), default)).IsSuccess);
                }
            }
            """
        }, {
            "a method group mapped as a route", "IStreamHandler<Tail, int>",
            """
            public static class Routes {
                public static void Map(IEndpointRouteBuilder app) {
                    app.MapGet("/tail", TailRoute);
                }

                private static string TailRoute(IStreamHandler<Tail, int> handler) => "tail";
            }
            """
        }, {
            "a controller's constructor", "IHandlerSender",
            """
            [ApiController]
            public sealed class PingController(IHandlerSender sender) : ControllerBase {
                [HttpPost("ping")]
                public async Task<IActionResult> Post(CancellationToken ct) =>
                    Ok(await sender.SendAsync<Ping, string>(new Ping(), ct));
            }
            """
        }, {
            "a controller's action", "IHandler<Ping, Result<string>>",
            """
            public sealed class PingController : ControllerBase {
                [HttpPost("ping")]
                public async Task<IActionResult> Post([FromServices] IHandler<Ping, Result<string>> handler) =>
                    Ok(await handler.HandleAsync(new Ping(), default));
            }
            """
        }, {
            "a middleware's constructor", "IHandlerSender",
            """
            public sealed class PingMiddleware(IHandlerSender sender) : IMiddleware {
                public async Task InvokeAsync(HttpContext context, RequestDelegate next) {
                    await sender.SendAsync<Ping, string>(new Ping(), context.RequestAborted);
                    await next(context);
                }
            }
            """
        }, {
            "a conventional middleware's Invoke", "IHandlerSender",
            """
            public sealed class PingMiddleware(RequestDelegate next) {
                public async Task InvokeAsync(HttpContext context, IHandlerSender sender) {
                    await sender.SendAsync<Ping, string>(new Ping(), context.RequestAborted);
                    await next(context);
                }
            }
            """
        }, {
            "a delegate route resolving from the request services", "IHandler<Ping, Result<string>>",
            """
            public static class Routes {
                public static void Map(IEndpointRouteBuilder app) {
                    app.MapPost("/ping", async (HttpContext context) => {
                        var handler = context.RequestServices.GetRequiredService<IHandler<Ping, Result<string>>>();
                        await handler.HandleAsync(new Ping(), context.RequestAborted);
                    });
                }
            }
            """
        }, {
            "an inline middleware resolving by type", "IHandlerSender",
            """
            public static class Pipeline {
                public static void Use(IApplicationBuilder app) {
                    app.Use(async (context, next) => {
                        var sender = (IHandlerSender)context.RequestServices.GetService(typeof(IHandlerSender))!;
                        await sender.SendAsync<Ping, string>(new Ping(), context.RequestAborted);
                        await next(context);
                    });
                }
            }
            """
        }, {
            "a delegate route resolving keyed handlers", "IHandler<Ping, Result<string>>",
            """
            public static class Routes {
                public static void Map(IEndpointRouteBuilder app) {
                    app.MapPost("/ping", async (HttpContext context) => {
                        foreach (var handler in context.RequestServices.GetKeyedServices<IHandler<Ping, Result<string>>>("ping"))
                            await handler.HandleAsync(new Ping(), context.RequestAborted);
                    });
                }
            }
            """
        }, {
            "an inline middleware resolving a keyed sender by type", "IHandlerSender",
            """
            public static class Pipeline {
                public static void Use(IApplicationBuilder app) {
                    app.Use(async (context, next) => {
                        var sender = (IHandlerSender)context.RequestServices.GetRequiredKeyedService(typeof(IHandlerSender), "ping");
                        await sender.SendAsync<Ping, string>(new Ping(), context.RequestAborted);
                        await next(context);
                    });
                }
            }
            """
        }
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task Spec0088_FR021_RequestCode_ThatTakesTheHandler_IsWarned(string shape, string type, string code) {
        var diagnostics = await AnalyzeAsync(code);

        var diagnostic = diagnostics.Should().ContainSingle(shape).Which;
        diagnostic.Id.Should().Be("ELAUTH021");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should()
            .Contain(type, shape).And.Contain("IOperationSender").And.Contain("IOperation<,>")
            .And.Contain("IStreamOperation<,>").And.Contain("suppress ELAUTH021");
    }

    public static TheoryData<string, string> NotRequestCode => new() {
        {
            "a handler",
            """
            public sealed class Relay(IHandlerSender sender, IHttpContextAccessor http) : IHandler<Ping, Result<string>> {
                public ValueTask<Result<string>> HandleAsync(Ping request, CancellationToken ct) =>
                    http.HttpContext!.RequestServices.GetRequiredService<IHandlerSender>().SendAsync<Ping, string>(request, ct);
            }
            """
        }, {
            "a job",
            """
            [Elarion.Abstractions.Jobs.Job("pings.send")]
            public sealed class SendPings(IHandlerSender sender, IHttpContextAccessor http) : IHandler<Ping, Result<string>> {
                public ValueTask<Result<string>> HandleAsync(Ping request, CancellationToken ct) =>
                    http.HttpContext!.RequestServices.GetRequiredService<IHandlerSender>().SendAsync<Ping, string>(request, ct);
            }
            """
        }, {
            "an event consumer",
            """
            public sealed record Pinged : Elarion.Abstractions.Messaging.IDomainEvent;

            [Elarion.Abstractions.Service]
            public sealed class OnPinged(IHttpContextAccessor http) {
                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public Task Handle(Pinged e, CancellationToken ct) =>
                    http.HttpContext!.RequestServices.GetRequiredService<IHandlerSender>().SendAsync<Ping, string>(new Ping(), ct).AsTask();
            }
            """
        }, {
            "an actor",
            """
            [Elarion.Actors.Actor]
            public sealed class Pinger(IHttpContextAccessor http) {
                public Task Run() =>
                    http.HttpContext!.RequestServices.GetRequiredService<IHandlerSender>().SendAsync<Ping, string>(new Ping(), default).AsTask();
            }
            """
        }, {
            "a hosted service",
            """
            public sealed class Pinging(IHandlerSender sender, IHttpContextAccessor http)
                : Microsoft.Extensions.Hosting.BackgroundService {
                protected override Task ExecuteAsync(CancellationToken ct) =>
                    http.HttpContext!.RequestServices.GetRequiredService<IHandlerSender>().SendAsync<Ping, string>(new Ping(), ct).AsTask();
            }
            """
        }, {
            "a seed",
            """
            public sealed class SeedPings(IHttpContextAccessor http) : Elarion.Migrations.ISeedData {
                public string Description => "pings";

                public Task SeedAsync(IServiceProvider services, CancellationToken ct) =>
                    http.HttpContext!.RequestServices.GetRequiredService<IHandlerSender>().SendAsync<Ping, string>(new Ping(), ct).AsTask();
            }
            """
        }, {
            "a route that resolves the way in",
            """
            public static class Routes {
                public static void Map(IEndpointRouteBuilder app) {
                    app.MapPost("/ping", (IOperationSender sender, CancellationToken ct) =>
                        sender.SendAsync<Ping, string>(new Ping(), ct));
                    app.MapGet("/ping", async (HttpContext context) =>
                        await context.RequestServices.GetRequiredService<IOperation<Ping, Result<string>>>()
                            .HandleAsync(new Ping(), context.RequestAborted));
                }
            }
            """
        }, {
            "a service the request code calls, which the analyzer does not follow",
            """
            public sealed class Pings(IHandlerSender sender) {
                public ValueTask<Result<string>> SendAsync(CancellationToken ct) => sender.SendAsync<Ping, string>(new Ping(), ct);
            }
            """
        }
    };

    [Theory]
    [MemberData(nameof(NotRequestCode))]
    public async Task Spec0088_FR022_CodeThatIsNoRequestCode_AndRequestCodeThatResolvesTheWayIn_IsNotWarned(
        string kind, string code) {
        var diagnostics = await AnalyzeAsync(code);

        diagnostics.Should().BeEmpty(kind);
    }

    [Fact]
    public async Task Spec0088_FR021_AProviderStoredFromTheRequestServices_IsNotFollowed() {
        var diagnostics = await AnalyzeAsync("""
                                             public static class Routes {
                                                 public static void Map(IEndpointRouteBuilder app) {
                                                     app.MapPost("/ping", async (HttpContext context) => {
                                                         var services = context.RequestServices;
                                                         await services.GetRequiredService<IHandlerSender>()
                                                             .SendAsync<Ping, string>(new Ping(), context.RequestAborted);
                                                     });
                                                 }
                                             }
                                             """);

        diagnostics.Should().BeEmpty("the analyzer sees a resolution on HttpContext.RequestServices itself only");
    }

    [Fact]
    public async Task Spec0088_FR021_TheWarning_IsSuppressedWithAReason() {
        var diagnostics = await AnalyzeAsync("""
                                             public static class Routes {
                                                 public static void Map(IEndpointRouteBuilder app) {
                                             #pragma warning disable ELAUTH021 // a health probe the application answers itself
                                                     app.MapGet("/health", (IHandlerSender sender, CancellationToken ct) =>
                                                         sender.SendAsync<Ping, string>(new Ping(), ct));
                                             #pragma warning restore ELAUTH021
                                                 }
                                             }
                                             """);

        diagnostics.Should().BeEmpty();
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string code) {
        var source = Preamble + "\n" + code + "\n}\n";
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "HandlerInRequestCodeAnalyzerTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: TestContext.Current.CancellationToken)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(static path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        return await compilation.WithAnalyzers([new HandlerInRequestCodeAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }
}
