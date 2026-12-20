using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// Spec 0086, FR-042: a seed, a code migration and required data are the application's own code that the framework runs
/// by itself, with no caller. Each runs inside an application call, so a handler that is no operation, which a seed sends
/// through the handler sender as its documentation says, runs. The code that started the run keeps its standing.
/// </summary>
public sealed class MigrationApplicationCallTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0086_FR042_ASeed_RunsAsTheApplication() {
        var services = new ServiceCollection();
        services.AddSeedData<RecordingSeed>();
        await using var provider = services.BuildServiceProvider();

        await provider.SeedAsync(Ct);

        provider.GetServices<ISeedData>().OfType<RecordingSeed>().Single().SawApplicationCall.Should().BeTrue();
        ApplicationCall.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0086_FR042_ACodeMigration_ChecksAndRunsAsTheApplication() {
        var migration = new RecordingMigration();
        var step = new CodeMigrationStep(migration);
        var context = Context(step);

        await step.IsAlreadySatisfiedAsync(context, Ct);
        await step.ExecuteAsync(context, Ct);

        migration.Seen.Should().Equal(true, true);
        ApplicationCall.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0086_FR042_RequiredData_RunsAsTheApplication() {
        var data = new RecordingRequiredData();
        var step = new RequiredDataStep(data);

        await step.ExecuteAsync(Context(step), Ct);

        data.SawApplicationCall.Should().BeTrue();
    }

    private static MigrationStepContext Context(MigrationStep step) {
        return new MigrationStepContext(step, new ServiceCollection().BuildServiceProvider(), null!, null);
    }

    private sealed class RecordingSeed : ISeedData {
        public bool? SawApplicationCall { get; private set; }

        public string Description => "probe";

        public Task SeedAsync(IServiceProvider services, CancellationToken cancellationToken) {
            SawApplicationCall = ApplicationCall.IsActive;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingMigration : ICodeMigration {
        public List<bool> Seen { get; } = [];

        public string Version => "20261220000000";

        public string Description => "probe";

        public ValueTask<bool> IsAlreadySatisfiedAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            Seen.Add(ApplicationCall.IsActive);
            return ValueTask.FromResult(false);
        }

        public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            Seen.Add(ApplicationCall.IsActive);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingRequiredData : IRequiredData {
        public bool? SawApplicationCall { get; private set; }

        public string Revision => "1";

        public string Description => "probe";

        public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            SawApplicationCall = ApplicationCall.IsActive;
            return Task.CompletedTask;
        }
    }
}
