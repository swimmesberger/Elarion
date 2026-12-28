using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Generators;
using Elarion.Hosting;
using Elarion.Jobs;
using Elarion.Jobs.Operations;
using Elarion.Migrations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The composition of jobs (spec 0068, FR-003, FR-046, FR-047), with modules compiled by the generators and composed by
/// the composition entry: two modules that share a job name refuse the start; a job without the job store or without a
/// SQL database refuses the start, naming the job; and a host with a SQL database that references the package enqueues
/// and runs the generated job, through its JSON and its pipeline, on a real database.
/// </summary>
public sealed class JobCompositionTests {
    private const string Stacks =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Jobs;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Pipeline;
        using Elarion.Sql;

        #nullable enable
        namespace Sample.Stacks {
            [AppModule("Stacks")]
            public static class StacksModule { }

            public sealed record Record(string Tag) : ICommand;

            [Job("demo.record")]
            public sealed class RecordHandler(ISqlSession session, IJobContext job) : IHandler<Record> {
                public async ValueTask<Result> HandleAsync(Record request, CancellationToken ct) {
                    var id = job.Id.ToString("N");
                    await session.ExecuteAsync($"INSERT INTO store_demo_rows (id, tag) VALUES ({id}, {request.Tag})", ct);
                    return Result.Success();
                }
            }

            public sealed record Deploy(int StackId) : ICommand;

            [Job("stacks.deploy"), NoTransaction]
            public sealed class DeployHandler : IHandler<Deploy> {
                public ValueTask<Result> HandleAsync(Deploy request, CancellationToken ct) => ValueTask.FromResult(Result.Success());
            }
        }
        """;

    private const string Backups =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Jobs;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Pipeline;

        namespace Sample.Backups {
            [AppModule("Backups")]
            public static class BackupsModule { }

            public sealed record Backup(int StackId) : ICommand;

            [Job("stacks.deploy"), NoTransaction]
            public sealed class BackupHandler : IHandler<Backup> {
                public ValueTask<Result> HandleAsync(Backup request, CancellationToken ct) => ValueTask.FromResult(Result.Success());
            }
        }
        """;

    private static readonly ConcurrentDictionary<string, Assembly> Compiled = new(StringComparer.Ordinal);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Spec0068_FR003_TwoCompiledModules_ThatShareAJobName_StopTheHostFromStarting() {
        var builder = Builder();
        Compose(builder, static elarion => elarion.UseInMemory(), static elarion => {
            Module(Stacks, "Sample.Stacks.StacksModule")(elarion.Services);
            Module(Backups, "Sample.Backups.BackupsModule")(elarion.Services);
        });

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage("The host cannot start:*share the job name 'stacks.deploy'*");
    }

    [Theory]
    [InlineData("in-memory, without the package")]
    [InlineData("in-memory, with the package")]
    [InlineData("SQLite, without the package")]
    public void Spec0068_FR047_AHostThatComposesAJob_WithoutTheJobStoreOrASqlDatabase_RefusesToStart_NamingTheJob(string host) {
        var builder = Builder();
        var path = Path.Combine(Path.GetTempPath(), $"elarion_jobs_{Guid.CreateVersion7():N}.db");
        Compose(builder, elarion => {
            if (host.StartsWith("SQLite", StringComparison.Ordinal)) elarion.UseSqlite($"Data Source={path}");
            else elarion.UseInMemory();
        }, elarion => {
            Module(Stacks, "Sample.Stacks.StacksModule")(elarion.Services);
            if (host.EndsWith("with the package", StringComparison.Ordinal)) JobsPackageDefaults.Register(elarion);
        });

        var act = () => builder.Build();

        // The first job of the module is named, with how many more there are.
        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Match(
            "The host cannot start:*Handler *Handler of module Stacks (and 1 more) is the job '*', and no IJobs "
            + "is registered: reference Elarion.Jobs, and name a SQL database with UsePostgreSql or UseSqlite.*");
        message.Should().ContainAny("is the job 'demo.record'", "is the job 'stacks.deploy'");
    }

