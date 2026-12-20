using System.Globalization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

public sealed class HandlerRegistrationGeneratorTests {
    [Fact]
    public void GenerateRegistration_DecoratorsOutsideEveryModule_WrapEveryHandlerOfTheAssembly() {
        var source = CreateSource(DefaultDecorators, "", "");

        var generated = GenerateHandlerRegistrationSource(source);

        generated.Should().Contain("new global::Sample.Decorators.UnitOfWorkDecorator<");
        generated.Should().Contain("new global::Sample.Decorators.DbConstraintDecorator<");
        generated.Should().Contain("new global::Sample.Decorators.RequestCheckDecorator<");
        generated.Should().Contain("new global::Sample.Decorators.RequestLogDecorator<");
    }

    [Fact]
    public void GenerateRegistration_ADecoratorInAModule_WrapsOnlyThatModulesHandlers() {
        var source = CreateSource(
            """
            namespace Sample.Modules.Sales.Pipeline {
                [Elarion.Abstractions.Pipeline.HandlerDecorator(Elarion.Abstractions.Pipeline.PipelineSlot.Outer)]
                public sealed class SalesOnlyDecorator<TRequest, TResponse>(Elarion.Abstractions.IHandler<TRequest, TResponse> inner)
                    : Elarion.Abstractions.IHandler<TRequest, TResponse> {
                    public System.Threading.Tasks.ValueTask<TResponse> HandleAsync(TRequest request, System.Threading.CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }
            }

            namespace Sample.Modules.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static partial class BillingModule;

                [Elarion.Abstractions.Pipeline.HandlerDecorator(Elarion.Abstractions.Pipeline.PipelineSlot.Outer)]
                public sealed class BillingOnlyDecorator<TRequest, TResponse>(Elarion.Abstractions.IHandler<TRequest, TResponse> inner)
                    : Elarion.Abstractions.IHandler<TRequest, TResponse> {
                    public System.Threading.Tasks.ValueTask<TResponse> HandleAsync(TRequest request, System.Threading.CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }
            }
            """,
            "",
            "");

        var generated = GenerateHandlerRegistrationSource(source);

        // The Sales decorator is in the Sales module's namespace, so it wraps the Sales handler; the Billing one does not.
        generated.Should().Contain("new global::Sample.Modules.Sales.Pipeline.SalesOnlyDecorator<");
        generated.Should().NotContain("BillingOnlyDecorator");
    }

    [Fact]
    public void GenerateRegistration_Slots_PlaceTheDecoratorsBetweenTheStages_ByOrderWithinASlot() {
        var source = CreateSource(
            DefaultDecorators,
            "",
            """
            [Elarion.Abstractions.Resilience.Resilient("invoice-email")]
            [Elarion.Abstractions.Caching.CacheInvalidate("sample:sales")]
            """);

        var generated = GenerateHandlerRegistrationSource(source);

        // Emitted innermost first (ADR-0146): Inner (by order, the higher order innermost), resilience, cache
        // invalidation, Admitted, Outer, after-commit, observability.
        string[] innermostFirst = [
            "new global::Sample.Decorators.DbConstraintDecorator<",
            "new global::Sample.Decorators.UnitOfWorkDecorator<",
            "new global::Elarion.Pipeline.ResilienceDecorator<",
            "new global::Elarion.Pipeline.CacheInvalidationDecorator<",
            "new global::Sample.Decorators.RequestCheckDecorator<",
            "new global::Sample.Decorators.RequestLogDecorator<",
            "new global::Elarion.Pipeline.AfterCommitDecorator<",
            "new global::Elarion.Pipeline.ObservabilityDecorator<"
        ];
        var positions = innermostFirst.Select(text => generated.IndexOf(text, StringComparison.Ordinal)).ToList();
        positions.Should().NotContain(-1);
        positions.Should().BeInAscendingOrder();
    }

    [Fact]
    public void GenerateRegistration_Default_EmitsObservabilityDecoratorOutermost() {
        var source = CreateSource(DefaultDecorators, "", "");

        var generated = GenerateHandlerRegistrationSource(source);

        generated.Should().Contain("ObservabilityDecorator");
        // Outermost: emitted last, after every other decorator wraps the handler.
        generated.IndexOf("UnitOfWorkDecorator", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("ObservabilityDecorator", StringComparison.Ordinal));
    }

    [Fact]
    public void GenerateRegistration_Default_AttachesAfterCommitOutsideTheTransaction_InsideObservability() {
        var source = CreateSource(DefaultDecorators, "", "");

        var generated = GenerateHandlerRegistrationSource(source);

        // Conditional on IAfterCommit being registered, and outside every unit-of-work owner (ADR-0123).
        generated.Should().Contain("sp.GetService<global::Elarion.Pipeline.AfterCommitWork>() is { } __afterCommit");
        generated.Should().Contain(
            "PipelineStep(typeof(global::Elarion.Pipeline.AfterCommitDecorator<,>), true)");
        generated.IndexOf("UnitOfWorkDecorator", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("AfterCommitDecorator", StringComparison.Ordinal));
        generated.IndexOf("AfterCommitDecorator", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("ObservabilityDecorator", StringComparison.Ordinal));
    }

    [Fact]
    public void GenerateRegistration_Default_RunsTheHandlerAsItsModuleCode_AroundEveryStage_WhenTheHostTracksIt() {
        var source = CreateSource(DefaultDecorators, "", "");

        var generated = GenerateHandlerRegistrationSource(source);

        // Conditional on the host enforcing module boundaries (ADR-0172), and around the unit of work, so the transaction
        // a handler begins takes on its module's role; inside observability.
        generated.Should().Contain(
            "if (sp.GetService<global::Elarion.Abstractions.Modules.ModuleCodeTracking>() is not null)");
        generated.Should().Contain("PipelineStep(typeof(global::Elarion.Pipeline.ModuleCodeDecorator<,>), true)");
        generated.IndexOf("AfterCommitDecorator<", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("ModuleCodeDecorator<", StringComparison.Ordinal));
        generated.IndexOf("ModuleCodeDecorator<", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("new global::Elarion.Pipeline.ObservabilityDecorator<", StringComparison.Ordinal));
    }

    [Fact]
    public void GenerateRegistration_HandlerTelemetryNoneOnHandler_SkipsObservabilityDecorator() {
        var source = CreateSource(
            DefaultDecorators,
            "",
            "[Elarion.Abstractions.HandlerTelemetry(Elarion.Abstractions.HandlerTelemetryMode.None)]");

        var generated = GenerateHandlerRegistrationSource(source);

        generated.Should().NotContain("ObservabilityDecorator");
        // The rest of the pipeline is untouched: opting down telemetry never drops functional decorators.
        generated.Should().Contain("UnitOfWorkDecorator");
    }

