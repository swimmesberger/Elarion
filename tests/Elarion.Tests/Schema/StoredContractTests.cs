using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Settings;
using Elarion.Abstractions.Validation;
using Elarion.Abstractions.Workflows;
using Elarion.ClientCommands;
using Elarion.Devices;
using Elarion.DurableObjects;
using Elarion.Idempotency;
using Elarion.Jobs;
using Elarion.Journals;
using Elarion.Messaging.Journals;
using Elarion.Queues;
using Elarion.Schema;
using Elarion.Settings;
using Elarion.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Schema;

/// <summary>
/// Spec 0161, FR-006 and FR-007: what each store names, and the description the build writes of it.
/// </summary>
public sealed class StoredContractTests {
    [Fact]
    public void Spec0161_FR006_TheDescription_HoldsEachContractWithItsFormerNamesItsModuleAndItsPayload() {
        var document = Describe(
            new StoredContract { Kind = StoredContractKinds.Settings, Name = "billing.days", PayloadType = typeof(int) },
            new StoredContract { Kind = "drafts", Name = "invoice", PayloadType = typeof(Payload) },
            new StoredContract { Kind = StoredContractKinds.Jobs, Name = "b.send", Module = "B", PayloadType = typeof(Payload), IsHandled = true },
            new StoredContract { Kind = StoredContractKinds.Jobs, Name = "a.send", Aliases = ["a.mail"], PayloadType = typeof(Payload) },
            new StoredContract { Kind = StoredContractKinds.Consumers, Name = "a.reader" },
            new StoredContract {
                Kind = StoredContractKinds.ClientCommands, Name = "a.update", PayloadType = typeof(Payload), ResultType = typeof(Payload)
            });

        document.Select(static entry => entry.Key).Should()
            .Equal("$schema", "title", "jobs", "settings", "consumers", "clientCommands", "drafts");
        document["jobs"]!.AsObject().Select(static entry => entry.Key).Should().Equal("a.send", "b.send");
        var mail = document["jobs"]!["a.send"]!;
        mail["aliases"]!.ToJsonString().Should().Be("""["a.mail"]""");
        mail["module"]!.GetValue<string>().Should().Be("Tests", "its store names none and the assembly has one module");
        document["jobs"]!["b.send"]!["module"]!.GetValue<string>().Should().Be("B");
        document["consumers"]!["a.reader"]!.ToJsonString().Should().Be("{}");
        document["settings"]!["billing.days"]!["payload"]!.ToJsonString().Should().Be("""{"type":"integer","format":"int32"}""");
        // What this build reads: a whole number that is missing is filled in. What a client is told is always written whole.
        mail["payload"]!["x-elarion-reader-fills"]!.ToJsonString().Should().Be("""["count"]""");
        document["clientCommands"]!["a.update"]!["payload"]!.AsObject().ContainsKey("x-elarion-reader-fills").Should().BeFalse();
        document["clientCommands"]!["a.update"]!["result"]!.AsObject().ContainsKey("x-elarion-reader-fills").Should().BeTrue();
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void Spec0161_FR001_APayloadIsValidated_WhenAHandlerGetsItAndTheHostValidates(bool handled, bool validator, bool validated) {
        var services = new ServiceCollection();
        if (validator) services.AddSingleton<IRequestValidator>(static _ => throw new InvalidOperationException("Not asked for."));

        var job = Describe(services,
            new StoredContract { Kind = "jobs", Name = "a", PayloadType = typeof(Payload), IsHandled = handled })["jobs"]!["a"]!;

        (job["validated"]?.GetValue<bool>() ?? false).Should().Be(validated);
    }

    [Fact]
    public void TheNameOfANestedCommand_IsReadableInTheFile() {
        var json = Generate(new ServiceCollection(),
            new StoredContract { Kind = StoredContractKinds.IdempotencyKeys, Name = IdempotencyStoredContracts.NameOf(typeof(Pay.Command)) });

        json.Should().Contain("\"Elarion.Tests.Schema.StoredContractTests+Pay+Command\": {}");
    }

    [Fact]
    public void ANameThatIsDeclaredTwice_FailsTheBuild() {
        var act = () => Describe(new StoredContract { Kind = "jobs", Name = "a" }, new StoredContract { Kind = "jobs", Name = "a" });

        act.Should().Throw<InvalidOperationException>().WithMessage("The stored contract 'a' of the kind 'jobs' is declared twice.*");
    }

    [Theory]
    [InlineData("title")]
    [InlineData("$schema")]
    [InlineData("My drafts")]
    public void AKindThatIsNoWord_FailsTheBuild(string kind) {
        var act = () => Describe(new StoredContract { Kind = kind, Name = "a" });

        act.Should().Throw<InvalidOperationException>().WithMessage($"The stored contract 'a' has the kind '{kind}'.*");
    }

    [Fact]
    public void APayloadThatCannotBeDescribed_NamesTheContract() {
        // Without a reflection fallback, a type no generated JSON context lists.
        using var provider = new ServiceCollection().AddElarionJson()
            .AddSingleton<IStoredContracts>(new Store([new StoredContract { Kind = "jobs", Name = "a", PayloadType = typeof(Payload) }]))
            .BuildServiceProvider();

        var act = () => StoredContractSchemaExporter.Generate(provider);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("The stored contract 'a' of the kind 'jobs' has the payload 'Elarion.Tests.Schema.StoredContractTests+Payload'*");
    }

    [Fact]
    public void Spec0161_FR006_Jobs() {
        Names(new JobStoredContracts([
            new JobDescriptor {
                Name = "a.send", Aliases = ["a.mail"], Module = "A", HandlerType = typeof(object), CommandType = typeof(Payload),
                Serialize = static (_, _) => "", Deserialize = static (_, _) => "", DispatchAsync = static (_, _, _) => default
            }
        ])).Should().Equal("jobs a.send (a.mail) Payload handled");
    }

    [Fact]
    public void Spec0161_FR006_Messages_WithoutThoseTheFrameworkSendsItself() {
        Names(new QueueStoredContracts([
            new QueueHandlerDescriptor { Name = "a.print", Aliases = ["a.paper"], MessageType = typeof(Payload) },
            new QueueHandlerDescriptor { Name = "a.export", MessageType = typeof(Payload), Outside = true },
            new QueueHandlerDescriptor { Name = "a.print.dead", DeadOf = "a.print" }
        ])).Should().Equal("messages a.print (a.paper) Payload handled", "messages a.export () Payload");
    }

    [Fact]
    public void Spec0161_FR006_EntriesIntegrationEventsAndConsumers() {
        var orders = new JournalDescriptor {
            Name = "orders",
            Entries = [
                Entry("placed", typeof(Payload), "made"),
                Entry("shipped", typeof(Shipped))
            ]
        };
        var events = new EventCatalog([Consumer<Paid>("a.onPaid", handler: true), Consumer<Paid>("a.alsoPaid"), Consumer<Refunded>("a.onRefunded"),
            Consumer<Shipped>("a.onShipped")], [orders]);
        var journals = new JournalCatalog([orders, new JournalDescriptor { Name = "events" }], [
            new JournalConsumerDescriptor {
                Name = "a.reader", Aliases = ["a.old"], Journal = "orders", OpenAsync = static (_, _, _) => default,
                DispatchAsync = static (_, _, _) => default
            }
        ], []);

        Names(new JournalStoredContracts(journals)).Should().Equal(
            "entries orders/placed (orders/made) Payload handled", "entries orders/shipped () Shipped handled", "consumers a.reader (a.old)");
        Names(new EventStoredContracts(events)).Should().Equal(
            "entries events/Elarion.Tests.Schema.StoredContractTests+Paid () Paid handled",
            "entries events/refunded (events/returned) Refunded");

        static JournalEntryType Entry(string name, Type type, params string[] aliases) {
            return new JournalEntryType {
                Name = name, Aliases = aliases, Type = type, Serialize = static (_, _) => "", Deserialize = static (_, _) => ""
            };
        }

        static EventSubscriptionDescriptor Consumer<TEvent>(string name, bool handler = false) {
            return new EventSubscriptionDescriptor {
                Name = name, EventType = typeof(TEvent), Plane = EventPlane.Integration,
                ServiceType = handler ? typeof(IHandler<TEvent, Result>) : typeof(StoredContractTests),
                InvokeAsync = static (_, _, _, _) => default
            };
        }
    }

    [Fact]
    public void Spec0161_FR006_WorkflowsAndTheirSignals() {
        var catalog = new WorkflowCatalog([
            new WorkflowDescriptor {
                Name = "a.approve", Aliases = ["a.accept"], Module = "A", WorkflowType = typeof(StoredContractTests), InputType = typeof(Payload),
                SerializeInput = static (_, _) => "", DeserializeInput = static (_, _) => "",
                Signals = [new Signal<Paid>("paid")], RunAsync = static (_, _) => default
            }
        ]);

        Names(new WorkflowStoredContracts(catalog)).Should()
            .Equal("workflows a.approve (a.accept) Payload", "signals a.approve/paid (a.accept/paid) Paid");
    }

    [Fact]
    public void Spec0161_FR006_SettingsWithTheirModule() {
        var options = new SettingDefinitionOptions();
        var own = new SettingDefinition<int>("billing.days", options, 14);
        var moduled = new SettingDefinition<Payload>("clients.layout", options);
        ModuleSettingDefinitions[] modules = [new("Clients", [moduled])];
        var settings = new SettingsOptions();
        settings.AddDefinitions([own]);

        var contracts = new SettingStoredContracts(new SettingDefinitionCatalog(settings, modules), modules);

        Names(contracts).Should().Equal("settings billing.days () Int32", "settings clients.layout () Payload");
        contracts.Contracts.Select(static contract => contract.Module).Should().Equal(null, "Clients");
    }

    [Fact]
    public void Spec0161_FR006_TheKeysOfIdempotentCommands() {
        var services = new ServiceCollection();
        foreach (var (handler, request) in new[] {
                     (typeof(Pay), typeof(Pay.Command)), (typeof(Finalise), typeof(Finalise.Command)), (typeof(Look), typeof(Look.Query)),
                     // Two routes to one operation share its keys, and it is one contract.
                     (typeof(Approve), typeof(Approve.Command)), (typeof(StoredContractTests), typeof(Payload))
                 })
            services.AddKeyedSingleton<HandlerMetadata>(request, (_, _) => new HandlerMetadata(handler, request, typeof(Result)));
        services.AddElarionIdempotency();
        using var provider = services.BuildServiceProvider();

        Names(provider.GetServices<IStoredContracts>().Single()).Order(StringComparer.Ordinal).Should().Equal(
            $"idempotencyKeys {typeof(Pay.Command).FullName} ()", "idempotencyKeys invoices.finalise ()");
    }

    [Fact]
    public void Spec0161_FR006_ClientCommands_AndThoseOfDevicesUnderTheirKind() {
        Names(new ClientCommandStoredContracts([
            new ClientCommandDescriptor {
                Name = "kiosk.update", Type = typeof(Payload), ResultType = typeof(Paid), Expires = TimeSpan.FromHours(1), RunsFor = TimeSpan.FromHours(1)
            }
        ])).Should().Equal("clientCommands kiosk.update () Payload brings Paid");
        Names(new DeviceCommandStoredContracts([
            new DeviceCommandDescriptor {
                Name = "restart", Kind = "gateway", Type = typeof(Payload), Expires = TimeSpan.FromHours(1), RunsFor = TimeSpan.FromHours(1)
            }
        ])).Should().Equal("clientCommands gateway/restart () Payload");
    }

    [Fact]
    public void Spec0161_FR006_TheStatesOfDurableObjects() {
        var cart = new DurableObjectDescriptor<string, Payload> {
            Name = "shop.cart", Module = "Shop", ObjectType = typeof(StoredContractTests), InterfaceType = typeof(IDisposable), Methods = [],
            Create = static (_, _) => throw new NotSupportedException(), StateJson = static _ => throw new NotSupportedException(),
            CreateHandle = static (_, _) => throw new NotSupportedException()
        };

        Names(new DurableObjectStoredContracts(new DurableObjectCatalog([cart]))).Should().Equal("objects shop.cart () Payload");
    }

    private static IEnumerable<string> Names(IStoredContracts store) {
        return store.Contracts.Select(static contract => $"{contract.Kind} {contract.Name} ({string.Join(", ", contract.Aliases)})"
                                                         + (contract.PayloadType is { } payload ? $" {payload.Name}" : "")
                                                         + (contract.ResultType is { } result ? $" brings {result.Name}" : "")
                                                         + (contract.IsHandled ? " handled" : ""));
    }

    private static JsonObject Describe(params StoredContract[] contracts) {
        return Describe(new ServiceCollection(), contracts);
    }

    private static JsonObject Describe(ServiceCollection services, params StoredContract[] contracts) {
        return JsonNode.Parse(Generate(services, contracts))!.AsObject();
    }

    private static string Generate(ServiceCollection services, params StoredContract[] contracts) {
        services.ConfigureElarionJson(static json => json.EnableReflectionFallback = true);
        services.AddElarionJson();
        services.AddSingleton<IStoredContracts>(new Store(contracts));
        using var provider = services.BuildServiceProvider();
        return StoredContractSchemaExporter.Generate(provider,
            new Dictionary<string, string> { [typeof(Payload).Assembly.GetName().Name!] = "Tests" });
    }

    private sealed class Store(IReadOnlyList<StoredContract> contracts) : IStoredContracts {
        public IReadOnlyList<StoredContract> Contracts => contracts;
    }

    public sealed record Payload([property: StringLength(20)] string Id) {
        public int Count { get; init; }
    }

    public sealed record Paid(string Id) : IIntegrationEvent;

    [JournalEntry("refunded", Aliases = ["returned"])]
    public sealed record Refunded(string Id) : IIntegrationEvent;

    public sealed record Shipped(string Id) : IIntegrationEvent;

    [Idempotent]
    private sealed class Pay {
        public sealed record Command : ICommand;
    }

    [Idempotent(Operation = "invoices.finalise")]
    private sealed class Finalise {
        public sealed record Command : ICommand;
    }

    [Idempotent(Operation = "invoices.finalise")]
    private sealed class Approve {
        public sealed record Command : ICommand;
    }

    // Without effect: a query changes nothing.
    [Idempotent]
    private sealed class Look {
        public sealed record Query : IQuery;
    }
}