    // The sentence a host without the job store gets for the module Jobs (spec 0082, FR-001, FR-004).
    private const string WithoutTheStore =
        "Module Jobs operates the job store, which Elarion.Jobs registers only on a SQL database, and no IJobs is "
        + "registered: name a SQL database with UsePostgreSql or UseSqlite, or take \"Jobs\" out of "
        + "[assembly: OptInModules].";

    [Fact]
    public void Spec0082_FR001_AHostThatComposesTheModuleJobs_WithoutASqlDatabase_RefusesToStart_NamingTheWaysOut() {
        // Development: the refusal comes before the container validates the module's handlers.
        var builder = Builder(Environments.Development);
        Compose(builder, static elarion => elarion.UseInMemory(), static elarion => {
            ComposeJobsModule(elarion);
            JobsPackageDefaults.Register(elarion);
        });

        var act = () => builder.Build();

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().StartWith("The host cannot start:").And.Contain(WithoutTheStore);
        message.Split(Environment.NewLine).Count(static line => line.Contains("job store", StringComparison.Ordinal))
            .Should().Be(1, "one sentence for the module, not one per operation");
    }

    [Fact]
    public void Spec0165_FR009_AHostThatHasTheModuleWorkflowsAlone_WithoutASqlDatabase_RefusesToStart_NamingTheWaysOut() {
        var builder = Builder(Environments.Development);
        Compose(builder, static elarion => elarion.UseInMemory(), static elarion => {
            Elarion.Workflows.Operations.WorkflowsModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
            JobsPackageDefaults.Register(elarion);
            Elarion.Workflows.WorkflowsPackageDefaults.Register(elarion);
        });

        var act = () => builder.Build();

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain(
            "Module Workflows operates the workflow runs, which Elarion.Workflows registers only on a SQL database, and no "
            + "IWorkflows is registered: name a SQL database with UsePostgreSql or UseSqlite, or take \"Workflows\" out of "
            + "[assembly: OptInModules].");
        message.Should().NotContain("Module Jobs", "the host does not have that module");
        message.Split(Environment.NewLine).Count(static line => line.Contains("workflow", StringComparison.OrdinalIgnoreCase))
            .Should().Be(1, "one sentence for the module, not one per operation");
    }

    [Fact]
    public void Spec0165_FR008_EveryOperationOfTheModuleWorkflows_RecordsThatItUsesTheWorkflowStore() {
        var builder = Builder(Environments.Development);
        Compose(builder, static elarion => elarion.UseInMemory(), static elarion => {
            Elarion.Workflows.Operations.WorkflowsModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
            Elarion.Workflows.WorkflowsPackageDefaults.Register(elarion);
        });
        var handlers = builder.Services
            .Where(static descriptor => !descriptor.IsKeyedService
                                        && descriptor.ServiceType.Namespace == typeof(Elarion.Workflows.Operations.WorkflowsModule).Namespace
                                        && descriptor.ServiceType.GetInterfaces().Any(static type =>
                                            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IHandler<,>)))
            .Select(static descriptor => descriptor.ServiceType.Name)
            .Distinct()
            .ToList();

