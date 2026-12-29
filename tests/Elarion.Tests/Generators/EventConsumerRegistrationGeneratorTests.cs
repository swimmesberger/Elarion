using System.Reflection;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Elarion.Abstractions.Messaging;
using Elarion.Generators;
using Elarion.Pipeline;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Generators;

public sealed class EventConsumerRegistrationGeneratorTests {
    [Fact]
    public void GenerateEventConsumers_DomainSubscriber_EmitsDescriptor() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record InvoiceCreating(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class InvoiceProjections {
                    [Elarion.Abstractions.Messaging.ConsumeEvent(Order = 3)]
                    public System.Threading.Tasks.ValueTask OnCreating(
                        InvoiceCreating e,
                        System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        var result = Generate(source);
        var generated = AllGenerated(result);

        generated.Should().Contain("AddSampleEventConsumers");
        generated.Should().Contain("services.TryAddScoped<global::Sample.Events.InvoiceProjections>();");
        generated.Should().Contain("EventType = typeof(global::Sample.Events.InvoiceCreating)");
        generated.Should().Contain("Plane = global::Elarion.Abstractions.Messaging.EventPlane.Domain");
        generated.Should().Contain("ServiceType = typeof(global::Sample.Events.InvoiceProjections)");
        generated.Should().Contain("Order = 3");
        generated.Should().Contain(
            "ConsumerId = \"Sample.Events.InvoiceProjections.OnCreating(Sample.Events.InvoiceCreating)\"");
        generated.Should().Contain("InvokeAsync = static (serviceProvider, @event, context, ct) =>");
        generated.Should().Contain("service.OnCreating((global::Sample.Events.InvoiceCreating)@event, ct)");
        generated.Should().NotContain("System.Reflection");
        generated.Should().NotContain("GetCustomAttributes");
    }

    [Fact]
    public void GenerateEventConsumers_ClosedGenericEvent_EmitsTheClosedEventType() {
        // One event shape for many entities (an "archived" notification per record type): the consumer subscribes to a
        // closed type, so the registration must name it, not the open generic.
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed class Property { public System.Guid Id { get; init; } }

                public sealed record Archived<TEntity> : Elarion.Abstractions.Messaging.IDomainEvent where TEntity : class {
                    public required System.Guid Id { get; init; }
                }

                [Elarion.Abstractions.Service]
                public sealed class ArchiveFollowUp {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnPropertyArchived(
                        Archived<Property> archived,
                        System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        var generated = AllGenerated(Generate(source));

        generated.Should().Contain(
            "EventType = typeof(global::Sample.Events.Archived<global::Sample.Events.Property>)");
        generated.Should().Contain("Plane = global::Elarion.Abstractions.Messaging.EventPlane.Domain");
    }

    [Fact]
    public void GenerateEventConsumers_VoidSubscriber_ReturnsCompletedTask() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record Pinged(string Value) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class PingHandler {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public void OnPing(Pinged e) { }
                }
            }
            """);

        var result = Generate(source);
        var generated = AllGenerated(result);

        generated.Should().Contain("service.OnPing((global::Sample.Events.Pinged)@event);");
        generated.Should().Contain("return global::System.Threading.Tasks.ValueTask.CompletedTask;");
    }

    [Fact]
    public void GenerateEventConsumers_ModuleScoped_EmitsPerModuleMethodAndDefaultServicesFiller() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                public sealed record InvoiceCreating(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class InvoiceProjections {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnCreating(
                        InvoiceCreating e,
                        System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        var result = Generate(source);

        var perModule = GetGeneratedSource(result, "BillingEventConsumerExtensions.g.cs");
        perModule.Should().Contain(
            "public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection AddBillingEventConsumers(");
        perModule.Should().Contain("EventType = typeof(global::Sample.Events.InvoiceCreating)");

        var anyTree = string.Concat(result.GeneratedTrees.Select(tree => tree.GetText().ToString()));
        anyTree.Should().Contain(
            "global::Sample.Events.BillingEventConsumerExtensions.AddBillingEventConsumers(services);");
        anyTree.Should().Contain(
            "static partial void AddEventConsumers(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
    }

    [Fact]
    public void Spec0155_FR002_AConsumerOfIntegrationEvents_UsesTheBus_AndOneOfDomainEventsDoesNot() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                public sealed record InvoiceCreating(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;
                public sealed record InvoiceCreated(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;
                public sealed record InvoicePaid(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                [Elarion.Abstractions.Service]
                public sealed class Projections {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.Task OnCreating(InvoiceCreating e) => System.Threading.Tasks.Task.CompletedTask;
                }

                [Elarion.Abstractions.Service]
                public sealed class EmailSender {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.Task OnCreated(InvoiceCreated e) => System.Threading.Tasks.Task.CompletedTask;

                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.Task OnPaid(InvoicePaid e) => System.Threading.Tasks.Task.CompletedTask;
                }
            }
            """);

        var uses = GetGeneratedSource(Generate(source), "Sample_Events_BillingModuleElarionModuleServices.EventConsumerUses.g.cs");

        uses.Should().Contain("static partial void RecordEventConsumerUses(").And.NotContain("Projections");
        uses.Split("ElarionCapability.IntegrationEvents, Module = \"Billing\", Handler = \"EmailSender\", IsOptional = true, "
                   + "IsModuleSwitchedOff = isSwitchedOff").Should().HaveCount(2, "a class is one use, however many events it consumes");
    }

    [Fact]
    public void GenerateEventConsumers_UnmatchedModule_EmitsWarning() {
        var source = CreateSource(
            """
            namespace Sample.Modules {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }
            }

            namespace Other.Events {
                public sealed record Stray(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class StrayConsumer {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnStray(Stray e) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        var result = Generate(source);

        result.Diagnostics.Any(d => d.Id == "ELEVT003" && d.Severity == DiagnosticSeverity.Warning)
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateEventConsumers_MatchedModule_DoesNotWarnUnmatched() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                public sealed record InvoiceCreating(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class InvoiceProjections {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnCreating(InvoiceCreating e) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        var result = Generate(source);

        result.Diagnostics.Any(d => d.Id == "ELEVT003").Should().BeFalse();
    }

    [Fact]
    public void GenerateEventConsumers_NoModules_DoesNotWarnUnmatched() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record Stray(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class StrayConsumer {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnStray(Stray e) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """,
            wrapInModule: false);

        var result = Generate(source);

        result.Diagnostics.Any(d => d.Id == "ELEVT003").Should().BeFalse();
    }

    [Fact]
    public void GenerateEventConsumers_IntegrationSubscriber_EmitsIntegrationPlane() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record InvoiceCreated(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                [Elarion.Abstractions.Service]
                public sealed class EmailSender {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.Task OnCreated(
                        InvoiceCreated e,
                        Elarion.Abstractions.Messaging.IEventContext context) =>
                        System.Threading.Tasks.Task.CompletedTask;
                }
            }
            """);

        var result = Generate(source);
        var generated = AllGenerated(result);

        generated.Should().Contain("Plane = global::Elarion.Abstractions.Messaging.EventPlane.Integration");
        generated.Should()
            .Contain(
                "return new global::System.Threading.Tasks.ValueTask(service.OnCreated((global::Sample.Events.InvoiceCreated)@event, context));");
    }

    [Fact]
    public void GenerateEventConsumers_GenericContext_EmitsTypedCast() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record Tick(int N) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class TickHandler {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnTick(
                        Tick e,
                        Elarion.Abstractions.Messaging.IEventContext<Tick> context) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        var result = Generate(source);
        var generated = AllGenerated(result);

        generated.Should().Contain(
            "service.OnTick((global::Sample.Events.Tick)@event, global::Elarion.Abstractions.Messaging.EventContextExtensions.AsTyped<global::Sample.Events.Tick>(context))");
    }

    [Fact]
    public void GenerateEventConsumers_OnWhenReferenced_EmitsDescriptor() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record Boom(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class BoomHandler {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnBoom(Boom e) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        var result = Generate(source);
        var generated = AllGenerated(result);

        generated.Should().Contain("EventType = typeof(global::Sample.Events.Boom)");
    }

    [Fact]
    public void GenerateEventConsumers_ConsumerNotOnService_EmitsDiagnostic() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record Orphan(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                public sealed class NotAService {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnOrphan(Orphan e) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        var result = Generate(source, false, ["ELEVT001"]);

        result.Diagnostics.Any(d => d.Id == "ELEVT001" && d.Severity == DiagnosticSeverity.Error)
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateEventConsumers_InvalidSignature_EmitsDiagnostic() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record A(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;
                public sealed record B(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class TwoEvents {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnBoth(A a, B b) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        var result = Generate(source, false, ["ELEVT002"]);

        result.Diagnostics.Any(d => d.Id == "ELEVT002" && d.Severity == DiagnosticSeverity.Error)
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateEventConsumers_InjectedParametersDoNotChangeDurableIdentity() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record InvoiceCreated(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                [Elarion.Abstractions.Service]
                public sealed class InvoiceProjection {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnCreated(
                        InvoiceCreated e,
                        Elarion.Abstractions.Messaging.IEventContext context,
                        System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        var generated = AllGenerated(Generate(source));

        generated.Should().Contain(
            "ConsumerId = \"Sample.Events.InvoiceProjection.OnCreated(Sample.Events.InvoiceCreated)\"");
        generated.Should().NotContain("ContextGeneric");
        generated.Should().NotContain("CancellationToken)");
    }

    [Fact]
    public void GenerateEventConsumers_OverloadsWithSameDurableIdentity_EmitDiagnostic() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record InvoiceCreated(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                [Elarion.Abstractions.Service]
                public sealed class InvoiceProjection {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnCreated(
                        InvoiceCreated e,
                        System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;

                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask OnCreated(
                        InvoiceCreated e,
                        Elarion.Abstractions.Messaging.IEventContext context) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        var result = Generate(
            source,
            false,
            ["ELEVT006"]);

        result.Diagnostics.Count(diagnostic => diagnostic.Id == "ELEVT006").Should().Be(2);
    }

    [Fact]
    public void GenerateEventConsumers_MethodForm_GenericResultReturn_EmitsDiagnostic() {
        // A Result<T> with a VALUE is request/reply, rejected on either plane — including domain, which used to
        // be the responder role (ADR-0010). The non-generic Result is fine (see the test below).
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record GetTotal(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class BadResponder {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public Elarion.Abstractions.Result<int> Answer(GetTotal request) =>
                        Elarion.Abstractions.Result<int>.Success(1);
                }
            }
            """);

