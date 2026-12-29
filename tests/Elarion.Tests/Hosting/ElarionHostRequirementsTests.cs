using AwesomeAssertions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Queues;
using Elarion.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// A composed module's host requirements (spec 0055, FR-009, FR-010): its required ports and the providers of the
/// capabilities its handlers use, read from the host's registrations before a provider is built, and the same list the
/// start check refuses on.
/// </summary>
public sealed class ElarionHostRequirementsTests {
    public interface IWorkerDirectory;

    public interface IClock;

    private sealed class StaffDirectory : IWorkerDirectory;

    private sealed class Trail : IAuditTrail {
        public ValueTask<AuditRecordDurability> RecordAsync(Func<AuditRecord> buildRecord, CancellationToken cancellationToken) {
            throw new NotSupportedException();
        }

        public ValueTask RecordDetachedAsync(AuditRecord record, CancellationToken cancellationToken) {
            throw new NotSupportedException();
        }
    }

    [Fact]
    public void AModulesRequirements_AreItsPorts_ThenItsCapabilities_InOrder() {
        var builder = Compose(elarion => {
            Use(elarion, ElarionCapability.Auditing, "RemoveItem");
            Use(elarion, ElarionCapability.Auditing, "AddItem");
            Use(elarion, ElarionCapability.Validation, "ListItems");
            elarion.RequirePort("Items", typeof(IWorkerDirectory));
            elarion.RequirePort("Items", typeof(IClock));
        });

        var requirements = ElarionHostRequirements.Of(builder.Services, "Items");

        requirements.Select(static r => r.Service).Should().Equal("IClock", "IWorkerDirectory", "IAuditTrail", "IRequestValidator");
        requirements[0].Should().BeEquivalentTo(new {
            Module = "Items", Kind = ElarionHostRequirementKind.RequiredPort, Reason = "required port",
            Remedy = "register exactly one implementation", IsProvided = false
        });
        requirements[2].Should().BeEquivalentTo(new {
            Kind = ElarionHostRequirementKind.Capability, Capability = ElarionCapability.Auditing,
            Handlers = new[] { "RemoveItem", "AddItem" }, Reason = "[Auditable] handlers: RemoveItem, AddItem",
            Remedy = "reference Elarion.Auditing, and run the host on PostgreSQL (UsePostgreSql)", IsProvided = false
        });
    }

    [Fact]
    public void ARequirementTheHostRegisters_IsProvided_NamingItsImplementation() {
        var builder = Compose(elarion => {
            Use(elarion, ElarionCapability.Auditing, "AddItem");
            elarion.RequirePort("Items", typeof(IWorkerDirectory));
        });
        builder.Services.AddSingleton<IWorkerDirectory, StaffDirectory>();
        builder.Services.AddSingleton<IAuditTrail, Trail>();

        var requirements = ElarionHostRequirements.Of(builder.Services, "Items");

        requirements.Should().AllSatisfy(static r => r.IsProvided.Should().BeTrue());
        requirements.Select(static r => r.Implementations.Single()).Should().Equal("StaffDirectory", "Trail");
        builder.Build().Dispose();
    }

    [Fact]
    public void ARequiredPortWithTwoImplementations_IsNotProvided() {
        var builder = Compose(elarion => elarion.RequirePort("Items", typeof(IWorkerDirectory)));
        builder.Services.AddSingleton<IWorkerDirectory, StaffDirectory>();
        builder.Services.AddSingleton<IWorkerDirectory, StaffDirectory>();

        ElarionHostRequirements.Of(builder.Services, "Items").Single().IsProvided.Should().BeFalse();
    }

    [Fact]
    public void TheDatabaseAndADeclaredFlag_AreNotListed_AnUndeclaredFlagIs() {
        var builder = Compose(elarion => {
            Use(elarion, ElarionCapability.Transactions, "AddItem");
            Use(elarion, ElarionCapability.FeatureFlags, "AddItem");
        });

        ElarionHostRequirements.Of(builder.Services, "Items").Select(static r => r.Capability)
            .Should().Equal(ElarionCapability.FeatureFlags);
    }