        handlers.Should().NotBeEmpty();
        builder.Services
            .Where(static descriptor => descriptor.ServiceType == typeof(Elarion.Abstractions.Hosting.ElarionCapabilityUse))
            .Select(static descriptor => (Elarion.Abstractions.Hosting.ElarionCapabilityUse)descriptor.ImplementationInstance!)
            .Where(static use => use is { Module: "Workflows", Capability: Elarion.Abstractions.Hosting.ElarionCapability.Workflows })
            .Select(static use => use.Handler)
            .Should().BeEquivalentTo(handlers);
    }

    [Fact]
    public void Spec0082_FR001_EveryOperationTheModuleRegisters_RecordsThatItUsesTheJobStore() {
        var builder = Builder(Environments.Development);
        Compose(builder, static elarion => elarion.UseInMemory(), static elarion => {
            ComposeJobsModule(elarion);
            JobsPackageDefaults.Register(elarion);
        });
        var handlers = builder.Services
            .Where(static descriptor => !descriptor.IsKeyedService
                                        && descriptor.ServiceType.Namespace == typeof(JobsModule).Namespace
                                        && descriptor.ServiceType.GetInterfaces().Any(static type =>
                                            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IHandler<,>)))
            .Select(static descriptor => descriptor.ServiceType.Name)
            .Distinct()
            .ToList();

        var uses = builder.Services
            .Where(static descriptor => descriptor.ServiceType == typeof(Elarion.Abstractions.Hosting.ElarionCapabilityUse))
            .Select(static descriptor => (Elarion.Abstractions.Hosting.ElarionCapabilityUse)descriptor.ImplementationInstance!)
            .Where(static use => use.Module == "Jobs" && use.Capability == Elarion.Abstractions.Hosting.ElarionCapability.Jobs)
            .ToList();

        handlers.Should().Contain([nameof(ListQueuesHandler), nameof(PauseQueueHandler), nameof(ResumeQueueHandler)]);
        uses.Select(static use => use.Handler).Should().BeEquivalentTo(handlers, "one use of the job store per operation");
    }

    [Fact]
    public void Spec0082_FR004_AHostWithTheModuleJobsSwitchedOff_StartsWithoutASqlDatabase() {
        var builder = Builder(Environments.Development);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:Jobs:Enabled"] = "false" });
        Compose(builder, static elarion => elarion.UseInMemory(), static elarion => {
            ComposeJobsModule(elarion);
            JobsPackageDefaults.Register(elarion);
        });

        using var app = builder.Build();

        app.Services.GetService<Elarion.Abstractions.IHandler<Elarion.Jobs.Operations.ListJobs,
            Elarion.Abstractions.Result<Elarion.Jobs.Operations.JobPage>>>().Should().BeNull();
    }

    [Fact]
    public async Task Spec0082_FR001_AHostWithASqlDatabase_ComposesTheModuleJobs_AndItsProviderValidatesInDevelopment() {
        var path = Path.Combine(Path.GetTempPath(), $"elarion_jobs_{Guid.CreateVersion7():N}.db");
        var builder = Builder(Environments.Development);
        builder.Services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        Compose(builder, elarion => elarion.UseSqlite($"Data Source={path}"), static elarion => {
            ComposeJobsModule(elarion);
            JobsPackageDefaults.Register(elarion);
        });

        // ValidateOnBuild and ValidateScopes: every operation's handler and its dependencies resolve.
        using var app = builder.Build();

        await using var scope = app.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<Elarion.Abstractions.IHandler<Elarion.Jobs.Operations.RetryJobs,
            Elarion.Abstractions.Result<Elarion.Jobs.Operations.RetriedJobs>>>().Should().NotBeNull();
    }

    // The module Jobs as a host's generated composition composes it: gated by its switch, which the host names.
    private static void ComposeJobsModule(Elarion.Abstractions.Hosting.IElarionBuilder elarion) {
        Elarion.Modules.ModuleSwitches.EnsureStartable(elarion.Configuration, [new Elarion.Modules.ModuleSwitch { Name = "Jobs", IsSwitchable = true }]);
        if (Elarion.Modules.ModuleSwitches.IsEnabled(elarion.Configuration, "Jobs"))
            Elarion.Jobs.Operations.JobsModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
    }

    [Fact]
    public async Task Spec0068_FR046_ReferencingThePackage_InAHostWithASqlDatabase_IsEnoughToEnqueueAndRunAGeneratedJob() {
        var path = Path.Combine(Path.GetTempPath(), $"elarion_jobs_{Guid.CreateVersion7():N}.db");
        var connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString;
        await using (var setup = new SqliteConnection(connection)) {
            await setup.OpenAsync(Ct);
            await using var command = setup.CreateCommand();
            command.CommandText = "CREATE TABLE store_demo_rows (id TEXT PRIMARY KEY, tag TEXT NOT NULL)";
            await command.ExecuteNonQueryAsync(Ct);
        }

        var builder = Builder();
        builder.Services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        // The sample has no generated JSON context of its own, being compiled at test time; a host's modules do.
        builder.Services.ConfigureElarionJson(options => options.TypeInfoResolvers.Add(new DefaultJsonTypeInfoResolver()));
        Compose(builder, elarion => elarion.UseSqlite(connection), static elarion => {
            Module(Stacks, "Sample.Stacks.StacksModule")(elarion.Services);
            JobsPackageDefaults.Register(elarion);
        });
        using var app = builder.Build();
        await app.Services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        await app.StartAsync(Ct);
        try {
            var catalog = app.Services.GetRequiredService<JobCatalog>();
            var record = catalog.TryGetByName("demo.record", out var descriptor) ? descriptor : null;
            record.Should().NotBeNull();
            var tag = "t" + Guid.NewGuid().ToString("N");
            EnqueuedJob job;
            await using (var scope = app.Services.CreateAsyncScope()) {
                var jobs = scope.ServiceProvider.GetRequiredService<IJobs>();
                var command = Activator.CreateInstance(record!.CommandType, tag)!;
                // The command type exists only in the compiled sample: the generic enqueue is called for it.
                var enqueue = typeof(IJobs).GetMethods()
                    .Single(m => m.Name == nameof(IJobs.EnqueueAsync) && m.GetParameters().Length == 2)
                    .MakeGenericMethod(record.CommandType);
                job = await (ValueTask<EnqueuedJob>)enqueue.Invoke(jobs, [command, Ct])!;
            }

            await Wait.UntilAsync(async () => {
                await using var scope = app.Services.CreateAsyncScope();
                return (await scope.ServiceProvider.GetRequiredService<IJobs>().GetAsync(job.Id, Ct))?.State == JobState.Succeeded;
            });
            await using var check = new SqliteConnection(connection);
            await check.OpenAsync(Ct);
            await using var count = check.CreateCommand();
            count.CommandText = "SELECT id FROM store_demo_rows WHERE tag = $tag";
            count.Parameters.AddWithValue("$tag", tag);
            (await count.ExecuteScalarAsync(Ct)).Should().Be(job.Id.ToString("N"));
            var stored = check.CreateCommand();
            stored.CommandText = "SELECT command FROM elarion_jobs";
            ((string)(await stored.ExecuteScalarAsync(Ct))!).Should().Contain($"\"tag\":\"{tag}\"");
        }
        finally {
            await app.StopAsync(CancellationToken.None);
        }
    }

    private static HostApplicationBuilder Builder(string environment = "Production") {
        return Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
    }

    private static void Compose(IHostApplicationBuilder builder, Action<Elarion.Abstractions.Hosting.IElarionBuilder> configure,
        Action<Elarion.Abstractions.Hosting.IElarionBuilder> compose) {
        ElarionComposition.Compose(builder, configure, compose,
            static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }

    private static Action<IServiceCollection> Module(string source, string moduleType) {
        var assembly = Compiled.GetOrAdd(moduleType, _ => CompileAndLoad(source, moduleType));
        var configure = assembly.GetType(moduleType + "ElarionModuleServices")!
            .GetMethod("ConfigureDefaultServices", BindingFlags.Public | BindingFlags.Static)!;
        return services => configure.Invoke(null, [services]);
    }

    private static Assembly CompileAndLoad(string source, string name) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Elarion.Tests.JobComposition." + name,
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: Ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator(), new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, Ct);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        using var stream = new MemoryStream();
        var emit = output.Emit(stream, cancellationToken: Ct);
        emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        emit.Success.Should().BeTrue();
        return Assembly.Load(stream.ToArray());
    }
}
