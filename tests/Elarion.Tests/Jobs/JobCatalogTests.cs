using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Hosting;
using Elarion.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The composed jobs (spec 0068, ADR-0221): the catalog finds a job by its command and by its name or former name, a
/// command no composed job takes is refused with its name (FR-006), two composed jobs that share a name or a former
/// name stop the host from starting (FR-003), and a handler asks for a later attempt with <see cref="JobError.RetryAfter"/>.
/// </summary>
public sealed class JobCatalogTests {
    [Fact]
    public void TheCatalog_FindsAJob_ByItsCommand_ItsName_AndItsFormerNames() {
        var deploy = Descriptor<Deploy>("stacks.deploy", "Stacks", "stacks.rollout");
        var catalog = new JobCatalog([deploy, Descriptor<Backup>("stacks.backup", "Stacks")]);

        catalog.For<Deploy>().Should().BeSameAs(deploy);
        catalog.For(typeof(Deploy)).Should().BeSameAs(deploy);
        catalog.TryGetByName("stacks.deploy", out var byName).Should().BeTrue();
        byName.Should().BeSameAs(deploy);
        catalog.TryGetByName("stacks.rollout", out var byFormerName).Should().BeTrue();
        byFormerName.Should().BeSameAs(deploy);
        catalog.TryGetByName("stacks.unknown", out _).Should().BeFalse();
        catalog.All.Should().HaveCount(2);
    }

    [Fact]
    public void Spec0068_FR006_ACommandNoComposedJobTakes_IsRefused_NamingTheCommand() {
        var catalog = new JobCatalog([Descriptor<Deploy>("stacks.deploy", "Stacks")]);

        var act = () => catalog.For<Backup>();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"The command '{typeof(Backup).FullName}' cannot be enqueued: no composed handler with [Job] takes it.*");
    }

    [Fact]
    public void Spec0068_FR003_TwoComposedModules_WithTheSameJobName_StopTheHostFromStarting() {
        var builder = Builder();
        builder.Services.AddSingleton(Descriptor<Deploy>("stacks.deploy", "Stacks"));
        builder.Services.AddSingleton(Descriptor<Backup>("stacks.deploy", "Backups"));
        Compose(builder);

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "The host cannot start:*share the job name 'stacks.deploy'*Rename one, and list a former name in the Aliases of one job only.*");
    }

    [Fact]
    public void Spec0068_FR003_AFormerNameOfOneJob_ThatIsTheNameOfAnother_StopsTheHostFromStarting() {
        var builder = Builder();
        builder.Services.AddSingleton(Descriptor<Deploy>("stacks.deploy", "Stacks"));
        builder.Services.AddSingleton(Descriptor<Backup>("stacks.backup", "Backups", "stacks.deploy"));
        Compose(builder);

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage("The host cannot start:*share the job name 'stacks.deploy'*");
    }

    [Theory]
    [InlineData("stacks.deploy", "*event consumer 'stacks.deploy' (Backup of module Backups) and the job 'stacks.deploy' (Deploy of module Stacks) share the name*")]
    [InlineData("stacks.watch", "*event consumer 'stacks.watch' (Backup of module Backups) and the event consumer 'stacks.watch' (Deploy of module Stacks) share the name*")]
    [InlineData("", "*The consumer Backup of the integration event StackDeployed has no name its deliveries could be stored under*")]
    public void Spec0104_FR006_AConsumerWithoutANameOfItsOwn_StopsTheHostFromStarting(string name, string message) {
        var builder = Builder();
        builder.Services.AddSingleton(Descriptor<Deploy>("stacks.deploy", "Stacks"));
        builder.Services.AddSingleton(Consumer<Deploy>("stacks.watch", "Stacks"));
        builder.Services.AddSingleton(Consumer<Backup>(name, "Backups"));
        builder.Services.AddElarionJobs();
        Compose(builder);

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    [Fact]
    public void Spec0068_FR003_JobsWithNamesOfTheirOwn_Start_AndTheCatalogHoldsThem() {
        var builder = Builder();
        builder.Services.AddSingleton(Descriptor<Deploy>("stacks.deploy", "Stacks", "stacks.rollout"));
        builder.Services.AddSingleton(Descriptor<Backup>("stacks.backup", "Backups"));
        Compose(builder);

        using var host = builder.Build();

        host.Services.GetRequiredService<JobCatalog>().All.Select(static job => job.Name)
            .Should().BeEquivalentTo("stacks.deploy", "stacks.backup");
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IJobContext>().IsJob.Should().BeFalse();
    }

    [Fact]
    public void TheConflicts_NameBothJobs_AndACommandRunByTwoJobs() {
        var conflicts = JobCatalog.Conflicts([
            Descriptor<Deploy>("stacks.deploy", "Stacks"),
            Descriptor<Deploy>("stacks.rollout", "Rollouts")
        ]);

        conflicts.Should().ContainSingle().Which.Should().Contain(typeof(Deploy).FullName!);
    }

    [Fact]
    public void RetryAfter_CarriesTheDelay_AndIsReadBack() {
        var error = JobError.RetryAfter(TimeSpan.FromMinutes(5), "The mail server is busy.");

        error.Code.Should().Be(JobError.RetryAfterCode);
        error.Message.Should().Be("The mail server is busy.");
        JobError.TryGetRetryAfter(error, out var delay).Should().BeTrue();
        delay.Should().Be(TimeSpan.FromMinutes(5));
        JobError.TryGetRetryAfter(AppError.Conflict("No.", "test.no"), out _).Should().BeFalse();
    }

    [Fact]
    public void RetryAfter_RefusesANegativeDelay() {
        var act = () => JobError.RetryAfter(TimeSpan.FromSeconds(-1));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void RetryAfter_SurvivesTheFrameworksJsonContext() {
        var data = new JobRetryAfterData { Delay = TimeSpan.FromSeconds(90) };
        var info = Elarion.Abstractions.Serialization.ElarionFrameworkJsonContext.Default.GetTypeInfo(typeof(JobRetryAfterData));

        info.Should().NotBeNull();
        var json = System.Text.Json.JsonSerializer.Serialize(data, info!);
        System.Text.Json.JsonSerializer.Deserialize(json, info!).Should().Be(data);
    }

    private static JobDescriptor Descriptor<TCommand>(string name, string module, params string[] aliases)
        where TCommand : class, ICommand {
        return new JobDescriptor {
            Name = name,
            Aliases = aliases,
            Module = module,
            HandlerType = typeof(TCommand),
            CommandType = typeof(TCommand),
            Serialize = static (_, _) => "{}",
            Deserialize = static (_, _) => throw new NotSupportedException(),
            DispatchAsync = static (_, _, _) => ValueTask.FromResult<AppError?>(null)
        };
    }

    private static EventSubscriptionDescriptor Consumer<TConsumer>(string name, string module) {
        return new EventSubscriptionDescriptor {
            ConsumerId = module + name,
            EventType = typeof(StackDeployed),
            Plane = EventPlane.Integration,
            ServiceType = typeof(TConsumer),
            Module = module,
            Name = name,
            InvokeAsync = static (_, _, _, _) => ValueTask.CompletedTask
        };
    }

    private sealed record StackDeployed : IIntegrationEvent;

    private sealed record Deploy : ICommand;

    private sealed record Backup : ICommand;

    private static HostApplicationBuilder Builder() {
        return Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
    }

    private static void Compose(IHostApplicationBuilder builder) {
        ElarionComposition.Compose(builder, static elarion => elarion.UseInMemory(), static _ => { },
            static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }
}
