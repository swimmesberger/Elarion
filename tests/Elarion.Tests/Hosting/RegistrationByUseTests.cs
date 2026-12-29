using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Webhooks;
using Elarion.Abstractions.Workflows;
using Elarion.Agents;
using Elarion.Agents.Operations;
using Elarion.AppPasswords;
using Elarion.Auditing.PostgreSql.Operations;
using Elarion.Connections;
using Elarion.Devices;
using Elarion.Devices.Operations;
using Elarion.Devices.Updates;
using Elarion.Devices.Updates.Operations;
using Elarion.Hosting;
using Elarion.Jobs.Operations;
using Elarion.Mail.Operations;
using Elarion.Messaging.InMemory;
using Elarion.Migrations;
using Elarion.Settings;
using Elarion.Settings.Operations;
using Elarion.Webhooks.Operations;
using Elarion.Workflows.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// Spec 0155: a reference makes a package's default available, and a use registers it. The hosts here have every package's default,
/// as an application that references all of them would, and say what they use.
/// </summary>
public sealed class RegistrationByUseTests {
    // Every default of every package the tests reference, which is every package.
    private static readonly IReadOnlyList<Action<IElarionBuilder>> AllDefaults = LoadDefaults();

    // What a host on PostgreSQL has with every package referenced and nothing used. A new entry needs a decision record
    // (ADR-0306, point 7).
    private static readonly string[] StreamsWithoutAUse = [
        // Cookies and antiforgery tokens use the key ring without Elarion seeing it (ADR-0306, point 7).
        "Elarion.DataProtection"
    ];

    private static readonly string[] HostedServicesWithoutAUse = [
        // The composition's own checks, and what UsePostgreSql brings.
        "ElarionStartCheck", "DatabaseStartWait", "PermissionGrantStartupCheck",
        // Warns a host that counts as the only node about a second one (ADR-0300): two questions, at the start and a minute later.
        "OtherNodesCheck",
        // Ends connections of people who are signed out; it asks nothing while no connection is open.
        "OpenSignIns",
        // The key ring (ADR-0306, point 7).
        "DataProtectionHostedService", "KeyRingStart",
        // ASP.NET Core's own, for health checks.
        "HealthCheckPublisherHostedService"
    ];

    // The streams each capability brings: its store's, and those of the layers it is built on.
    private static readonly Dictionary<ElarionCapability, string[]> Stores = new() {
        [ElarionCapability.Validation] = [],
        [ElarionCapability.Resilience] = [],
        [ElarionCapability.Transactions] = [],
        [ElarionCapability.Rpc] = [],
        [ElarionCapability.ProtectedColumns] = [],
        [ElarionCapability.RateLimiting] = [],
        [ElarionCapability.Idempotency] = ["Elarion.Idempotency"],
        [ElarionCapability.Auditing] = ["Elarion.Auditing"],
        [ElarionCapability.Queues] = ["Elarion.Queues"],
        [ElarionCapability.Journals] = ["Elarion.Queues", "Elarion.Journals"],
        [ElarionCapability.Jobs] = ["Elarion.Queues", "Elarion.Jobs"],
        [ElarionCapability.Workflows] = ["Elarion.Queues", "Elarion.Jobs", "Elarion.Workflows"],
        [ElarionCapability.DurableObjects] = ["Elarion.Queues", "Elarion.DurableObjects"],
        // A consumer needs the inbox on a bus that is not transactional, and which bus it is may be said later.
        [ElarionCapability.EventConsumers] = ["Elarion.Queues", "Elarion.Journals", "Elarion.Idempotency"],
        [ElarionCapability.IntegrationEvents] = ["Elarion.Queues", "Elarion.Journals"],
        [ElarionCapability.ClientCommands] = ["Elarion.Queues", "Elarion.ClientCommands"],
        [ElarionCapability.ClientCalls] = ["Elarion.Connections"],
        [ElarionCapability.Agents] = ["Elarion.Agents"],
        [ElarionCapability.Settings] = ["Elarion.Settings"],
        [ElarionCapability.AppPasswords] = ["Elarion.AppPasswords"],
        [ElarionCapability.ResourceGrants] = ["Elarion.ResourceGrants"],
        [ElarionCapability.Devices] = [
            "Elarion.Devices", "Elarion.Devices.Work", "Elarion.ClientCommands", "Elarion.Queues", "Elarion.Connections"
        ],
        [ElarionCapability.DeviceUpdates] = [
            "Elarion.Devices.Updates", "Elarion.Devices", "Elarion.Devices.Work", "Elarion.ClientCommands", "Elarion.Queues", "Elarion.Connections"
        ],
        [ElarionCapability.Mail] = ["Elarion.Queues", "Elarion.Mail"],
        [ElarionCapability.Webhooks] = ["Elarion.Queues", "Elarion.Webhooks"],
        // A webhook is taken once: its id is a key of the idempotency store.
        [ElarionCapability.WebhookReceivers] = ["Elarion.Queues", "Elarion.Idempotency"]
    };