        var result = Generate(source, false, ["ELEVT002"]);

        result.Diagnostics.Any(d => d.Id == "ELEVT002" && d.Severity == DiagnosticSeverity.Error)
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateEventConsumers_MethodForm_NonGenericResult_EmitsFailingSubscriber() {
        // A method-form consumer may return the non-generic Result (no value, success/failure) — a failed
        // Result surfaces as EventConsumerFailedException, the same failure channel as the handler form.
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record Shipped(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class ShipmentProjections {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> OnShipped(
                        Shipped e,
                        System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
                }
            }
            """);

        var result = Generate(source);
        var generated = AllGenerated(result);

        generated.Should().Contain("InvokeAsync = static async (serviceProvider, @event, context, ct) =>");
        generated.Should().Contain(
            "var result = await service.OnShipped((global::Sample.Events.Shipped)@event, ct).ConfigureAwait(false);");
        generated.Should().Contain(
            "throw new global::Elarion.Abstractions.Messaging.EventConsumerFailedException(result.Error);");
    }

    [Fact]
    public void GenerateEventConsumers_HandlerForm_DomainEvent_EmitsHandlerInvoker() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record InvoiceCreated(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Messaging.ConsumeEvent(Order = 2)]
                public sealed class ProjectInvoice : Elarion.Abstractions.IHandler<InvoiceCreated> {
                    public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                        InvoiceCreated request,
                        System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
                }
            }
            """);

        var result = Generate(source);
        var generated = AllGenerated(result);

        generated.Should().Contain("EventType = typeof(global::Sample.Events.InvoiceCreated)");
        generated.Should().Contain("Plane = global::Elarion.Abstractions.Messaging.EventPlane.Domain");
        generated.Should().Contain("Order = 2");
        generated.Should().Contain(
            "ServiceType = typeof(global::Elarion.Abstractions.IHandler<global::Sample.Events.InvoiceCreated, global::Elarion.Abstractions.Result<global::Elarion.Abstractions.Results.Unit>>)");
        generated.Should().Contain("InvokeAsync = static async (serviceProvider, @event, context, ct) =>");
        // Resolved keyed by the consumer's FQN so multiple consumers of one event resolve distinctly (ADR-0046).
        generated.Should().Contain(
            "var handler = serviceProvider.GetRequiredKeyedService<global::Elarion.Abstractions.IHandler<global::Sample.Events.InvoiceCreated, global::Elarion.Abstractions.Result<global::Elarion.Abstractions.Results.Unit>>>(\"global::Sample.Events.ProjectInvoice\");");
        generated.Should().Contain(
            "var result = await handler.HandleAsync((global::Sample.Events.InvoiceCreated)@event, ct).ConfigureAwait(false);");
        generated.Should().Contain(
            "throw new global::Elarion.Abstractions.Messaging.EventConsumerFailedException(result.Error);");
        // The handler is registered by the handler generator, not re-registered here.
        generated.Should().NotContain("TryAddScoped<global::Elarion.Abstractions.IHandler");
        generated.Should().NotContain("TryAddScoped<global::Sample.Events.ProjectInvoice>");
    }