    [Fact]
    public void GenerateRegistration_HandlerTelemetryNoneOnModule_SkipsObservabilityForOwnedHandlers() {
        var source = CreateSource(
            DefaultDecorators,
            "[Elarion.Abstractions.HandlerTelemetry(Elarion.Abstractions.HandlerTelemetryMode.None)]",
            "");

        var generated = GenerateHandlerRegistrationSource(source);

        generated.Should().NotContain("ObservabilityDecorator");
    }

    [Fact]
    public void GenerateRegistration_HandlerTelemetryNoneOnAssembly_SkipsObservabilityEverywhere() {
        var source = CreateSource(
            """
            [assembly: Elarion.Abstractions.HandlerTelemetry(Elarion.Abstractions.HandlerTelemetryMode.None)]
            """ + DefaultDecorators,
            "",
            "");

        var generated = GenerateHandlerRegistrationSource(source);

        generated.Should().NotContain("ObservabilityDecorator");
    }

    [Fact]
    public void GenerateRegistration_HandlerTelemetryFullOnHandler_OverridesModuleNone() {
        var source = CreateSource(
            DefaultDecorators,
            "[Elarion.Abstractions.HandlerTelemetry(Elarion.Abstractions.HandlerTelemetryMode.None)]",
            "[Elarion.Abstractions.HandlerTelemetry(Elarion.Abstractions.HandlerTelemetryMode.Full)]");

        var generated = GenerateHandlerRegistrationSource(source);

        generated.Should().Contain("ObservabilityDecorator");
    }

    private const string SingletonHandlerSourcePrologue =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;


        namespace Sample.App {
            [AppModule("App")]
            public static class AppModule { }

