using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Settings;
using Elarion.Abstractions.Workflows;
using Elarion.ClientCommands;
using Elarion.Hosting;
using Elarion.Jobs;
using Elarion.Journals;
using Elarion.Messaging.Journals;
using Elarion.Migrations;
using Elarion.Settings;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.Connections.Commands;
using Elarion.Tests.DurableObjects;
using Elarion.Tests.Events;
using Elarion.Tests.Journals;
using Elarion.Tests.Queues;
using Elarion.Tests.Workflows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using JournalOrderPaid = Elarion.Tests.Journals.OrderPaid;
using JournalOrderPlaced = Elarion.Tests.Journals.OrderPlaced;
using PublishedOrder = Elarion.Tests.Events.OrderPlaced;

namespace Elarion.Tests.Schema;

public sealed class SqliteContractCheckTests() : ContractCheckScenarios(false);

[Trait("Category", "Integration")]
public sealed class PostgreSqlContractCheckTests() : ContractCheckScenarios(true) {
    [Fact]
    public async Task Spec0161_FR026_StatesOfDurableObjects_AndCommandsOfClients() {
        await using var host = await StartAsync();
        await host.ExecuteAsync(
            $$"""
              INSERT INTO elarion_durable_objects (name, key, state, version, updated_on_utc) VALUES
                  ('tests.counter', 'good', '{"count":1}', 1, now()),
                  ('tests.counter', 'bad', '{"count":"content-1"}', 1, now()),
                  ('tests.gone', 'any', '{"text":"content-2"}', 1, now())
              """);
        await host.InAsync(services => services.GetRequiredService<IClientCommands>().SendAsync("kiosk-1", new UpdateKiosk("content-3"), cancellationToken: Ct).AsTask());
        await host.ExecuteAsync($"UPDATE elarion_client_commands SET name = {"kiosk.gone"}");

        var (exitCode, output, _) = await host.CheckAsync();

        exitCode.Should().Be(1);
        output.Should().Contain($"durable object 'tests.counter', 1 row: Cannot be read as '{typeof(CounterState).FullName}' at '$.count'.\n    bad\n");
        output.Should().Contain("  durable object 'tests.gone', 1 row\n").And.Contain("  client command 'kiosk.gone', 1 row\n");
        output.Should().NotContain("content-").And.NotContain("good");
    }
}