    [Fact]
    public void GenerateEventConsumers_TwoHandlerFormConsumersOfSameEvent_ResolveDistinctlyByKey() {
        // Regression: two handler-form consumers of one event used to collide on the shared
        // IHandler<TEvent, Result<Unit>> registration (GetRequiredService returned the last, so one silently
        // never ran). Each is now registered and resolved keyed by its own FQN (ADR-0046).
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record InvoiceCreated(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public sealed class NotifyBilling : Elarion.Abstractions.IHandler<InvoiceCreated> {
                    public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                        InvoiceCreated request, System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
                }

                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public sealed class ReindexInvoice : Elarion.Abstractions.IHandler<InvoiceCreated> {
                    public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                        InvoiceCreated request, System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
                }
            }
            """);

        var result = Generate(source);
        var generated = AllGenerated(result);

        // Both descriptors resolve their own consumer, keyed by FQN — neither shadows the other. (The keyed
        // registration side is emitted by the handler generator; see HandlerRegistrationGeneratorTests.)
        generated.Should().Contain(
            "serviceProvider.GetRequiredKeyedService<global::Elarion.Abstractions.IHandler<global::Sample.Events.InvoiceCreated, global::Elarion.Abstractions.Result<global::Elarion.Abstractions.Results.Unit>>>(\"global::Sample.Events.NotifyBilling\");");
        generated.Should().Contain(
            "serviceProvider.GetRequiredKeyedService<global::Elarion.Abstractions.IHandler<global::Sample.Events.InvoiceCreated, global::Elarion.Abstractions.Result<global::Elarion.Abstractions.Results.Unit>>>(\"global::Sample.Events.ReindexInvoice\");");
        generated.Should().Contain(
            "ConsumerId = \"Sample.Events.NotifyBilling.HandleAsync(Sample.Events.InvoiceCreated)\"");
        generated.Should().Contain(
            "ConsumerId = \"Sample.Events.ReindexInvoice.HandleAsync(Sample.Events.InvoiceCreated)\"");
    }

    [Fact]
    public void GenerateEventConsumers_HandlerForm_IntegrationEvent_EmitsIntegrationPlane() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record InvoiceShipped(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public sealed class NotifyShipment : Elarion.Abstractions.IHandler<InvoiceShipped> {
                    public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                        InvoiceShipped request,
                        System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
                }
            }
            """);