    // The contracts of a store, each with the capabilities that stay away from it.
    private static readonly Dictionary<Type, ElarionCapability> Contracts = new() {
        [typeof(IIdempotencyStore)] = ElarionCapability.Idempotency,
        [typeof(IAuditTrail)] = ElarionCapability.Auditing,
        [typeof(IQueueStore)] = ElarionCapability.Queues,
        [typeof(IJournalStore)] = ElarionCapability.Journals,
        [typeof(IJobs)] = ElarionCapability.Jobs,
        [typeof(IWorkflows)] = ElarionCapability.Workflows,
        [typeof(IDurableObjects)] = ElarionCapability.DurableObjects,
        [typeof(IIntegrationEventBus)] = ElarionCapability.IntegrationEvents,
        [typeof(IClientCommands)] = ElarionCapability.ClientCommands,
        [typeof(IClientCallRelay)] = ElarionCapability.ClientCalls,
        [typeof(ISettingsStore)] = ElarionCapability.Settings,
        [typeof(IAppPasswordStore)] = ElarionCapability.AppPasswords,
        [typeof(IResourceGrantStore)] = ElarionCapability.ResourceGrants,
        [typeof(IDevices)] = ElarionCapability.Devices,
        [typeof(IDeviceReleases)] = ElarionCapability.DeviceUpdates,
        [typeof(IAgentSessionStore)] = ElarionCapability.Agents,
        [typeof(IMailer)] = ElarionCapability.Mail,
        [typeof(IWebhookPublisher)] = ElarionCapability.Webhooks
    };

    // A service of a battery beside its store, which a host may bring on its own.
    private static readonly (Type Contract, ElarionCapability Capability)[] BesideTheStore = [
        (typeof(IServiceAccountStore), ElarionCapability.AppPasswords),
        (typeof(IResourceAuthorizer), ElarionCapability.ResourceGrants),
        (typeof(IClientCommandInbox), ElarionCapability.ClientCommands),
        .. from contract in new[] { typeof(IDeviceCredentials), typeof(IDeviceConfigurations), typeof(IDeviceCommands), typeof(IDeviceCalls) }
           from capability in new[] { ElarionCapability.Devices, ElarionCapability.DeviceUpdates }
           select (contract, capability),
        (typeof(IDeviceUpdates), ElarionCapability.DeviceUpdates)
    ];

    // Public services of a battery that name no capability, because application code does not reach the battery through them.
    private static readonly Dictionary<string, string[]> WithoutACapability = new() {
        ["The application implements or registers them, and the battery reads them all."] = [
            "IQueueHandlerSource", "QueueHandlerDescriptor", "IJobDescriptorSource", "IJournalConsumerSource", "JournalDescriptor", "IJobParentObserver",
            "IClientConnectionObserver", "IAgentApprovalPolicy", "IVariableSource", "ElarionCapabilityUse",
            "IMailAccounts", "IWebhookSources", "WebhookReceiverDescriptor"
        ],
        ["A test drives the battery with them, on a host that has it."] = [
            "IQueueTestSupport", "IJournalTestSupport", "IJobTestSupport", "IEventTestSupport", "IMailTestSupport", "IWebhookTestSupport", "IWebhookReceivers"
        ],
        ["Part of an audited handler, which is a use already."] = ["IAuditScope", "AuditScope"],
        ["Options the host sets."] = [
            "IdempotencyPurgeOptions", "AuditRetentionOptions", "ClientCommandsOptions", "AgentsOptions", "CopilotAgentOptions",
            "ElarionConnectionsOptions", "SettingsOptions", "DeviceOptions", "DeviceUpdateOptions", "WebhooksOptions", "WebhookReceiversOptions"
        ],
        ["The connections of the host's transports, which register them: a store is needed for calls only."] = [
            "IClientConnectionRegistry", "ClientConnectionEventBridge", "IClientCallReceiver", "IClientCallRelay"
        ],
        ["The parts of the agents' own module and endpoints."] = [
            "AgentCaller", "AgentInterruptBroker", "AgentRuns", "AgentToolCatalog", "AgentToolInvoker", "AgentTurnHost"
        ],
                ["Generated code and endpoints read them, never a type of the application."] = ["ElarionOperationsMap", "OperationDispatcher", "IResiliencePolicyCatalog"]
    };