    [Fact]
    public void AnotherModulesRequirements_AreNotListed_AndAllModulesAreListedByModule() {
        var builder = Compose(elarion => {
            elarion.RequirePort("Payroll", typeof(IClock));
            elarion.RequirePort("Items", typeof(IWorkerDirectory));
        });

        ElarionHostRequirements.Of(builder.Services, "Items").Should().ContainSingle()
            .Which.Service.Should().Be(nameof(IWorkerDirectory));
        ElarionHostRequirements.Of(builder.Services, "Nobody").Should().BeEmpty();
        ElarionHostRequirements.Of(builder.Services).Select(static r => r.Module).Should().Equal("Items", "Payroll");
    }

    [Fact]
    public void TheStartCheck_RefusesWhatTheListSaysIsNotProvided() {
        var builder = Compose(elarion => {
            Use(elarion, ElarionCapability.Auditing, "AddItem");
            Use(elarion, ElarionCapability.Auditing, "RemoveItem");
            elarion.RequirePort("Items", typeof(IWorkerDirectory));
        });
        var missing = ElarionHostRequirements.Of(builder.Services, "Items").Where(static r => !r.IsProvided).ToList();

        var act = () => builder.Build();

        missing.Should().HaveCount(2);
        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain(
            "Handler AddItem of module Items (and 1 more) is [Auditable], and no IAuditTrail is registered: reference Elarion.Auditing, and run the host on PostgreSQL (UsePostgreSql).");
        message.Should().Contain("Module Items requires IWorkerDirectory, and no implementation is registered.");
    }

    [Fact]
    public void AnOptionalUse_IsNoRequirement_SoAHostWithoutTheProviderStarts() {
        // [Auditable(RequiresTrail = false)] (spec 0082, FR-006): a package's operations are audited on a host with a
        // trail, and a host without one starts.
        var builder = Compose(elarion => elarion.Services.AddSingleton(new ElarionCapabilityUse {
            Capability = ElarionCapability.Auditing, Module = "Items", Handler = "RetryItem", IsOptional = true
        }));

        ElarionHostRequirements.Of(builder.Services, "Items").Should().BeEmpty();
        builder.Build().Dispose();
    }

    [Fact]
    public void ProtectedColumns_AreNamedByTheTypesThatProtectThem_NotAsHandlers() {
        var builder = Compose(elarion => {
            Use(elarion, ElarionCapability.ProtectedColumns, "GatewayDbContext");
            Use(elarion, ElarionCapability.ProtectedColumns, "UpstreamSecrets");
        });

        ElarionHostRequirements.Of(builder.Services, "Items").Should().ContainSingle()
            .Which.Reason.Should().Be("types that protect columns: GatewayDbContext, UpstreamSecrets");
    }

    [Fact]
    public void AHostThatImplementsWhatItsModulesInject_NeedsNotTheRestOfTheCapability() {
        var builder = Compose(static elarion => {
            Inject(elarion, ElarionCapability.Jobs, "PlanImport", typeof(ISchedules));
            Inject(elarion, ElarionCapability.Queues, "Readings", typeof(IQueue<>));
        });
        ElarionHostRequirements.Of(builder.Services, "Items").Should().HaveCount(2).And.AllSatisfy(static r => r.IsProvided.Should().BeFalse())
            .And.Contain(static r => r.Reason == "types that inject IQueue: Readings");

        builder.Services.AddScoped<ISchedules>(static _ => throw new NotSupportedException());
        builder.Services.AddScoped<IQueue<string>>(static _ => throw new NotSupportedException());

        ElarionHostRequirements.Of(builder.Services, "Items").Should().HaveCount(2).And.AllSatisfy(static r => r.IsProvided.Should().BeTrue());
        builder.Build().Dispose();
    }

    [Fact]
    public void AHostThatImplementsOnlySomeOfWhatItsModulesUse_IsRefused() {
        var injects = Compose(static elarion => {
            Inject(elarion, ElarionCapability.Jobs, "PlanImport", typeof(ISchedules));
            Inject(elarion, ElarionCapability.Jobs, "StartImport", typeof(IJobs));
        });
        var declares = Compose(static elarion => {
            Inject(elarion, ElarionCapability.Jobs, "PlanImport", typeof(ISchedules));
            Use(elarion, ElarionCapability.Jobs, "ImportJob");
        });

        foreach (var builder in new[] { injects, declares }) {
            builder.Services.AddScoped<ISchedules>(static _ => throw new NotSupportedException());

            var act = () => builder.Build();
            act.Should().Throw<InvalidOperationException>().WithMessage("*no IJobs is registered*");
        }
    }