            public sealed record PingCommand(int Id);
            public sealed record PingResponse(string Name);
        """;

    private static GeneratorDriverRunResult RunSingletonSource(string handlerAndServices) {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            SingletonHandlerSourcePrologue + handlerAndServices + "\n}",
            new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = CSharpCompilation.Create(
            "SingletonHandlerTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator());
        return driver.RunGenerators(compilation).GetRunResult();
    }

    [Fact]
    public void GenerateRegistration_SingletonScope_RegistersSingletonWithEnrichmentFreeObservability() {
        var result = RunSingletonSource(
            """
                [Operation, HandlerScope(ServiceScope.Singleton)]
                [Elarion.Abstractions.Authorization.AllowAnonymous]
                public sealed class Ping(TimeProvider clock) : IHandler<PingCommand, Result<PingResponse>> {
                    public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse(clock.GetUtcNow().ToString())));
                }
            """);

        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var generated = GetGeneratedSource(result, "Sample_App_Ping.g.cs");
        generated.Should().Contain("ServiceLifetime.Singleton");
        // The chain is built once from the root provider: scoped enrichers are definitionally unavailable, so
        // the observability decorator is emitted enrichment-free (span + metric survive).
        generated.Should().Contain("Array.Empty<global::Elarion.Abstractions.Diagnostics.IHandlerContextEnricher>()");
        generated.Should().NotContain("GetServices<global::Elarion.Abstractions.Diagnostics.IHandlerContextEnricher>");
        // A root-built chain cannot hold the scoped after-commit queue.
        generated.Should().NotContain("AfterCommitDecorator");
    }

    [Fact]
    public void GenerateRegistration_SingletonScope_ScopedServiceDependency_ReportsElsg011() {
        var result = RunSingletonSource(
            """
                public interface IPricingService { }

                [Service(typeof(IPricingService))]
                public sealed class PricingService : IPricingService { }

                [Operation, HandlerScope(ServiceScope.Singleton)]
                [Elarion.Abstractions.Authorization.AllowAnonymous]
                public sealed class Ping(IPricingService pricing) : IHandler<PingCommand, Result<PingResponse>> {
                    public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("x")));
                }
            """);

        result.Diagnostics.Any(d => d.Id == "ELSG011" && d.Severity == DiagnosticSeverity.Error).Should().BeTrue();
    }

    [Fact]
    public void GenerateRegistration_SingletonScope_UnverifiableDependency_ReportsElsg012() {
        var result = RunSingletonSource(
            """
                public interface IMysteryService { }

                [Operation, HandlerScope(ServiceScope.Singleton)]
                [Elarion.Abstractions.Authorization.AllowAnonymous]
                public sealed class Ping(IMysteryService mystery) : IHandler<PingCommand, Result<PingResponse>> {
                    public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("x")));
                }
            """);

        result.Diagnostics.Any(d => d.Id == "ELSG012" && d.Severity == DiagnosticSeverity.Error).Should().BeTrue();
    }

    [Fact]
    public void GenerateRegistration_SingletonScope_ScopedPipelineFeature_ReportsElsg013() {
        var result = RunSingletonSource(
            """
                [Operation, HandlerScope(ServiceScope.Singleton)]
                [Elarion.Abstractions.Authorization.AllowAnonymous]
                [Elarion.Abstractions.Caching.Cacheable("sample:ping")]
                public sealed class Ping : IHandler<PingCommand, Result<PingResponse>> {
                    public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("x")));
                }
            """);

        result.Diagnostics.Any(d => d.Id == "ELSG013" && d.Severity == DiagnosticSeverity.Error).Should().BeTrue();
    }

    [Fact]
    public void GenerateRegistration_SingletonScope_SingletonServiceDependency_IsAccepted() {
        var result = RunSingletonSource(
            """
                public interface IPricingService { }

                [Service(typeof(IPricingService), Scope = ServiceScope.Singleton)]
                public sealed class PricingService : IPricingService { }

                [Operation, HandlerScope(ServiceScope.Singleton)]
                [Elarion.Abstractions.Authorization.AllowAnonymous]
                public sealed class Ping(IPricingService pricing, TimeProvider clock)
                    : IHandler<PingCommand, Result<PingResponse>> {
                    public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("x")));
                }
            """);

        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        GetGeneratedSource(result, "Sample_App_Ping.g.cs").Should().Contain("ServiceLifetime.Singleton");
    }

    [Fact]
    public void GenerateRegistration_HandlerScopeWithoutOperation_RegistersThatLifetime() {
        var result = RunSingletonSource(
            """
                [HandlerScope(ServiceScope.Singleton)]
                [Elarion.Abstractions.Authorization.AllowAnonymous]
                public sealed class Ping(TimeProvider clock) : IHandler<PingCommand, Result<PingResponse>> {
                    public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse(clock.GetUtcNow().ToString())));
                }
            """);

        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var generated = GetGeneratedSource(result, "Sample_App_Ping.g.cs");
        generated.Should().Contain("ServiceLifetime.Singleton");
    }

    [Fact]
    public void GenerateRegistration_NoHandlerScope_RegistersScoped() {
        var result = RunSingletonSource(
            """
                [Elarion.Abstractions.Authorization.AllowAnonymous]
                public sealed class Ping(TimeProvider clock) : IHandler<PingCommand, Result<PingResponse>> {
                    public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse(clock.GetUtcNow().ToString())));
                }
            """);

        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var generated = GetGeneratedSource(result, "Sample_App_Ping.g.cs");
        generated.Should().Contain("ServiceLifetime.Scoped");
        generated.Should().NotContain("ServiceLifetime.Singleton");
    }

    [Theory]
    [InlineData("""
                public interface IPricingService { }

                [Service(typeof(IPricingService))]
                public sealed class PricingService : IPricingService { }

                [HandlerScope(ServiceScope.Singleton)]
                [Elarion.Abstractions.Authorization.AllowAnonymous]
                public sealed class Ping(IPricingService pricing) : IHandler<PingCommand, Result<PingResponse>> {
                    public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("x")));
                }
                """, "ELSG011")]
    [InlineData("""
                public interface IMysteryService { }

                [HandlerScope(ServiceScope.Singleton)]
                [Elarion.Abstractions.Authorization.AllowAnonymous]
                public sealed class Ping(IMysteryService mystery) : IHandler<PingCommand, Result<PingResponse>> {
                    public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("x")));
                }
                """, "ELSG012")]
    [InlineData("""
                [HandlerScope(ServiceScope.Singleton)]
                [Elarion.Abstractions.Authorization.AllowAnonymous]
                [Elarion.Abstractions.Caching.Cacheable("sample:ping")]
                public sealed class Ping : IHandler<PingCommand, Result<PingResponse>> {
                    public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("x")));
                }
                """, "ELSG013")]
    public void GenerateRegistration_HandlerScopeWithoutOperation_IsChecked(string handlerAndServices, string id) {
        var result = RunSingletonSource(handlerAndServices);

        var diagnostic = result.Diagnostics.Should().ContainSingle(d => d.Id == id).Subject;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("[HandlerScope(ServiceScope.Singleton)]");
    }

    [Fact]
    public void OperationAttribute_HasNoScope() {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            SingletonHandlerSourcePrologue
            + """
                  [Operation(Scope = ServiceScope.Singleton)]
                  [Elarion.Abstractions.Authorization.AllowAnonymous]
                  public sealed class Ping : IHandler<PingCommand, Result<PingResponse>> {
                      public ValueTask<Result<PingResponse>> HandleAsync(PingCommand request, CancellationToken ct) =>
                          ValueTask.FromResult(Result<PingResponse>.Success(new PingResponse("x")));
                  }
              }
              """,
            new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create(
            "OperationWithoutScope",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        typeof(OperationAttribute).GetProperty("Scope").Should().BeNull();
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().ContainSingle(diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture).Contains("Scope"));
    }

    [Fact]
    public void GenerateRegistration_OnWhenReferenced_EmitsModuleAggregator() {
        var source = CreateSource(
            DefaultDecorators,
            "",
            "");

        var result = GenerateHandlerRegistrationRunResult(source);
        var generated = GetGeneratedSource(result, "SalesHandlerExtensions.g.cs");

        generated.Should().Contain("public static IServiceCollection AddSalesHandlers(");
        generated.Should()
            .Contain("Sample.Modules.Sales.Handlers.CreateOrderRegistration.AddCreateOrder(services);");
    }

    [Fact]
    public void GenerateRegistration_CacheableHandler_EmitsCacheDecoratorAndPolicy() {
        var source = CreateSource(
            DefaultDecorators,
            "",
            """
            [Elarion.Abstractions.Caching.Cacheable(
                "sample:sales",
                DurationSeconds = 120,
                Scope = Elarion.Abstractions.Caching.HandlerCacheScope.Global)]
            """);

        var generated = GenerateHandlerRegistrationSource(source);

        generated.Should().Contain("CacheDecorator");
        generated.Should().Contain("CreateOrderCachePolicy");
        generated.Should().Contain("TimeSpan.FromSeconds(120)");
        generated.Should().Contain("\"sample:sales\"");
        generated.Should().Contain("HandlerCacheKey.Part(\"CustomerId\", request.CustomerId)");
        // The cache is a stage inside the Inner slot (ADR-0146).
        generated.IndexOf("new global::Elarion.Pipeline.CacheDecorator<", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("UnitOfWorkDecorator", StringComparison.Ordinal));
    }

    [Fact]
    public void GenerateRegistration_CacheInvalidatingHandler_EmitsInvalidationDecoratorOutermost() {
        var source = CreateSource(
            DefaultDecorators,
            "",
            """
            [Elarion.Abstractions.Caching.CacheInvalidate(
                "sample:sales",
                Scope = Elarion.Abstractions.Caching.HandlerCacheScope.Global)]
            """);

        var generated = GenerateHandlerRegistrationSource(source);

        generated.Should().Contain("CacheInvalidationDecorator");
        generated.Should().Contain("CreateOrderCacheInvalidationPolicy");
        generated.Should().Contain("\"sample:sales\"");
        generated.IndexOf("UnitOfWorkDecorator", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("CacheInvalidationDecorator", StringComparison.Ordinal));
    }

    [Fact]
    public void GenerateRegistration_ResilientHandler_EmitsResilienceDecoratorOutsidePipeline() {
        var source = CreateSource(
            DefaultDecorators,
            "",
            """[Elarion.Abstractions.Resilience.Resilient("invoice-email")]""");

        var generated = GenerateHandlerRegistrationSource(source);

        generated.Should().Contain("ResilienceDecorator");
        generated.Should().NotContain("AddElarionResilience");
        generated.Should().Contain("IResiliencePipelineRunner");
        generated.Should().Contain("ResiliencePolicyReference { Name = \"invoice-email\" }");
        generated.IndexOf("UnitOfWorkDecorator", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("ResilienceDecorator", StringComparison.Ordinal));
    }

    [Fact]
    public void GenerateRegistration_AnyHandler_EmitsObservabilityDecoratorOutermost() {
        var source = CreateSource(
            DefaultDecorators,
            "",
            "");

        var generated = GenerateHandlerRegistrationSource(source);

        // The observability decorator (tracing + context enrichment, ADR-0059) is applied unconditionally to
        // every handler, with no opt-in attribute.
        generated.Should().Contain("global::Elarion.Pipeline.ObservabilityDecorator<");
        generated.Should().Contain("\"CreateOrder\"");
        // It is emitted last so its span parents the pipeline decorators.
        generated.IndexOf("UnitOfWorkDecorator", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("ObservabilityDecorator", StringComparison.Ordinal));
    }

    [Fact]
    public void GenerateRegistration_HandlerWithoutPipeline_StillEmitsObservabilityDecorator() {
        var source = CreateSource(
            "",
            "",
            "");

        var generated = GenerateHandlerRegistrationSource(source);

        // Default-on: the observability decorator wraps the handler even when no other decorator applies.
        generated.Should().Contain("global::Elarion.Pipeline.ObservabilityDecorator<");
        generated.Should().NotContain("UnitOfWorkDecorator");
        generated.Should().NotContain("RequestCheckDecorator");
    }

    [Fact]
    public void GenerateRegistration_AnyHandler_EmitsObservabilityDecoratorWithEnrichersAndLogger() {
        var source = CreateSource(
            "",
            "",
            "");

        var generated = GenerateHandlerRegistrationSource(source);

        // The merged observability decorator carries the context-enrichment inputs (the built-in user-context
        // enricher plus any host IHandlerContextEnricher, on by default) and the logger factory — both
        // soft-resolved so a bare host never fails resolution.
        generated.Should().Contain("global::Elarion.Pipeline.ObservabilityDecorator<");
        generated.Should()
            .Contain("sp.GetServices<global::Elarion.Abstractions.Diagnostics.IHandlerContextEnricher>()");
        generated.Should().Contain("sp.GetService<global::Microsoft.Extensions.Logging.ILoggerFactory>()");
    }

    [Fact]
    public void GenerateRegistration_ConstrainedDecorator_AppliesOnlyToMatchingRequestKind() {
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Elarion.Abstractions.Pipeline;


            namespace Sample.App {
                [AppModule("App")]
                public static class AppModule { }

                [HandlerDecorator(PipelineSlot.Outer)]
                public sealed class CommandOnlyDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                    : IHandler<TRequest, TResponse>
                    where TRequest : ICommand {
                    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }

                public sealed record DoThingCommand(int Id) : ICommand;
                public sealed record DoThingResponse(string Name);

                public sealed class DoThing : IHandler<DoThingCommand, Result<DoThingResponse>> {
                    public ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                }

                public sealed record ReadThingQuery(int Id) : IQuery;
                public sealed record ReadThingResponse(string Name);

                public sealed class ReadThing : IHandler<ReadThingQuery, Result<ReadThingResponse>> {
                    public ValueTask<Result<ReadThingResponse>> HandleAsync(ReadThingQuery request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<ReadThingResponse>.Success(new ReadThingResponse("x")));
                }
            }
            """;

        var result = GenerateHandlerRegistrationRunResult(source);
        var doThing = GetGeneratedSource(result, "Sample_App_DoThing.g.cs");
        var readThing = GetGeneratedSource(result, "Sample_App_ReadThing.g.cs");

        // The `where TRequest : ICommand` decorator wraps the command handler but is filtered out of the query handler.
        doThing.Should().Contain("global::Sample.App.CommandOnlyDecorator<");
        readThing.Should().NotContain("CommandOnlyDecorator");
    }

    [Fact]
    public void GenerateRegistration_DecoratorWithHandlerMetadata_InjectsConcreteHandlerTypeRegardlessOfPosition() {
        const string source =
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Elarion.Abstractions.Pipeline;


            namespace Sample.App {
                [AppModule("App")]
                public static class AppModule { }

                // Reads the handler's attributes through HandlerMetadata, so it sees the concrete handler at
                // ANY position. Here it is the OUTERMOST decorator (lowest order in its slot) — the inner.GetType()
                // approach would fail open from this position because `inner` is the next decorator, not the handler.
                [HandlerDecorator(PipelineSlot.Outer)]
                public sealed class AuthorizationDecorator<TRequest, TResponse>(
                    IHandler<TRequest, TResponse> inner,
                    HandlerMetadata metadata)
                    : IHandler<TRequest, TResponse> {
                    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }

                [HandlerDecorator(PipelineSlot.Outer, Order = 1)]
                public sealed class PlainDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                    : IHandler<TRequest, TResponse> {
                    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }

                public sealed record DoThingCommand(int Id) : ICommand;
                public sealed record DoThingResponse(string Name);
                public sealed class DoThing : IHandler<DoThingCommand, Result<DoThingResponse>> {
                    public ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                }
            }
            """;

        var result = GenerateHandlerRegistrationRunResult(source);
        var generated = GetGeneratedSource(result, "Sample_App_DoThing.g.cs");

        // The generator supplies a metadata singleton built from the CONCRETE handler type...
        generated.Should().Contain(
            "private static readonly global::Elarion.Abstractions.Pipeline.HandlerMetadata __handlerMetadata =");
        generated.Should().Contain(
            "new(typeof(global::Sample.App.DoThing), typeof(global::Sample.App.DoThingCommand), "
            + "typeof(global::Elarion.Abstractions.Result<global::Sample.App.DoThingResponse>),");
        // ...plus a late-bound accessor onto the resolved-pipeline cache.
        generated.Should().Contain(
            "static () => __pipeline ?? global::System.Array.Empty<global::Elarion.Abstractions.Pipeline.PipelineStep>());");
        // ...and passes it to the (outermost) decorator instead of resolving it from DI.
        generated.Should().Contain("global::Sample.App.AuthorizationDecorator<");
        generated.Should().Contain("(handler, __handlerMetadata)");
        generated.Should().NotContain("GetRequiredService<global::Elarion.Abstractions.Pipeline.HandlerMetadata>");

        // The emitted registration is valid C#: compile the source plus this handler's generated tree and
        // assert no errors — this proves the HandlerMetadata type, field, and constructor usage are correct.
        // (Only this tree is compiled; the cross-generator module-services partial skeleton is emitted by
        // ModuleDefaultServicesGenerator, which does not run in this isolated single-generator test.)
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var full = CSharpCompilation.Create(
            "HandlerMetadataCompile",
            [
                CSharpSyntaxTree.ParseText(source, parseOptions,
                    cancellationToken: TestContext.Current.CancellationToken),
                CSharpSyntaxTree.ParseText(generated, parseOptions,
                    cancellationToken: TestContext.Current.CancellationToken)
            ],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        full.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void GenerateRegistration_ResponseConstrainedDecorator_AttachesOnlyToResultReturningHandlers() {
        const string source =
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Elarion.Abstractions.Pipeline;


            namespace Sample.App {
                [AppModule("App")]
                public static class AppModule { }

                // The self-referential `where TResponse : IResultFailureFactory<TResponse>` constraint scopes the
                // decorator to Result-returning handlers and lets it build a failure via static TResponse.Failure.
                [HandlerDecorator(PipelineSlot.Outer)]
                public sealed class FailureMappingDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                    : IHandler<TRequest, TResponse>
                    where TResponse : IResultFailureFactory<TResponse> {
                    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }

                public sealed record DoThingCommand(int Id) : ICommand;
                public sealed record DoThingResponse(string Name);
                public sealed class DoThing : IHandler<DoThingCommand, Result<DoThingResponse>> {
                    public ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                }

                // Returns a bare (non-Result) response, so the constraint must elide the decorator.
                public sealed record PlainQuery(int Id) : IQuery;
                public sealed record PlainResponse(string Name);
                public sealed class Plain : IHandler<PlainQuery, PlainResponse> {
                    public ValueTask<PlainResponse> HandleAsync(PlainQuery request, CancellationToken ct) =>
                        ValueTask.FromResult(new PlainResponse("x"));
                }
            }
            """;

        var result = GenerateHandlerRegistrationRunResult(source);
        var doThing = GetGeneratedSource(result, "Sample_App_DoThing.g.cs");
        var plain = GetGeneratedSource(result, "Sample_App_Plain.g.cs");

        // Attaches to the Result-returning handler (Result<T> implements IResultFailureFactory<Result<T>>)...
        doThing.Should().Contain("global::Sample.App.FailureMappingDecorator<");
        // ...and is filtered out of the handler whose response does not implement the interface.
        plain.Should().NotContain("FailureMappingDecorator");
    }

    [Fact]
    public void GenerateRegistration_AppliesToPredicate_EmitsCachedRuntimeConditional() {
        const string source =
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Messaging;
            using Elarion.Abstractions.Modules;
            using Elarion.Abstractions.Pipeline;


            namespace Sample.App {
                [AppModule("App")]
                public static class AppModule { }

                // Attaches to commands and integration-event handlers, but not queries — a union no `where` can state.
                [HandlerDecorator(PipelineSlot.Outer)]
                public sealed class TxDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                    : IHandler<TRequest, TResponse> {
                    public static bool AppliesTo(HandlerMetadata handler) =>
                        handler.RequestType.IsAssignableTo(typeof(ICommand)) ||
                        handler.RequestType.IsAssignableTo(typeof(IIntegrationEvent));
                    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }

                public sealed record DoThingCommand(int Id) : ICommand;
                public sealed record DoThingResponse(string Name);
                public sealed class DoThing : IHandler<DoThingCommand, Result<DoThingResponse>> {
                    public ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                }

                public sealed record ReadThingQuery(int Id) : IQuery;
                public sealed class ReadThing : IHandler<ReadThingQuery, Result<DoThingResponse>> {
                    public ValueTask<Result<DoThingResponse>> HandleAsync(ReadThingQuery request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                }

                public sealed record SomethingHappened(int Id) : IIntegrationEvent;
                public sealed class OnSomething : IHandler<SomethingHappened, Result<DoThingResponse>> {
                    public ValueTask<Result<DoThingResponse>> HandleAsync(SomethingHappened request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                }
            }
            """;

        var result = GenerateHandlerRegistrationRunResult(source);
        var doThing = GetGeneratedSource(result, "Sample_App_DoThing.g.cs");
        var readThing = GetGeneratedSource(result, "Sample_App_ReadThing.g.cs");

        // The predicate is called once (cached) per closed handler type with that handler's metadata (which carries
        // the request type), so each handler's predicate sees its own request type...
        doThing.Should().Contain("private static readonly bool __pipelineApplies0");
        doThing.Should().Contain(".AppliesTo(__handlerMetadata)");
        readThing.Should().Contain(".AppliesTo(__handlerMetadata)");
        doThing.Should().Contain("new(typeof(global::Sample.App.DoThing), typeof(global::Sample.App.DoThingCommand),");
        readThing.Should()
            .Contain("new(typeof(global::Sample.App.ReadThing), typeof(global::Sample.App.ReadThingQuery),");
        // ...and the decorator is wrapped in a runtime conditional in every in-scope handler (attachment is decided at run time).
        doThing.Should().Contain("if (__pipelineApplies0)");
        readThing.Should().Contain("if (__pipelineApplies0)");
        doThing.Should().Contain("new global::Sample.App.TxDecorator<");
    }

    [Fact]
    public void GenerateRegistration_NonPublicAppliesTo_ReportsDiagnostic() {
        const string source =
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Elarion.Abstractions.Pipeline;


            namespace Sample.App {
                [AppModule("App")]
                public static class AppModule { }

                [HandlerDecorator(PipelineSlot.Outer)]
                public sealed class BadDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                    : IHandler<TRequest, TResponse> {
                    // Not public: the generated registration cannot call it -> ELPIPE001.
                    private static bool AppliesTo(HandlerMetadata handler) => true;
                    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }

                public sealed record DoThingCommand(int Id) : ICommand;
                public sealed record DoThingResponse(string Name);
                public sealed class DoThing : IHandler<DoThingCommand, Result<DoThingResponse>> {
                    public ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                }
            }
            """;

        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create(
            "AppliesToDiagnostic",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator());
        var result = driver.RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult();

        result.Diagnostics.Any(d => d.Id == "ELPIPE001" && d.Severity == DiagnosticSeverity.Error)
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateRegistration_LegacyAppliesToTypeSignature_ReportsDiagnostic() {
        // The older `AppliesTo(System.Type request)` form is no longer supported — there is one predicate
        // signature. It must fail loudly (ELPIPE002) rather than be silently ignored (which would attach the
        // decorator unconditionally).
        const string source =
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Elarion.Abstractions.Pipeline;


            namespace Sample.App {
                [AppModule("App")]
                public static class AppModule { }

                [HandlerDecorator(PipelineSlot.Outer)]
                public sealed class LegacyDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                    : IHandler<TRequest, TResponse> {
                    public static bool AppliesTo(Type request) => true;
                    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }

                public sealed record DoThingCommand(int Id) : ICommand;
                public sealed record DoThingResponse(string Name);
                public sealed class DoThing : IHandler<DoThingCommand, Result<DoThingResponse>> {
                    public ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                }
            }
            """;

        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create(
            "LegacyAppliesToDiagnostic",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator());
        var result = driver.RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult();

        result.Diagnostics.Any(d => d.Id == "ELPIPE002" && d.Severity == DiagnosticSeverity.Error)
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateRegistration_IHandlerOfT_RegistersResultUnitInterfaceWithObservability() {
        // The IHandler<T> sugar inherits IHandler<T, Result<Unit>> via a default interface method,
        // so the generator discovers and registers it as the two-arg interface with no special-casing.
        var source = """
                     namespace Sample.Modules.Sales.Handlers {
                         public sealed record Ping(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                         public sealed class PingHandler : Elarion.Abstractions.IHandler<Ping> {
                             public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                                 Ping request,
                                 System.Threading.CancellationToken ct) =>
                                 System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
                         }
                     }
                     """;

        var result = GenerateHandlerRegistrationRunResult(source);
        var generated = GetGeneratedSource(result, "Sample_Modules_Sales_Handlers_PingHandler.g.cs");

        generated.Should().Contain(
            "global::Elarion.Abstractions.IHandler<global::Sample.Modules.Sales.Handlers.Ping, global::Elarion.Abstractions.Result<global::Elarion.Abstractions.Results.Unit>>");
        generated.Should().Contain("global::Elarion.Pipeline.ObservabilityDecorator<");
    }

    [Fact]
    public void GenerateRegistration_EventConsumer_RegistersKeyed_CommandStaysUnkeyed() {
        // ADR-0046: an event consumer registers its decorated pipeline KEYED by its FQN so multiple consumers
        // of one event coexist; a command/query stays UNKEYED — exactly one handler per request, injectable
        // typed-direct as IHandler<TReq, TResp>.
        var source = """
                     namespace Sample.Modules.Sales.Handlers {
                         public sealed record OrderPlaced(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;
                         public sealed record DoThing(int Id) : Elarion.Abstractions.ICommand;

                         public sealed class OnOrderPlaced : Elarion.Abstractions.IHandler<OrderPlaced> {
                             public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                                 OrderPlaced request, System.Threading.CancellationToken ct) =>
                                 System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
                         }

                         public sealed class DoThingHandler : Elarion.Abstractions.IHandler<DoThing, Elarion.Abstractions.Result> {
                             public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                                 DoThing request, System.Threading.CancellationToken ct) =>
                                 System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
                         }
                     }
                     """;

        var result = GenerateHandlerRegistrationRunResult(source);

        var consumer = GetGeneratedSource(result, "Sample_Modules_Sales_Handlers_OnOrderPlaced.g.cs");
        consumer.Should().Contain("\"global::Sample.Modules.Sales.Handlers.OnOrderPlaced\",");
        consumer.Should().Contain("(sp, __key) => BuildPipeline(sp),");

        var command = GetGeneratedSource(result, "Sample_Modules_Sales_Handlers_DoThingHandler.g.cs");
        command.Should().Contain("sp => BuildPipeline(sp),");
        command.Should().NotContain("(sp, __key) =>");
    }

    [Fact]
    public void GenerateRegistration_OpenGenericHandler_IsSkippedAndEmitsCompilableCode() {
        // An open-generic handler-shaped type (a common generic test double) cannot be registered as a concrete
        // service: emitting a registration would reference its own type parameters as concrete types (CS0246).
        // This bites downstream because the bundled analyzer flows transitively into consumer test projects, so a
        // generic IHandler<,> helper would otherwise break the *test* build. The generator must skip it entirely.
        const string source =
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;


            namespace Sample.App {
                [AppModule("App")]
                public static class AppModule { }

                public sealed class ThrowingHandler<TRequest, TResponse>(Exception ex)
                    : IHandler<TRequest, TResponse> {
                    public ValueTask<TResponse> HandleAsync(TRequest r, CancellationToken ct) => throw ex;
                }

                public sealed record DoThingCommand(int Id) : ICommand;
                public sealed record DoThingResponse(string Name);
                public sealed class DoThing : IHandler<DoThingCommand, Result<DoThingResponse>> {
                    public ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                }
            }
            """;

        var result = GenerateHandlerRegistrationRunResult(source);

        // The open-generic handler produces no registration file at all, and is never referenced by any generated
        // output (per-handler file, module aggregator, or default-services filler) — the pre-fix behavior emitted
        // a `ThrowingHandler<TRequest, TResponse>` registration that failed to compile (CS0246).
        result.GeneratedTrees.Should().NotContain(tree =>
            Path.GetFileName(tree.FilePath).Contains("ThrowingHandler", StringComparison.Ordinal));
        foreach (var tree in result.GeneratedTrees)
            tree.GetText(TestContext.Current.CancellationToken).ToString()
                .Should().NotContain("ThrowingHandler");

        // ...while the concrete handler is still registered as normal, and its registration compiles cleanly
        // alongside the source. Only the handler tree is compiled here — the cross-generator module-services
        // skeleton is emitted by ModuleDefaultServicesGenerator, which does not run in this single-generator test.
        var doThing = GetGeneratedSource(result, "Sample_App_DoThing.g.cs");
        doThing.Should().Contain("global::Sample.App.DoThing");

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var full = CSharpCompilation.Create(
            "OpenGenericHandlerCompile",
            [
                CSharpSyntaxTree.ParseText(source, parseOptions,
                    cancellationToken: TestContext.Current.CancellationToken),
                CSharpSyntaxTree.ParseText(doThing, parseOptions,
                    cancellationToken: TestContext.Current.CancellationToken)
            ],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        full.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void GenerateRegistration_IrrelevantEdit_ReusesPipeline() {
        var source = CreateSource(
            DefaultDecorators,
            "",
            "");

        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new HandlerRegistrationGenerator(),
            source,
            "Handlers");
    }

    [Fact]
    public void GenerateRegistration_AppliesToHandlerMetadata_AttachesBasedOnHandlerAttributes() {
        // A *custom* decorator attaches based on the HANDLER's attributes via AppliesTo(HandlerMetadata) — the
        // same capability the framework's built-in decorators use, with no privileged generator magic.
        const string source =
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;
            using Elarion.Abstractions.Pipeline;


            namespace Sample.App {
                [AppModule("App")]
                public static class AppModule { }

                [AttributeUsage(AttributeTargets.Class)]
                public sealed class AuditableAttribute : Attribute { }

                [HandlerDecorator(PipelineSlot.Outer)]
                public sealed class AuditDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
                    : IHandler<TRequest, TResponse> {
                    public static bool AppliesTo(HandlerMetadata handler) =>
                        handler.GetAttribute<AuditableAttribute>() is not null;
                    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) =>
                        inner.HandleAsync(request, ct);
                }

                public sealed record DoThingCommand(int Id) : ICommand;
                public sealed record DoThingResponse(string Name);

                [Auditable]
                public sealed class AuditedHandler : IHandler<DoThingCommand, Result<DoThingResponse>> {
                    public ValueTask<Result<DoThingResponse>> HandleAsync(DoThingCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<DoThingResponse>.Success(new DoThingResponse("x")));
                }
            }
            """;

        var result = GenerateHandlerRegistrationRunResult(source);
        var generated = GetGeneratedSource(result, "Sample_App_AuditedHandler.g.cs");

        // The predicate is invoked with the handler metadata (not typeof(request)), cached as a runtime conditional.
        generated.Should()
            .Contain(
                "global::Sample.App.AuditDecorator<global::Sample.App.DoThingCommand, global::Elarion.Abstractions.Result<global::Sample.App.DoThingResponse>>.AppliesTo(__handlerMetadata)");
        generated.Should().Contain("if (__pipelineApplies0)");
        generated.Should().Contain("new global::Sample.App.AuditDecorator<");
        // The metadata field is declared before the AppliesTo field that reads it (static initializer order).
        generated.IndexOf("HandlerMetadata __handlerMetadata", StringComparison.Ordinal)
            .Should().BeLessThan(generated.IndexOf("__pipelineApplies0", StringComparison.Ordinal));

        // The emitted registration is valid C#: AppliesTo(HandlerMetadata) and the metadata field resolve.
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var full = CSharpCompilation.Create(
            "AppliesToMetadataCompile",
            [
                CSharpSyntaxTree.ParseText(source, parseOptions,
                    cancellationToken: TestContext.Current.CancellationToken),
                CSharpSyntaxTree.ParseText(generated, parseOptions,
                    cancellationToken: TestContext.Current.CancellationToken)
            ],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        full.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();
    }

    [Fact]
    public void GenerateRegistration_HandlerInDecoratorsNamespace_IsRegistered() {
        // Regression: the old exclusion matched any namespace CONTAINING "Decorators", silently skipping
        // registration for consumer handlers (e.g. MyApp.Decorators.Pricing) while the RPC map still routed
        // to them. Only Elarion's own pipeline decorators (Elarion.Pipeline) are excluded.
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;


            namespace MyApp.Decorators.Pricing {
                [AppModule("Pricing")]
                public static class PricingModule { }

                public sealed record PriceCommand(int Id) : ICommand;
                public sealed record PriceResponse(string Name);

                public sealed class PriceCake : IHandler<PriceCommand, Result<PriceResponse>> {
                    public ValueTask<Result<PriceResponse>> HandleAsync(PriceCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<PriceResponse>.Success(new PriceResponse("priced")));
                }
            }
            """;

        var result = GenerateHandlerRegistrationRunResult(source);

        var registration = GetGeneratedSource(result, "MyApp_Decorators_Pricing_PriceCake.g.cs");
        registration.Should().Contain("public static IServiceCollection AddPriceCake(");

        var aggregation = GetGeneratedSource(result, "PricingHandlerExtensions.g.cs");
        aggregation.Should()
            .Contain("MyApp.Decorators.Pricing.PriceCakeRegistration.AddPriceCake(services);");
    }

    [Fact]
    public void GenerateRegistration_DuplicateModuleNames_KeepsOneWinnerWithoutCrashing() {
        // Regression: two [AppModule]s sharing one name produced two identical AddSource hint names
        // ({Name}HandlerExtensions.g.cs), failing the whole generator with an ArgumentException. The shared
        // module collection now keeps one deterministic winner (ordinal-first by metadata name).
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;
            using Elarion.Abstractions.Modules;


            namespace Alpha {
                [AppModule("Sales")]
                public static class AlphaSalesModule { }

                public sealed record AlphaCommand(int Id) : ICommand;
                public sealed record AlphaResponse(string Name);

                public sealed class AlphaThing : IHandler<AlphaCommand, Result<AlphaResponse>> {
                    public ValueTask<Result<AlphaResponse>> HandleAsync(AlphaCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<AlphaResponse>.Success(new AlphaResponse("a")));
                }
            }

            namespace Beta {
                [AppModule("Sales")]
                public static class BetaSalesModule { }

                public sealed record BetaCommand(int Id) : ICommand;
                public sealed record BetaResponse(string Name);

                public sealed class BetaThing : IHandler<BetaCommand, Result<BetaResponse>> {
                    public ValueTask<Result<BetaResponse>> HandleAsync(BetaCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<BetaResponse>.Success(new BetaResponse("b")));
                }
            }
            """;

        var result = GenerateHandlerRegistrationRunResult(source);

        // Exactly one aggregation is emitted (no duplicate-hint crash), owned by the ordinal-first winner.
        result.GeneratedTrees
            .Count(tree => string.Equals(
                Path.GetFileName(tree.FilePath), "SalesHandlerExtensions.g.cs", StringComparison.Ordinal))
            .Should().Be(1);
        var aggregation = GetGeneratedSource(result, "SalesHandlerExtensions.g.cs");
        aggregation.Should().Contain("namespace Alpha;");
        aggregation.Should().Contain("AddAlphaThing(services);");
        aggregation.Should().NotContain("BetaThing");

        // Both handlers still get their per-handler registration (typed-direct resolution stays intact).
        GetGeneratedSource(result, "Alpha_AlphaThing.g.cs").Should().Contain("AddAlphaThing(");
        GetGeneratedSource(result, "Beta_BetaThing.g.cs").Should().Contain("AddBetaThing(");
    }

    [Fact]
    public void GenerateRegistration_UnderscoreAndDottedNamespaces_ProduceDistinctHintNames() {
        // Regression: '.' → '_' hint sanitization collapsed `A.B_C.FooHandler` and `A.B.C.FooHandler` onto one
        // hint name — a duplicate AddSource crash. The ambiguous shape now carries a stable hash suffix.
        const string source =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Abstractions;

            namespace A.B_C {
                public sealed record FooCommand(int Id) : ICommand;
                public sealed record FooResponse(string Name);

                public sealed class FooHandler : IHandler<FooCommand, Result<FooResponse>> {
                    public ValueTask<Result<FooResponse>> HandleAsync(FooCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<FooResponse>.Success(new FooResponse("x")));
                }
            }

            namespace A.B.C {
                public sealed record FooCommand(int Id) : ICommand;
                public sealed record FooResponse(string Name);

                public sealed class FooHandler : IHandler<FooCommand, Result<FooResponse>> {
                    public ValueTask<Result<FooResponse>> HandleAsync(FooCommand request, CancellationToken ct) =>
                        ValueTask.FromResult(Result<FooResponse>.Success(new FooResponse("x")));
                }
            }
            """;

        var result = GenerateHandlerRegistrationRunResult(source);

        var registrationFiles = result.GeneratedTrees
            .Select(tree => Path.GetFileName(tree.FilePath))
            .Where(name => name.StartsWith("A_B", StringComparison.Ordinal))
            .ToArray();
        registrationFiles.Should().HaveCount(2);
        registrationFiles.Distinct(StringComparer.Ordinal).Should().HaveCount(2);
        // The plain dotted name keeps its historical hash-free shape; the ambiguous one is suffixed.
        registrationFiles.Should().Contain("A_B_C_FooHandler.g.cs");
    }

    private static string GenerateHandlerRegistrationSource(string source) {
        var result = GenerateHandlerRegistrationRunResult(source);
        return GetGeneratedSource(result, "Sample_Modules_Sales_Handlers_CreateOrder.g.cs");
    }

    private static GeneratorDriverRunResult GenerateHandlerRegistrationRunResult(string source) {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = CSharpCompilation.Create(
            "PipelineHierarchyGeneratorTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator());
        driver = driver.RunGenerators(compilation);
        var result = driver.GetRunResult();

        result.Diagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        return result;
    }

    private static string GetGeneratedSource(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");

        trustedPlatformAssemblies.Should().NotBeNull();

        return trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }

    // Application decorators of the assembly (ADR-0146), outside every module, one or two per slot.
    private const string DefaultDecorators =
        """
        namespace Sample.Decorators {
            [Elarion.Abstractions.Pipeline.HandlerDecorator(Elarion.Abstractions.Pipeline.PipelineSlot.Inner)]
            public sealed class UnitOfWorkDecorator<TRequest, TResponse>(Elarion.Abstractions.IHandler<TRequest, TResponse> inner)
                : Elarion.Abstractions.IHandler<TRequest, TResponse> {
                public System.Threading.Tasks.ValueTask<TResponse> HandleAsync(TRequest request, System.Threading.CancellationToken ct) =>
                    inner.HandleAsync(request, ct);
            }

            [Elarion.Abstractions.Pipeline.HandlerDecorator(Elarion.Abstractions.Pipeline.PipelineSlot.Inner, Order = 1)]
            public sealed class DbConstraintDecorator<TRequest, TResponse>(Elarion.Abstractions.IHandler<TRequest, TResponse> inner)
                : Elarion.Abstractions.IHandler<TRequest, TResponse> {
                public System.Threading.Tasks.ValueTask<TResponse> HandleAsync(TRequest request, System.Threading.CancellationToken ct) =>
                    inner.HandleAsync(request, ct);
            }

            [Elarion.Abstractions.Pipeline.HandlerDecorator(Elarion.Abstractions.Pipeline.PipelineSlot.Admitted)]
            public sealed class RequestCheckDecorator<TRequest, TResponse>(Elarion.Abstractions.IHandler<TRequest, TResponse> inner)
                : Elarion.Abstractions.IHandler<TRequest, TResponse> {
                public System.Threading.Tasks.ValueTask<TResponse> HandleAsync(TRequest request, System.Threading.CancellationToken ct) =>
                    inner.HandleAsync(request, ct);
            }

            [Elarion.Abstractions.Pipeline.HandlerDecorator(Elarion.Abstractions.Pipeline.PipelineSlot.Outer)]
            public sealed class RequestLogDecorator<TRequest, TResponse>(Elarion.Abstractions.IHandler<TRequest, TResponse> inner)
                : Elarion.Abstractions.IHandler<TRequest, TResponse> {
                public System.Threading.Tasks.ValueTask<TResponse> HandleAsync(TRequest request, System.Threading.CancellationToken ct) =>
                    inner.HandleAsync(request, ct);
            }
        }
        """;

    private static string CreateSource(
        string assemblyLevel,
        string moduleAttributes,
        string handlerAttributes) {
        return $$"""
                 {{assemblyLevel}}

                 namespace Elarion.Abstractions {


                     public interface IHandler<TRequest, TResponse> {
                         System.Threading.Tasks.ValueTask<TResponse> HandleAsync(
                             TRequest request,
                             System.Threading.CancellationToken ct);
                     }

                     public readonly record struct Result<T>(T Value);

                     public enum HandlerTelemetryMode {
                         Full = 0,
                         None = 1,
                     }

                     [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Assembly)]
                     public sealed class HandlerTelemetryAttribute(HandlerTelemetryMode mode) : System.Attribute {
                         public HandlerTelemetryMode Mode { get; } = mode;
                     }
                 }

                 namespace Elarion.Abstractions.Caching {
                     public enum HandlerCacheScope {
                         CurrentUser = 0,
                         Global = 1,
                     }

                     [System.AttributeUsage(System.AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
                     public sealed class CacheableAttribute(params string[] tags) : System.Attribute {
                         public string[] Tags { get; } = tags;
                         public int DurationSeconds { get; init; } = 60;
                         public HandlerCacheScope Scope { get; init; } = HandlerCacheScope.CurrentUser;
                         public string[] KeyProperties { get; init; } = [];
                     }

                     [System.AttributeUsage(System.AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
                     public sealed class CacheInvalidateAttribute(params string[] tags) : System.Attribute {
                         public string[] Tags { get; } = tags;
                         public HandlerCacheScope Scope { get; init; } = HandlerCacheScope.CurrentUser;
                     }
                 }

                 namespace Elarion.Abstractions.Resilience {
                     [System.AttributeUsage(System.AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
                     public sealed class ResilientAttribute(string policyName) : System.Attribute {
                         public string PolicyName { get; } = policyName;
                     }
                 }

                 namespace Elarion.Abstractions.Modules {
                     [System.AttributeUsage(System.AttributeTargets.Class)]
                     public sealed class AppModuleAttribute(string name) : System.Attribute {
                         public string Name { get; } = name;
                     }
                 }

                 namespace Sample.Modules.Sales {
                     [Elarion.Abstractions.Modules.AppModule("Sales")]
                     {{moduleAttributes}}
                     public static partial class SalesModule;
                 }

                 namespace Sample.Modules.Sales.Handlers {
                     {{handlerAttributes}}
                     public sealed class CreateOrder
                         : Elarion.Abstractions.IHandler<CreateOrder.Command, Elarion.Abstractions.Result<CreateOrder.Response>> {
                         public sealed record Command {
                             public required string CustomerId { get; init; }
                         }

                         public sealed record Response;

                         public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result<Response>> HandleAsync(
                             Command request,
                             System.Threading.CancellationToken ct) =>
                             default;
                     }
                 }
                 """;
    }
}