    public static TheoryData<ElarionCapability> Capabilities => [.. Stores.Keys];

    public static TheoryData<Type> StoreContracts => [.. Contracts.Keys];

    public static TheoryData<Type, ElarionCapability> ContractsBesideTheStore => new(BesideTheStore);

    [Fact]
    public void Spec0155_FR001_FR011_AHostThatUsesNothing_HasNoTableAndNoWorker_OfAReferencedPackage() {
        using var host = Build(static _ => { });

        Streams(host).Should().BeEquivalentTo(StreamsWithoutAUse);
        HostedServices(host).Should().BeEquivalentTo(HostedServicesWithoutAUse);
    }

    [Fact]
    public void EachCapability_IsListedHere_ExceptTheFlags_WhichAModuleDeclares() {
        Stores.Keys.Should().BeEquivalentTo(Enum.GetValues<ElarionCapability>().Except([ElarionCapability.FeatureFlags]));
    }

    [Theory]
    [MemberData(nameof(Capabilities))]
    public void Spec0155_FR001_FR003_AStatedUse_RegistersItsStore_AndWhatThatIsBuiltOn(ElarionCapability capability) {
        using var host = Build(elarion => State(elarion, capability));

        Streams(host).Should().BeEquivalentTo(StreamsWithoutAUse.Concat(Stores[capability]));
    }

    [Fact]
    public void Spec0155_FR003_WhatTheBuildCannotSee_IsThereOnceTheHostStatesIt() {
        // A minimal API that takes IJobs: a parameter of a lambda.
        using var silent = Build(static _ => { });
        using var stated = Build(static elarion => elarion.DeclareUse(ElarionCapability.Jobs));

        using var without = silent.Services.CreateScope();
        using var with = stated.Services.CreateScope();
        without.ServiceProvider.GetService<IJobs>().Should().BeNull();
        with.ServiceProvider.GetService<IJobs>().Should().NotBeNull();
    }

    // The in-memory bus is in Elarion, which every host has, and it loses events when the process ends. So a host that publishes events and has
    // no durable bus gets none, not this one, until it says so.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Spec0154_FR004_TheInMemoryBus_IsThereOnlyWhenTheHostNamesIt(bool isNamed) {
        var services = Compose(elarion => {
            State(elarion, ElarionCapability.IntegrationEvents);
            if (isNamed) elarion.Services.AddElarionInMemoryEventBus();
        }, inMemory: true).Services;