    [Fact]
    public void Spec0127_FR011_AConsumerNeedsNoInbox_WithTheDurableBus_AndOneWithAnother() {
        // The host names a SQL database, so no in-memory store stands in.
        var consumes = (IElarionBuilder elarion) => Use(elarion, ElarionCapability.EventConsumers, "ProjectInvoice");
        var durable = Compose(elarion => {
            consumes(elarion);
            elarion.Services.AddElarionDurableEvents();
        }, sql: true);
        var memory = Compose(elarion => {
            consumes(elarion);
            elarion.Services.AddElarionDurableEvents();
            elarion.Services.AddElarionInMemoryEventBus();
        }, sql: true);
        // Jobs know no events.
        var none = Compose(elarion => {
            consumes(elarion);
            elarion.Services.AddElarionJobs();
        }, sql: true);

        var requirement = Requirement(durable);
        requirement.IsProvided.Should().BeTrue();
        requirement.Reason.Should().Be("handlers that consume an integration event: ProjectInvoice");
        requirement.Implementations.Should().Equal("JournalIntegrationEventBus");
        Requirement(memory).Implementations.Should().NotContain("JournalIntegrationEventBus");
        Requirement(none).IsProvided.Should().BeFalse();
        var act = () => none.Build();
        act.Should().Throw<InvalidOperationException>().WithMessage(
            "*Handler ProjectInvoice of module Items consumes an integration event, and no IIdempotencyStore is registered: reference Elarion.Messaging.Journals*");

        static ElarionHostRequirement Requirement(HostApplicationBuilder builder) {
            return ElarionHostRequirements.Of(builder.Services, "Items")
                .Single(static r => r.Capability == ElarionCapability.EventConsumers);
        }
    }

    [Theory]
    [InlineData("stacks.watch", "*event consumer 'stacks.watch' (Second of module Backups) and the event consumer 'stacks.watch' (First of module Stacks) share the name*")]
    [InlineData("", "*The consumer Second of the integration event StackDeployed has no name its deliveries could be stored under*")]
    public void Spec0127_FR003_AConsumerWithoutANameOfItsOwn_StopsTheHostFromStarting(string name, string message) {
        var builder = Compose(elarion => {
            elarion.Services.AddSingleton(Consumer<First>("stacks.watch", "Stacks"));
            elarion.Services.AddSingleton(Consumer<Second>(name, "Backups"));
            elarion.Services.AddElarionDurableEvents();
        }, sql: true);
        var act = () => builder.Build();
        act.Should().Throw<InvalidOperationException>().WithMessage(message);

        static EventSubscriptionDescriptor Consumer<TConsumer>(string name, string module) {
            return new EventSubscriptionDescriptor {
                EventType = typeof(StackDeployed), Plane = EventPlane.Integration, ServiceType = typeof(TConsumer), Module = module, Name = name,
                InvokeAsync = static (_, _, _, _) => ValueTask.CompletedTask
            };
        }
    }

    private sealed record StackDeployed : IIntegrationEvent;

    private sealed class First;

    private sealed class Second;

    // What a module's generated registration records for a handler that uses a capability.
    private static void Use(IElarionBuilder elarion, ElarionCapability capability, string handler) {
        elarion.Services.AddSingleton(new ElarionCapabilityUse { Capability = capability, Module = "Items", Handler = handler });
    }

    // And for a type that injects a contract.
    private static void Inject(IElarionBuilder elarion, ElarionCapability capability, string type, Type contract) {
        elarion.Services.AddSingleton(new ElarionCapabilityUse { Capability = capability, Module = "Items", Handler = type, Contract = contract });
    }

    private static HostApplicationBuilder Compose(Action<IElarionBuilder> compose, bool sql = false) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, elarion => {
            if (!sql) elarion.UseInMemory();
            else elarion.UseDatabase(new ElarionDatabase { Kind = ElarionDatabaseKind.PostgreSql, ConnectionString = "Host=unused" });
        }, compose, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
        return builder;
    }
}