        var result = Generate(source);
        var generated = AllGenerated(result);

        generated.Should().Contain("Plane = global::Elarion.Abstractions.Messaging.EventPlane.Integration");
        generated.Should().Contain("InvokeAsync = static async (serviceProvider, @event, context, ct) =>");
    }

    [Fact]
    public void GenerateEventConsumers_HandlerForm_DomainTypedResponse_EmitsDiagnostic() {
        // A handler-form consumer returning a non-Unit Result<T> (request/reply) is rejected on the domain
        // plane too — it used to be the single responder, a role ADR-0010 removed.
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record Recompute(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public sealed class RecomputeTotals
                    : Elarion.Abstractions.IHandler<Recompute, Elarion.Abstractions.Result<int>> {
                    public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result<int>> HandleAsync(
                        Recompute request,
                        System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result<int>.Success(0));
                }
            }
            """);

        var result = Generate(source, false, ["ELEVT005"]);

        result.Diagnostics.Any(d => d.Id == "ELEVT005" && d.Severity == DiagnosticSeverity.Error)
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateEventConsumers_HandlerForm_IntegrationTypedResponse_EmitsDiagnostic() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record Notified(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public sealed class BadIntegrationResponder
                    : Elarion.Abstractions.IHandler<Notified, Elarion.Abstractions.Result<int>> {
                    public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result<int>> HandleAsync(
                        Notified request,
                        System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result<int>.Success(0));
                }
            }
            """);

        var result = Generate(source, false, ["ELEVT005"]);

        result.Diagnostics.Any(d => d.Id == "ELEVT005" && d.Severity == DiagnosticSeverity.Error)
            .Should().BeTrue();
    }

    [Fact]
    public void GenerateEventConsumers_HandlerForm_NotAHandler_EmitsDiagnostic() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public sealed class NotAHandler { }
            }
            """);

        var result = Generate(source, false, ["ELEVT005"]);

        result.Diagnostics.Any(d => d.Id == "ELEVT005" && d.Severity == DiagnosticSeverity.Error)
            .Should().BeTrue();
    }

    [Fact]
    public void Spec0104_FR006_AnIntegrationConsumer_HasANameMadeOfItsDeclaration() {
        var generated = AllGenerated(Generate(CreateSource(NamedConsumers(
            "[Elarion.Abstractions.Messaging.ConsumeEvent]", "[Elarion.Abstractions.Messaging.ConsumeEvent]"))));

        generated.Should().Contain("Name = \"events.Sample.Events.ProjectInvoice\"");
        generated.Should().Contain("Name = \"events.Sample.Events.Mails.OnCreated\"");
        generated.Should().Contain("ConsumerType = typeof(global::Sample.Events.ProjectInvoice)");
        generated.Should().Contain("ConsumerType = typeof(global::Sample.Events.Mails)");
    }

    [Fact]
    public void Spec0104_FR006_ADeclaredName_AndItsFormerNames_AreEmitted() {
        var generated = AllGenerated(Generate(CreateSource(NamedConsumers(
            "[Elarion.Abstractions.Messaging.ConsumeEvent(Name = \"invoices.project\", Aliases = new[] { \"invoices.old\", \"invoices.project\" })]",
            "[Elarion.Abstractions.Messaging.ConsumeEvent(Name = \"invoices.mail\")]"))));

        generated.Should().Contain("Name = \"invoices.project\"").And.Contain("Name = \"invoices.mail\"");
        generated.Should().Contain("\"invoices.old\"").And.NotContain("events.Sample");
    }

    [Theory]
    [InlineData("Name = \"\"")]
    [InlineData("Name = \"has a blank\"")]
    [InlineData("Aliases = new[] { \"has a blank\" }")]
    public void Spec0104_FR006_AnUnusableName_IsAnError(string setting) {
        var result = Generate(CreateSource(NamedConsumers(
                $"[Elarion.Abstractions.Messaging.ConsumeEvent({setting})]", "[Elarion.Abstractions.Messaging.ConsumeEvent]")),
            false, ["ELEVT008"]);

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "ELEVT008" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Spec0104_FR006_ANameTwoConsumersShare_IsAnError() {
        const string attribute = "[Elarion.Abstractions.Messaging.ConsumeEvent(Name = \"invoices.created\")]";

        var result = Generate(CreateSource(NamedConsumers(attribute, attribute)), false, ["ELEVT008"]);

        result.Diagnostics.Should().Contain(static d => d.Id == "ELEVT008" && d.GetMessage(null).Contains("invoices.created"));
    }

    [Theory]
    [InlineData("IIntegrationEvent", "Order = 1", "Order")]
    [InlineData("IDomainEvent", "Name = \"invoices.project\"", "Name")]
    [InlineData("IDomainEvent", "Aliases = new[] { \"invoices.old\" }", "Aliases")]
    public void Spec0104_FR007_ASettingWithoutEffect_IsAWarning(string plane, string setting, string named) {
        var source = CreateSource(NamedConsumers($"[Elarion.Abstractions.Messaging.ConsumeEvent({setting})]",
            "[Elarion.Abstractions.Messaging.ConsumeEvent]").Replace("IIntegrationEvent", plane, StringComparison.Ordinal));

        var result = Generate(source);

        result.Diagnostics.Should().ContainSingle(static d => d.Id == "ELEVT007").Which.Should().Match<Diagnostic>(d =>
            d.Severity == DiagnosticSeverity.Warning && d.GetMessage(null).StartsWith($"'{named}'"));
    }

    [Fact]
    public void Spec0104_FR007_AnOrderOnADomainConsumer_AndNoOrder_AreNotReported() {
        var domain = NamedConsumers("[Elarion.Abstractions.Messaging.ConsumeEvent(Order = 2)]",
            "[Elarion.Abstractions.Messaging.ConsumeEvent]").Replace("IIntegrationEvent", "IDomainEvent", StringComparison.Ordinal);

        Generate(CreateSource(domain)).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void Spec0104_FR006_ANameMadeOfADeclaration_IsOneAJobMayHave() {
        // Characters a name cannot have are replaced, and what is too long is cut with a hash that keeps two apart.
        var tail = new string('a', 130);
        var generated = AllGenerated(Generate(CreateSource(NamedConsumers(
                "[Elarion.Abstractions.Messaging.ConsumeEvent]", "[Elarion.Abstractions.Messaging.ConsumeEvent]")
            .Replace("ProjectInvoice", "_Größe" + tail, StringComparison.Ordinal)
            .Replace("OnCreated", "On" + tail, StringComparison.Ordinal))));

        var names = Regex.Matches(generated, "Name = \"(events[^\"]*)\"").Select(static match => match.Groups[1].Value).ToList();
        names.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        names.Should().AllSatisfy(static name => {
            name.Length.Should().BeLessThanOrEqualTo(128);
            name.Should().MatchRegex(@"^[A-Za-z][A-Za-z0-9_\-]*(\.[A-Za-z][A-Za-z0-9_\-]*)*$");
        });
        names.Should().Contain(static name => name.StartsWith("events.Sample.Events.x_Gr__e"));
    }

    [Fact]
    public void Spec0104_AnIrrelevantEdit_ReusesTheIntegrationConsumers() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new EventConsumerRegistrationGenerator(),
            CreateSource(NamedConsumers(
                "[Elarion.Abstractions.Messaging.ConsumeEvent(Name = \"invoices.project\", Aliases = new[] { \"invoices.old\" })]",
                "[Elarion.Abstractions.Messaging.ConsumeEvent]")),
            "EventConsumers",
            "EventConsumersCombined");
    }

    // An event with a consumer that is a handler and one that is a method, each under its own attribute.
    private static string NamedConsumers(string handler, string method) {
        return $$"""
                 namespace Sample.Events {
                     public sealed record InvoiceCreated(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                     {{handler}}
                     public sealed class ProjectInvoice : Elarion.Abstractions.IHandler<InvoiceCreated> {
                         public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                             InvoiceCreated request, System.Threading.CancellationToken ct) =>
                             System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
                     }

                     [Elarion.Abstractions.Service]
                     public sealed class Mails {
                         {{method}}
                         public void OnCreated(InvoiceCreated e) { }
                     }
                 }
                 """;
    }

    [Fact]
    public void GenerateEventConsumers_IrrelevantEdit_ReusesPipeline() {
        var source = CreateSource(
            """
            namespace Sample.Events {
                public sealed record InvoiceCreating(int Id) : Elarion.Abstractions.Messaging.IDomainEvent;

                [Elarion.Abstractions.Service]
                public sealed class InvoiceProjections {
                    [Elarion.Abstractions.Messaging.ConsumeEvent(Order = 3)]
                    public System.Threading.Tasks.ValueTask OnCreating(
                        InvoiceCreating e,
                        System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.CompletedTask;
                }
            }
            """);

        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new EventConsumerRegistrationGenerator(),
            source,
            "EventConsumers",
            "EventConsumersCombined");
    }

    public static TheoryData<string, string, string> ConsumerForms => new() {
        {
            "domain, method form", "IDomainEvent",
            """
            [Elarion.Abstractions.Service]
            public sealed class Consumer {
                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public System.Threading.Tasks.Task OnHappened(Happened e) => System.Threading.Tasks.Task.CompletedTask;
            }
            """
        }, {
            "integration, method form", "IIntegrationEvent",
            """
            [Elarion.Abstractions.Service]
            public sealed class Consumer {
                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public void OnHappened(Happened e) { }
            }
            """
        }, {
            "integration, method form answering a result", "IIntegrationEvent",
            """
            [Elarion.Abstractions.Service]
            public sealed class Consumer {
                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> OnHappened(Happened e) =>
                    System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
            }
            """
        }, {
            "domain, handler form", "IDomainEvent",
            """
            [Elarion.Abstractions.Messaging.ConsumeEvent]
            public sealed class Consumer : Elarion.Abstractions.IHandler<Happened> {
                public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                    Happened request, System.Threading.CancellationToken ct) =>
                    System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
            }
            """
        }, {
            "integration, handler form", "IIntegrationEvent",
            """
            [Elarion.Abstractions.Messaging.ConsumeEvent]
            public sealed class Consumer : Elarion.Abstractions.IHandler<Happened> {
                public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                    Happened request, System.Threading.CancellationToken ct) =>
                    System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
            }
            """
        }
    };

    [Theory]
    [MemberData(nameof(ConsumerForms))]
    public void Spec0088_FR018_TheDeliveryOfAnEvent_ResolvesTheConsumer_AndRecordsNoStanding(
        string form, string plane, string consumer) {
        var source = CreateSource($$"""
                                    namespace Sample.Events {
                                        public sealed record Happened(int Id) : Elarion.Abstractions.Messaging.{{plane}};

                                        {{consumer}}
                                    }
                                    """);

        var generated = AllGenerated(Generate(source));

        var invoke = generated.IndexOf("InvokeAsync = static", StringComparison.Ordinal);
        invoke.Should().BeGreaterThan(0, form);
        generated.IndexOf("serviceProvider.GetRequired", invoke, StringComparison.Ordinal).Should()
            .BeGreaterThan(invoke, form);
        generated.Should().NotContain("ApplicationCall", form);
    }

    // A method-form consumer has no pipeline, and a delivery has no user: what it sends through the handler sender runs,
    // since the handler's pipeline of an operation without a resource rule does not ask who may call (spec 0088, FR-007).
    [Fact]
    public async Task Spec0086_FR019_AMethodFormConsumer_SendsAnOperationInProcess_AsTheApplication_WithoutAUser() {
        var assembly = CompileRunnable(CreateSource("""
            namespace Sample.Events {
                public sealed record Touched(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                public sealed class Outcome { public string? Value { get; set; } }

                [Elarion.Abstractions.Operation("sample.touch")]
                public sealed class Touch : Elarion.Abstractions.IHandler<Touch.Command, Elarion.Abstractions.Result<string>> {
                    public sealed record Command : Elarion.Abstractions.ICommand;

                    public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result<string>> HandleAsync(
                        Command request, System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result<string>.Success("ran"));
                }

                [Elarion.Abstractions.Service]
                public sealed class TouchOnEvent(Elarion.Abstractions.IHandlerSender sender, Outcome outcome) {
                    [Elarion.Abstractions.Messaging.ConsumeEvent]
                    public async System.Threading.Tasks.Task OnTouched(Touched e, System.Threading.CancellationToken ct) {
                        var sent = await sender.SendAsync<Touch.Command, string>(new Touch.Command(), ct);
                        outcome.Value = sent.IsSuccess ? sent.Value : sent.Error!.Kind.ToString();
                    }
                }
            }
            """));
        var outcomeType = assembly.GetType("Sample.Events.Outcome")!;
        var outcome = Activator.CreateInstance(outcomeType)!;
        var services = new ServiceCollection()
            .AddLogging()
            .AddElarionClaimsCurrentUser()
            .AddElarionAuthorization()
            .AddElarionHandlerSender();
        services.AddSingleton(outcomeType, outcome);
        assembly.GetType("Sample.Events.GeneratedTestModuleElarionModuleServices")!
            .GetMethod("ConfigureDefaultServices", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var descriptor = provider.GetServices<EventSubscriptionDescriptor>()
            .Single(static d => d.EventType.Name == "Touched");
        var @event = Activator.CreateInstance(assembly.GetType("Sample.Events.Touched")!, 1)!;

        // The delivery has no user, as the job worker's and the in-memory bus's have none.
        await using (var scope = provider.CreateAsyncScope())
            await descriptor.InvokeAsync!(scope.ServiceProvider, @event, new TestEventContext(@event),
                TestContext.Current.CancellationToken);

        outcomeType.GetProperty("Value")!.GetValue(outcome).Should().Be("ran");
    }

    // Spec 0086, FR-020, as spec 0088, FR-015, keeps it: a consumer is no operation. Resolved by its type from outside a
    // delivery, it runs, as any handler that is no operation runs where the application sends it.
    [Fact]
    public async Task Spec0088_FR015_AConsumerResolvedOutsideADelivery_Runs_AsItDoesWhenDelivered() {
        var assembly = CompileRunnable(CreateSource("""
            namespace Sample.Events {
                public sealed record Touched(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                public sealed class Outcome { public int Runs { get; set; } }

                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public sealed class CountTouches(Outcome outcome) : Elarion.Abstractions.IHandler<Touched> {
                    public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                        Touched request, System.Threading.CancellationToken ct) {
                        outcome.Runs++;
                        return System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
                    }
                }
            }
            """));
        var outcomeType = assembly.GetType("Sample.Events.Outcome")!;
        var outcome = Activator.CreateInstance(outcomeType)!;
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(outcomeType, outcome);
        assembly.GetType("Sample.Events.GeneratedTestModuleElarionModuleServices")!
            .GetMethod("ConfigureDefaultServices", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var eventType = assembly.GetType("Sample.Events.Touched")!;
        var @event = Activator.CreateInstance(eventType, 1)!;
        var runs = outcomeType.GetProperty("Runs")!;

        await using (var scope = provider.CreateAsyncScope()) {
            var handlerType = typeof(Elarion.Abstractions.IHandler<,>).MakeGenericType(
                eventType, typeof(Elarion.Abstractions.Result<Elarion.Abstractions.Results.Unit>));
            // Keyed by the consumer's identity (ADR-0046), as the delivery resolves it.
            var consumer = scope.ServiceProvider.GetRequiredKeyedService(handlerType, "global::Sample.Events.CountTouches");
            var call = (System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result<Elarion.Abstractions.Results.Unit>>)handlerType.GetMethod("HandleAsync")!
                .Invoke(consumer, [@event, TestContext.Current.CancellationToken])!;
            var ran = await call;

            ran.IsSuccess.Should().BeTrue();
            runs.GetValue(outcome).Should().Be(1);
        }

        var descriptor = provider.GetServices<EventSubscriptionDescriptor>().Single(static d => d.EventType.Name == "Touched");
        await using (var scope = provider.CreateAsyncScope())
            await descriptor.InvokeAsync!(scope.ServiceProvider, @event, new TestEventContext(@event),
                TestContext.Current.CancellationToken);

        runs.GetValue(outcome).Should().Be(2);
    }

    // Spec 0088, FR-035: no transport reaches an event consumer, so [Operation] on one is an error at the attribute, which
    // says what to write instead. The consumer is still registered as a consumer, with no way in.
    [Theory]
    [InlineData("[Elarion.Abstractions.Operation]")]
    [InlineData("[Elarion.Abstractions.Operation(Transports = Elarion.Abstractions.OperationTransports.None)]")]
    public void Spec0088_FR035_AnEventConsumerThatIsAnOperation_IsAnError_AtTheAttribute(string operation) {
        var source = CreateSource($$"""
            namespace Sample.Events {
                public sealed record Touched(int Id) : Elarion.Abstractions.Messaging.IIntegrationEvent;

                {{operation}}
                [Elarion.Abstractions.Messaging.ConsumeEvent]
                public sealed class CountTouches : Elarion.Abstractions.IHandler<Touched> {
                    public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result> HandleAsync(
                        Touched request, System.Threading.CancellationToken ct) =>
                        System.Threading.Tasks.ValueTask.FromResult(Elarion.Abstractions.Result.Success());
                }
            }
            """);
        var ct = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "OperationOnEventConsumer",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: ct)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var run = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator(), new EventConsumerRegistrationGenerator())
            .RunGenerators(compilation, ct).GetRunResult();

        var diagnostic = run.Diagnostics.Should().ContainSingle(static d => d.Id == "ELAUTH022").Which;
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("CountTouches").And.Contain("[Operation]").And.Contain("IHandlerSender");
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length).Should()
            .StartWith("Elarion.Abstractions.Operation");
        var generated = string.Concat(run.GeneratedTrees.Select(tree => tree.GetText(ct).ToString()));
        generated.Should().NotContain("global::Elarion.Abstractions.IOperation<global::Sample.Events.Touched");
    }

    private sealed class TestEventContext(object message) : IEventContext {
        public Guid CorrelationId { get; } = Guid.CreateVersion7();

        public Guid? MessageId => null;

        public EventPlane Plane => EventPlane.Integration;

        public object Message => message;
    }

    private static Assembly CompileRunnable(string source) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "EventDeliverySample" + Guid.CreateVersion7().ToString("N"),
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new HandlerRegistrationGenerator().AsSourceGenerator(),
                new EventConsumerRegistrationGenerator().AsSourceGenerator(),
                new ModuleDefaultServicesGenerator().AsSourceGenerator()
            ],
            parseOptions: parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics,
            TestContext.Current.CancellationToken);
        diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        output.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        using var image = new MemoryStream();
        output.Emit(image, cancellationToken: TestContext.Current.CancellationToken).Success.Should().BeTrue();
        return Assembly.Load(image.ToArray());
    }

    private static string CreateSource(
        string testSource,
        bool wrapInModule = true) {
        // Consumers register only per module, so wrap the `Sample.Events` test namespace in a module by default.
        // Skip when the test already declares a module; tests asserting no-module behavior pass false.
        var moduleDeclaration = wrapInModule && !testSource.Contains("AppModule(")
            ? """
              namespace Sample.Events {
                  [Elarion.Abstractions.Modules.AppModule("Sample")]
                  public static class GeneratedTestModule { }
              }
              """
            : "";

        return $"""
                {moduleDeclaration}

                {testSource}
                """;
    }

    private static string AllGenerated(GeneratorDriverRunResult result) {
        return string.Concat(result.GeneratedTrees.Select(tree => tree.GetText().ToString()));
    }

    private static GeneratorDriverRunResult Generate(
        string source,
        bool assertGeneratedOutputCompiles = true,
        string[]? allowedDiagnosticIds = null) {
        var allowedIds = new HashSet<string>(allowedDiagnosticIds ?? []);
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var compilation = CSharpCompilation.Create(
            "EventConsumerRegistrationGeneratorTests",
            [syntaxTree],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        var driver = CSharpGeneratorDriver
            .Create(new EventConsumerRegistrationGenerator(), new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var generatorDiagnostics);
        var result = driver.GetRunResult();

        generatorDiagnostics.Concat(result.Diagnostics)
            .Where(d => d.Severity == DiagnosticSeverity.Error && !allowedIds.Contains(d.Id))
            .Should().BeEmpty();

        if (assertGeneratedOutputCompiles)
            outputCompilation.GetDiagnostics()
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
}