        Type[] expected = isNamed ? [typeof(InMemoryIntegrationEventBus)] : [];
        services.Where(static service => service.ServiceType == typeof(IIntegrationEventBus))
            .Select(static service => service.ImplementationType).Should().Equal(expected);
        services.Any(static service => service.ServiceType == typeof(EventDispatchPump)).Should().Be(isNamed);
    }

    [Theory]
    [MemberData(nameof(Capabilities))]
    public void Spec0155_FR009_TheOrderOfThePackages_ChangesNothing(ElarionCapability capability) {
        var forward = Compose(elarion => State(elarion, capability));
        var backward = Compose(elarion => State(elarion, capability), reversed: true);

        Describe(backward).Should().Equal(Describe(forward));
    }

    [Fact]
    public void Spec0155_FR009_TheOrderOfThePackages_ChangesNothing_WithEverythingUsed() {
        var forward = Compose(StateAll);
        var backward = Compose(StateAll, reversed: true);

        Describe(backward).Should().Equal(Describe(forward));

        static void StateAll(IElarionBuilder elarion) {
            foreach (var capability in Stores.Keys) State(elarion, capability);
        }
    }

    [Theory]
    [MemberData(nameof(StoreContracts))]
    public void Spec0155_FR013_AStoreTheHostRegisteredBefore_Stays_WithoutATableBesideIt(Type contract) {
        var capability = Contracts[contract];
        var own = new ServiceDescriptor(contract, static _ => throw new NotSupportedException(),
            // The agents' turns outlive a request.
            contract == typeof(IAgentSessionStore) ? ServiceLifetime.Singleton : ServiceLifetime.Scoped);
        foreach (var reversed in new[] { false, true }) {
            using var host = Compose(elarion => State(elarion, capability), reversed, services => services.Add(own)).Build();

            Streams(host).Should().NotContain("Elarion." + capability switch {
                ElarionCapability.IntegrationEvents => "Journals",
                ElarionCapability.ClientCalls => "Connections",
                ElarionCapability.DeviceUpdates => "Devices.Updates",
                _ => capability.ToString()
            });
            using var scope = host.Services.CreateScope();
            var resolve = () => scope.ServiceProvider.GetRequiredService(contract);
            resolve.Should().Throw<NotSupportedException>("the host's own registration is the one that answers");
        }
    }

    [Theory]
    [MemberData(nameof(ContractsBesideTheStore))]
    public void Spec0155_FR013_AServiceTheHostRegisteredBefore_Stays_BesideTheStoreOfTheBattery(Type contract, ElarionCapability capability) {
        var own = new ServiceDescriptor(contract, static _ => throw new NotSupportedException(), ServiceLifetime.Scoped);
        foreach (var reversed in new[] { false, true }) {
            using var host = Compose(elarion => State(elarion, capability), reversed, services => services.Add(own)).Build();

            Streams(host).Should().BeEquivalentTo(StreamsWithoutAUse.Concat(Stores[capability]));
            using var scope = host.Services.CreateScope();
            var resolve = () => scope.ServiceProvider.GetServices(contract);
            resolve.Should().Throw<NotSupportedException>("the host's own registration is the one that answers");
        }
    }

    [Fact]
    public async Task WhatTheFrameworkStandsInWith_GivesWayToTheDatabase_AlsoWhenTheHostAskedForItBefore() {
        foreach (var reversed in new[] { false, true }) {
            using var host = Compose(static elarion => {
                State(elarion, ElarionCapability.Agents);
                State(elarion, ElarionCapability.ResourceGrants);
            }, reversed, static services => services.AddElarionAuthorization().AddElarionAgents(new AgentsOptions(), Path.GetTempPath())).Build();

            await using var scope = host.Services.CreateAsyncScope();
            scope.ServiceProvider.GetServices<IAgentSessionStore>().Should().ContainSingle().Which.GetType().Name.Should().Be("PostgreSqlAgentSessionStore");
            scope.ServiceProvider.GetServices<IResourceAuthorizer>().Should().ContainSingle().Which.GetType().Name.Should()
                .Be("PostgreSqlGrantResourceAuthorizer");
        }
    }

    [Fact]
    public void Spec0155_FR014_EachContractOfABattery_NamesItsCapability() {
        var known = WithoutACapability.Values.SelectMany(static names => names).ToHashSet(StringComparer.Ordinal);
        var framework = Services(Compose(static _ => { }));

        var unnamed = Stores.Keys
            .SelectMany(capability => Services(Compose(elarion => State(elarion, capability))))
            .Except(framework)
            .Where(static type => type.IsVisible && type.GetCustomAttribute<UsesCapabilityAttribute>() is null)
            // Public for the framework's own packages only.
            .Where(static type => type.GetCustomAttribute<EditorBrowsableAttribute>() is not { State: EditorBrowsableState.Never })
            .Select(static type => type.Name)
            .Distinct()
            .Except(known);

        unnamed.Should().BeEmpty("[UsesCapability] says what a type that injects it uses");

        static HashSet<Type> Services(HostApplicationBuilder builder) {
            return builder.Services
                .Where(static descriptor => !descriptor.IsKeyedService
                                            && descriptor.ServiceType.Assembly.GetName().Name!.StartsWith("Elarion", StringComparison.Ordinal))
                .Select(static descriptor => descriptor.ServiceType.IsGenericType
                    ? descriptor.ServiceType.GetGenericTypeDefinition()
                    : descriptor.ServiceType)
                .ToHashSet();
        }
    }

    [Theory]
    [MemberData(nameof(Capabilities))]
    public void Spec0155_FR006_TheContractARefusalNames_IsOneAPackageRegisters(ElarionCapability capability) {
        if (ElarionComposition.ProviderOf(capability) is not { } provider) return;

        Compose(elarion => State(elarion, capability)).Services
            .Should().Contain(descriptor => descriptor.ServiceType.FullName == provider.Contract);
    }

    // The module of a battery operates it: a host that composes the module uses the battery, and no other store.
    [Fact]
    public void Spec0155_FR002_AModuleOfABattery_UsesItsBattery_AndNoOther() {
        UsesOf(JobsModuleElarionModuleServices.RecordUses).Should().BeEquivalentTo([ElarionCapability.Jobs, ElarionCapability.Queues]);
        UsesOf(WorkflowsModuleElarionModuleServices.RecordUses).Should().BeEquivalentTo([ElarionCapability.Workflows, ElarionCapability.Jobs]);
        UsesOf(SettingsModuleElarionModuleServices.RecordUses).Should().BeEquivalentTo([ElarionCapability.Settings]);
        UsesOf(AuditTrailModuleElarionModuleServices.RecordUses).Should().BeEquivalentTo([ElarionCapability.Auditing]);
        UsesOf(DevicesModuleElarionModuleServices.RecordUses).Should().BeEquivalentTo([ElarionCapability.Devices]);
        UsesOf(DeviceUpdatesModuleElarionModuleServices.RecordUses).Should().BeEquivalentTo([ElarionCapability.DeviceUpdates]);
        UsesOf(AgentsModuleElarionModuleServices.RecordUses).Should().BeEquivalentTo([ElarionCapability.Agents]);
        UsesOf(MailModuleElarionModuleServices.RecordUses).Should().BeEquivalentTo([ElarionCapability.Mail, ElarionCapability.Queues]);
        UsesOf(WebhooksModuleElarionModuleServices.RecordUses).Should().BeEquivalentTo([ElarionCapability.Webhooks, ElarionCapability.Queues]);

        static IEnumerable<ElarionCapability> UsesOf(Action<IServiceCollection, bool> record) {
            var on = Recorded(record, false);
            var off = Recorded(record, true);
            on.Should().NotBeEmpty().And.AllSatisfy(static use => use.IsModuleSwitchedOff.Should().BeFalse());
            off.Should().Equal(on.Select(static use => use with { IsModuleSwitchedOff = true }));
            return on.Where(static use => use.IsRequired && Stores[use.Capability].Length > 0).Select(static use => use.Capability).Distinct();
        }

        static List<ElarionCapabilityUse> Recorded(Action<IServiceCollection, bool> record, bool isSwitchedOff) {
            var services = new ServiceCollection();
            record(services, isSwitchedOff);
            return services.Select(static descriptor => descriptor.ImplementationInstance).OfType<ElarionCapabilityUse>().ToList();
        }
    }

    private static void State(IElarionBuilder elarion, ElarionCapability capability) {
        elarion.DeclareUse(capability);
        // The agents call the operations the host maps.
        if (capability == ElarionCapability.Agents) elarion.Services.AddSingleton(new OperationDispatcher());
    }

    private static IHost Build(Action<IElarionBuilder> use) {
        return Compose(use).Build();
    }

    private static HostApplicationBuilder Compose(Action<IElarionBuilder> use, bool reversed = false, Action<IServiceCollection>? before = null,
        bool inMemory = false) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Services.AddLogging().AddRouting();
        before?.Invoke(builder.Services);
        ElarionComposition.Compose(builder, elarion => _ = inMemory ? elarion.UseInMemory() : elarion.UsePostgreSql("Host=unused"), elarion => {
            use(elarion);
            foreach (var register in reversed ? AllDefaults.Reverse() : AllDefaults) register(elarion);
        }, static (services, _) => services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }));
        return builder;
    }

    private static IEnumerable<string> Streams(IHost host) {
        return host.Services.GetServices<MigrationStream>().Select(static stream => stream.Name);
    }

    private static IEnumerable<string> HostedServices(IHost host) {
        return host.Services.GetServices<IHostedService>().Select(static service => service.GetType().Name);
    }

    private static IEnumerable<string> Describe(HostApplicationBuilder builder) {
        return builder.Services
            .Select(static descriptor => $"{descriptor.ServiceType} {descriptor.ServiceKey} {descriptor.Lifetime} " + (descriptor.IsKeyedService
                ? descriptor.KeyedImplementationType?.ToString() ?? descriptor.KeyedImplementationInstance?.ToString() ?? descriptor.KeyedImplementationFactory!.Method.ToString()
                : descriptor.ImplementationType?.ToString() ?? descriptor.ImplementationInstance?.ToString() ?? descriptor.ImplementationFactory!.Method.Name))
            .Order(StringComparer.Ordinal);
    }

    private static IReadOnlyList<Action<IElarionBuilder>> LoadDefaults() {
        return Directory.GetFiles(AppContext.BaseDirectory, "Elarion*.dll")
            .Where(static file => !Path.GetFileName(file).StartsWith("Elarion.Tests", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(static file => Assembly.Load(AssemblyName.GetAssemblyName(file)))
            .SelectMany(static assembly => assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Where(static metadata => metadata.Key == IElarionPackageDefaults.ManifestKey)
                .Select(metadata => assembly.GetType(metadata.Value!["global::".Length..], true)!))
            .Select(static type => type.GetMethod(nameof(IElarionPackageDefaults.Register), [typeof(IElarionBuilder)])!
                .CreateDelegate<Action<IElarionBuilder>>())
            .ToList();
    }
}