/// <summary>
/// <c>contracts check</c> asks a database what this build cannot read of it (spec 0161, FR-026 to FR-029). The open runs of
/// workflows, which it replays, have tests of their own beside those of a stalled run.
/// </summary>
public abstract class ContractCheckScenarios(bool postgreSql) {
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0161_FR026_WhatFitsTheBuild_EndsWith0() {
        await using var host = await StartAsync();
        await host.FillAsync();

        var (exitCode, output, error) = await host.CheckAsync();

        exitCode.Should().Be(0, output);
        output.Should().StartWith("This build can read what is stored: ");
        error.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0161_FR026_ItListsWhatItCannotRead_AndTheNamesItDoesNotKnow_ByContractAndNumber_AndChangesNothing() {
        await using var host = await StartAsync();
        await host.FillAsync();
        var gone = await host.SendAsync(new BatchMessage("a", 1));
        var dead = await host.SendAsync(new KeepMessage("a", 1));
        // An older build wrote the number as a text, and had names this one has not.
        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET body = {"""{"tag":"content-1","number":"content-2"}"""} WHERE name IN ('tests.single', 'job:queueTests.settle')");
        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET name = 'tests.gone' WHERE id = {gone}");
        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET name = 'job:tests.went', state = 'dead' WHERE id = {dead}");
        await host.ExecuteAsync($"UPDATE elarion_journal_inbox SET body = {"""{"order":"content-3","number":1,"total":"content-4"}"""} WHERE journal = 'orders' AND name = 'placed'");
        await host.ExecuteAsync($"UPDATE elarion_settings SET value = '\"content-5\"' WHERE key = 'tests.days'");
        await host.ExecuteAsync($"UPDATE elarion_settings SET key = 'tests.gone' WHERE key = 'tests.note'");
        await host.ExecuteAsync($"UPDATE elarion_workflow_signals SET value = '\"content-6\"'");
        var before = await host.SnapshotAsync();

        var (exitCode, output, _) = await host.CheckAsync();
        var json = await host.CheckAsync("--json");

        exitCode.Should().Be(1);
        json.ExitCode.Should().Be(1);
        (await host.SnapshotAsync()).Should().Be(before);
        output.Should().Contain($"  message 'tests.single', 2 rows: Cannot be read as '{typeof(SingleMessage).FullName}' at '$.number'.\n");
        output.Should().Contain($"  job 'queueTests.settle', 1 row: Cannot be read as '{typeof(SettleInvoice.Command).FullName}' at '$.number'.\n");
        output.Should().Contain($"  journal entry 'orders/placed', 1 row: Cannot be read as '{typeof(JournalOrderPlaced).FullName}' at '$.total'.\n");
        output.Should().Contain("  setting 'tests.days', 1 row: Cannot be read as 'System.Int32'.\n    global\n");
        output.Should().Contain($"  signal 'test.scripted/approval', 1 row: Cannot be read as '{typeof(Approval).FullName}'.\n    run-1 (");
        var (unknown, ended) = (output[output.IndexOf("does not know these names, and", StringComparison.Ordinal)..], output[output.IndexOf("names either", StringComparison.Ordinal)..]);
        unknown.Should().Contain("  message 'tests.gone', 1 row\n").And.Contain("  setting 'tests.gone', 1 row\n");
        ended.Should().Contain("  job 'tests.went', 1 row\n");
        (output + json.Output).Should().NotContain("content-", "the content is not in the report");

        using var document = JsonDocument.Parse(json.Output);
        document.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        var store = document.RootElement.GetProperty("stores").EnumerateArray().Should().ContainSingle().Subject;
        store.GetProperty("kind").GetString().Should().Be("Database");
        Row(store, "messages", "tests.single").GetProperty("failures")[0].GetProperty("examples").GetArrayLength().Should().Be(2);
        Row(store, "messages", "tests.gone").GetProperty("known").GetBoolean().Should().BeFalse();
        var went = Row(store, "jobs", "tests.went");
        (went.GetProperty("open").GetInt64(), went.GetProperty("ended").GetInt64()).Should().Be((0, 1));
    }

    [Fact]
    public async Task Spec0161_FR026_AFormerNameNothingIsStoredUnder_MayGo_AndAnotherMayNot() {
        await using var host = await StartAsync();
        await host.FillAsync();

        (await host.CheckAsync()).Output.Should().Contain("so they may go:")
            .And.Contain("  message 'tests.single-before', now 'tests.single'\n").And.Contain("  journal entry 'orders/paid-before', now 'orders/paid'\n")
            .And.Contain("  workflow 'test.renamed-former', now 'test.renamed'\n");

        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET name = 'tests.single-before' WHERE name = 'tests.single'");
        await host.ExecuteAsync($"UPDATE elarion_journal_inbox SET name = 'paid-before' WHERE journal = 'orders' AND name = 'paid'");
        await host.ExecuteAsync($"UPDATE elarion_jobs SET state = 'succeeded'");
        var (exitCode, output, _) = await host.CheckAsync();

        exitCode.Should().Be(0, output);
        output.Should().NotContain("tests.single-before").And.NotContain("orders/paid-before").And.Contain("test.renamed-former");
        using var document = JsonDocument.Parse((await host.CheckAsync("--json")).Output);
        Row(document.RootElement.GetProperty("stores")[0], "jobs", "queueTests.settle").GetProperty("ended").GetInt64().Should().Be(1);
        Row(document.RootElement.GetProperty("stores")[0], "messages", "tests.single-before").GetProperty("presentName").GetString().Should().Be("tests.single");
        document.RootElement.GetProperty("unusedFormerNames").EnumerateArray().Select(static name => name.GetProperty("name").GetString())
            .Should().Contain("test.renamed-former").And.NotContain("tests.single-before");
    }

    [Fact]
    public async Task Spec0161_FR026_EntriesEveryConsumerPassed_AreHistory_AndEventsThatWait_AreRead() {
        await using var host = await StartAsync();
        await host.FillAsync();
        await host.ReadJournalsAsync();
        // What was read may be as unreadable as it likes; what comes after it may not.
        await host.ExecuteAsync($"UPDATE elarion_journal_entries SET body = {"""{"content-1":1}"""}");
        (await host.CheckAsync()).ExitCode.Should().Be(0);

        await host.InAsync(async services => {
            await services.GetRequiredService<IJournal<OrderEntry>>().AppendAsync(new JournalOrderPaid("a", 2), Ct);
            await services.GetRequiredService<IIntegrationEventBus>().PublishAsync(new PublishedOrder("a", 2), Ct);
        });
        await host.ExecuteAsync($"UPDATE elarion_journal_inbox SET body = {"""{"order":"content-2","number":"content-3","tag":"content-4"}"""}");
        var (exitCode, output, _) = await host.CheckAsync();

        exitCode.Should().Be(1);
        output.Should().Contain($"  journal entry 'orders/paid', 1 row: Cannot be read as '{typeof(JournalOrderPaid).FullName}' at '$.number'.\n");
        output.Should().Contain($"  journal entry 'events/{typeof(PublishedOrder).FullName}', 1 row: Cannot be read as '{typeof(PublishedOrder).FullName}' at '$.number'.\n");
        output.Should().NotContain("content-");
    }

    // A module may publish an event for nobody, and an event that was renamed without its former name looks the same: it is told, and
    // stops no deployment.
    [Fact]
    public async Task Spec0161_FR026_AnEventNobodyInThisBuildConsumes_IsTold_WhileAConsumerHasNotPassedIt() {
        await using var host = await StartAsync();
        await host.FillAsync();
        await host.ExecuteAsync($"UPDATE elarion_journal_inbox SET name = 'tests.before' WHERE journal = 'events'");

        var (exitCode, output, _) = await host.CheckAsync();
        exitCode.Should().Be(0, output);
        output.Should().Contain("nothing of it waits for their rows, so they stop no deployment:\n  journal entry 'events/tests.before', 1 row\n");

        await host.ReadJournalsAsync();
        (await host.CheckAsync()).Output.Should().NotContain("tests.before", "every consumer has passed it");
    }

    [Fact]
    public async Task Spec0161_FR026_AMessageForAConsumerOutside_IsReadAsThisBuildGivesItOut() {
        await using var host = await StartAsync();
        await host.SendAsync(new LabelMessage("a", 1));
        (await host.CheckAsync()).ExitCode.Should().Be(0);

        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET body = {"""{"tag":"content-1","number":"content-2"}"""}");
        var (exitCode, output, _) = await host.CheckAsync();

        exitCode.Should().Be(1);
        output.Should().Contain($"1 row: Cannot be read as '{typeof(LabelMessage).FullName}' at '$.number'.\n").And.NotContain("content-");
    }

    [Fact]
    public async Task Spec0161_FR026_AConsumerThisBuildDoesNotHave_IsUnknown_OnlyWhileEntriesWaitForIt() {
        await using var host = await StartAsync();
        await host.FillAsync();
        await host.ReadJournalsAsync();
        await host.ExecuteAsync($"UPDATE elarion_journal_consumers SET name = 'tests.left' WHERE name = 'order-paid'");
        await host.ExecuteAsync($"UPDATE elarion_journal_slices SET consumer = 'tests.left' WHERE consumer = 'order-paid'");

        var passed = await host.CheckAsync();
        await host.InAsync(static services =>
            services.GetRequiredService<IJournal<OrderEntry>>().AppendAsync(new JournalOrderPaid("a", 2), Ct).AsTask());
        var waits = await host.CheckAsync();

        passed.ExitCode.Should().Be(0, passed.Output);
        passed.Output.Should().Contain("stop no deployment:\n  consumer 'tests.left', 1 row\n");
        waits.ExitCode.Should().Be(1, waits.Output);
        waits.Output.Should().Contain("nothing of it would take their rows:\n  consumer 'tests.left', 1 row\n");
    }

    [Fact]
    public async Task Spec0161_FR029_AStoreOfTheApplication_IsReportedAsWell_AndOneThatCannotBeAskedIsNamed() {
        await using var host = await StartAsync(static services => {
            services.AddSingleton<IStoredContracts, DraftContracts>();
            services.AddSingleton<IStoredContracts, SilentContracts>();
        });

        var (exitCode, output, _) = await host.CheckAsync();

        exitCode.Should().Be(1);
        output.Should().Contain($"  drafts 'invoice', 1 row: Cannot be read as '{typeof(SingleMessage).FullName}' at '$.number'.\n    draft 7\n");
        output.Should().Contain("  drafts 'letter', 3 rows\n").And.NotContain("content-");
        output.Should().Contain("Not looked at, because the store cannot be asked: archives.\n");
        output.Should().Contain("  drafts 'bill', now 'invoice'\n").And.NotContain("former-archive", "nobody looked");
    }

    [Fact]
    public async Task Spec0161_FR026_ADatabaseBehindTheBuild_CouldNotBeAsked_AndEndsWith1() {
        await using var host = await StartAsync(dropsTables: true);
        await host.ExecuteAsync($"DROP TABLE elarion_settings");

        var (exitCode, output, _) = await host.CheckAsync();

        exitCode.Should().Be(1);
        output.Should().Contain("Not read: settings. Their tables are missing or behind this build (").And.Contain("Run 'db migrate' first.");
        output.Should().NotContain("may go", "a store that was not read may still use the name");
    }

    [Theory]
    [InlineData("contracts check --tenant acme acts on a store per tenant; this host keeps one database.", "check", "--tenant", "acme")]
    [InlineData("contracts check does not take --force.", "check", "--force")]
    [InlineData("contracts check takes one of --tenant and --all-tenants.", "check", "--tenant", "acme", "--all-tenants")]
    [InlineData("Unknown command 'contracts drop'.", "drop")]
    public async Task Spec0161_FR026_AWrongCall_EndsWith2(string message, params string[] args) {
        await using var host = await StartAsync();

        var (exitCode, output, _) = await ContractCheckRun.RunAsync(host.Registrations, args);

        exitCode.Should().Be(2);
        output.Should().Contain(message);
        if (args[0] != "check") return;

        var json = await ContractCheckRun.RunAsync(host.Registrations, [.. args, "--json"]);
        (json.ExitCode, json.Output).Should().Be((2, ""), "the output has the document or nothing");
        json.Error.Should().Contain(message);
    }

    private protected async Task<CheckedHost> StartAsync(Action<IServiceCollection>? configure = null, bool dropsTables = false) {
        var host = new CheckedHost(postgreSql, configure, dropsTables);
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        return host;
    }

    private static JsonElement Row(JsonElement store, string kind, string name) {
        return store.GetProperty("contracts").EnumerateArray()
            .Single(row => row.GetProperty("kind").GetString() == kind && row.GetProperty("name").GetString() == name);
    }

    /// <summary>A store of the application's own, as the documentation shows one.</summary>
    private sealed class DraftContracts : IStoredContracts {
        public IReadOnlyList<StoredContract> Contracts { get; } = [
            new() { Kind = "drafts", Name = "invoice", Aliases = ["bill"], PayloadType = typeof(SingleMessage) }
        ];

        public async IAsyncEnumerable<StoredContractRows> CheckAsync(IServiceProvider services,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken) {
            await Task.Yield();
            yield return new StoredContractRows { Kind = "drafts", Name = "invoice", Open = 2 };
            yield return new StoredContractRows {
                Kind = "drafts", Name = "invoice", Row = "draft 7", Error = new JsonException("content-1", "$.Number", null, null)
            };
            yield return new StoredContractRows { Kind = "drafts", Name = "letter", Open = 3 };
        }
    }

    private sealed class SilentContracts : IStoredContracts {
        public IReadOnlyList<StoredContract> Contracts { get; } = [new() { Kind = "archives", Name = "archive", Aliases = ["former-archive"] }];
    }

    /// <summary>A host with every store the framework has on its database; durable objects and client commands need PostgreSQL.</summary>
    private protected sealed class CheckedHost(bool postgreSql, Action<IServiceCollection>? configure, bool dropsTables)
        : ElarionTestFixture(postgreSql ? PostgreSqlTestServer.Default : SqliteTestServer.Default) {
        private IHost? _host;

        public IServiceCollection Registrations { get; private set; } = new ServiceCollection();

        /// <summary>Something under a name of each kind, all of which this build reads.</summary>
        public async Task FillAsync() {
            WorkflowScripts.On("check", static async (_, run) => {
                await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
                return Result.Success();
            });
            await SendAsync(new SingleMessage("a", 1));
            await SendAsync(new SingleMessage("a", 2));
            await InAsync(async services => {
                await services.GetRequiredService<IJobs>().EnqueueAsync(new SettleInvoice.Command("a", 1), Ct);
                var orders = services.GetRequiredService<IJournal<OrderEntry>>();
                await orders.AppendAsync(new JournalOrderPlaced("a", 1, 2.5m), Ct);
                await orders.AppendAsync(new JournalOrderPaid("a", 1), Ct);
                await services.GetRequiredService<IIntegrationEventBus>().PublishAsync(new PublishedOrder("a", 1), Ct);
                var settings = services.GetRequiredService<ISettingsStore>();
                await settings.SetAsync(SettingsScope.Global, "tests.days", "14", null, cancellationToken: Ct);
                await settings.SetAsync(SettingsScope.Global, "tests.note", "\"a\"", null, cancellationToken: Ct);
                var workflows = services.GetRequiredService<IWorkflows>();
                await workflows.StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput("check"), "run-1", Ct);
                await workflows.SignalAsync(ScriptedWorkflow.Approval, "run-1", new Approval(true), Ct);
            });
        }

        public async Task<Guid> SendAsync<T>(T message) where T : class {
            var id = Guid.Empty;
            await InAsync(async services => id = (await services.GetRequiredService<IQueue<T>>().EnqueueAsync(message, Ct)).Id);
            return id;
        }

        public Task ReadJournalsAsync() {
            return Services.GetRequiredService<IJournalTestSupport>().RunAsync(Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);
        }

        public Task InAsync(Func<IServiceProvider, Task> work) {
            return RunInScopeAsync(async (services, _) => {
                await work(services);
                return true;
            }, cancellationToken: Ct);
        }

        public Task ExecuteAsync(SqlInterpolatedStringHandler sql) {
            var statement = new SqlStatement(sql);
            return InAsync(services => services.GetRequiredService<ISqlSession>().ExecuteAsync(statement, Ct));
        }

        public Task<(int ExitCode, string Output, string Error)> CheckAsync(params string[] args) {
            return ContractCheckRun.RunAsync(Registrations, ["check", .. args]);
        }

        /// <summary>Every row a check reads, by number and by what a change would leave.</summary>
        public Task<string> SnapshotAsync() {
            return RunInScopeAsync(async (services, ct) => {
                var sql = services.GetRequiredService<ISqlSession>();
                return string.Join(' ',
                    await sql.QueryValueAsync<long>($"SELECT count(*) FROM elarion_queue_messages WHERE attempt = 0 AND state IN ('waiting', 'dead')", ct),
                    await sql.QueryValueAsync<long>($"SELECT count(*) FROM elarion_journal_inbox", ct),
                    await sql.QueryValueAsync<long>($"SELECT count(*) FROM elarion_journal_consumers", ct),
                    await sql.QueryValueAsync<long>($"SELECT count(*) FROM elarion_settings WHERE version = 1", ct),
                    await sql.QueryValueAsync<long>($"SELECT count(*) FROM elarion_workflow_runs WHERE advances = 0", ct),
                    await sql.QueryValueAsync<long>($"SELECT count(*) FROM elarion_workflow_steps", ct),
                    await sql.QueryValueAsync<long>($"SELECT count(*) FROM elarion_workflow_signals", ct));
            }, cancellationToken: Ct);
        }

        // A database whose tables a test drops is no other test's.
        protected override string DatabasePool => $"{GetType().FullName}{(dropsTables ? $"-{Guid.NewGuid():N}" : "")}";

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
            builder.Configuration["Elarion:Queues:RunWorker"] = "false";
            builder.Configuration["Elarion:Journals:RunWorker"] = "false";
            builder.Services.AddLogging();
            builder.Services.AddElarionMigrations(options => options.ApplyOnStartup = false);
            ElarionComposition.Compose(builder, elarion => {
                if (postgreSql) elarion.UsePostgreSql(database.ConnectionString);
                else elarion.UseSqlite(database.ConnectionString);
            }, elarion => {
                var services = elarion.Services;
                MessagingJournalsPackageDefaults.Register(elarion);
                JobsPackageDefaults.Register(elarion);
                services.AddSingleton(new QueueScript());
                services.AddSingleton(new JournalScript());
                services.AddSingleton(new EventScript());
                QueueTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
                JournalTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
                EventTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
                WorkflowTestRegistration.Add(services, new StepScript());
                if (postgreSql) {
                    DurableObjectTestRegistration.Add(services);
                    ClientCommandTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
                    ClientCommandsPackageDefaults.Register(elarion);
                }

                services.ConfigureElarionJson(static json => json.TypeInfoResolvers.Add(ContractCheckJsonContext.Default));
                var setting = new SettingDefinitionOptions { Scopes = [SettingsScope.GlobalKind] };
                services.AddElarionSettings(settings => settings.AddDefinitions([
                    new SettingDefinition<int>("tests.days", setting, 7), new SettingDefinition<string>("tests.note", setting)
                ]));
                services.AddElarionSqlSettings();
                configure?.Invoke(services);
            }, static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
            Registrations = builder.Services;
            _host = builder.Build();
            return ValueTask.FromResult(_host.Services);
        }

        protected override ValueTask StopHostAsync() {
            _host?.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Runs <c>contracts</c> with the command the registrations hold, as the command line finds it.</summary>
internal static class ContractCheckRun {
    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(IServiceCollection services, params string[] args) {
        var command = services.Where(static descriptor => descriptor.ServiceType == typeof(IElarionCommand) && !descriptor.IsKeyedService)
            .Select(static descriptor => descriptor.ImplementationInstance).OfType<IElarionCommand>()
            .Single(static command => command.Groups.Contains("contracts"));
        var output = new StringWriter { NewLine = "\n" };
        var error = new StringWriter { NewLine = "\n" };
        var exitCode = await command.RunAsync(new ElarionCommandContext {
            Services = services,
            Configuration = new ConfigurationBuilder().Build(),
            Environment = new Jobs.JobStatusCommandTests.CommandEnvironment(),
            Arguments = ["contracts", .. args],
            Output = output,
            Error = error
        }, TestContext.Current.CancellationToken);
        return (exitCode, output.ToString(), error.ToString());
    }
}

[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
internal sealed partial class ContractCheckJsonContext : JsonSerializerContext;
