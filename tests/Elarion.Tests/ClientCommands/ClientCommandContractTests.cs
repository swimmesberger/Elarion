using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.MultiTenancy;
using Elarion.ClientCommands;
using Elarion.Queues;
using Elarion.Tests.Connections.Commands;
using Elarion.Tests.Devices;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.ClientCommands;

/// <summary>What spec 0144 says of client commands, for every implementation (FR-003 to FR-008, FR-012 to FR-019, FR-023).</summary>
public abstract class ClientCommandContractTests {
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract Task<IServiceProvider> ServicesAsync();

    private async Task<CommandCaller> CallerAsync(string? tenant = null) {
        return new CommandCaller(await ServicesAsync(), tenant);
    }

    [Fact]
    public async Task FR005_FR006_FR015_CommandsRunOneAfterTheOther() {
        await using var caller = await CallerAsync();
        var first = await caller.SendAsync(new UpdateKiosk("4.2", "ä"));
        var second = await caller.SendAsync(new UpdateKiosk("4.3"));
        var sentAt = caller.Now;
        (await caller.StateAsync(first)).Should().Be(ClientCommandState.Waiting);

        var run = (await caller.TakeAsync())!;
        run.Id.Should().Be(first);
        run.Name.Should().Be("kiosk.update");
        run.Arguments.GetProperty("version").GetString().Should().Be("4.2");
        run.Arguments.GetProperty("note").GetString().Should().Be("ä");
        run.ExpiresAt.Should().Be(sentAt + TimeSpan.FromMinutes(2));
        run.RunsFor.Should().Be(TimeSpan.FromMinutes(10));
        (await caller.TakeAsync())!.Id.Should().Be(first, "it was not answered");
        (await caller.Commands.GetResultAsync<KioskUpdated>(first, Ct)).Error.Code.Should().Be(ClientCommandErrorCodes.CommandOpen);

        caller.Time.Advance(TimeSpan.FromMinutes(1));
        var running = (await caller.ReportAsync(first, ClientCommandState.Running))!;
        running.State.Should().Be(ClientCommandState.Running);
        running.SentAt.Should().Be(sentAt);
        running.ExpiresAt.Should().Be(caller.Now + TimeSpan.FromMinutes(10), "it has the time it may run (FR-004)");
        caller.Time.Advance(TimeSpan.FromMinutes(5));
        (await caller.ReportAsync(first, ClientCommandState.Running)).Should().BeNull("it is given its time once");
        (await caller.Commands.FindAsync(first, Ct))!.ExpiresAt.Should().Be(running.ExpiresAt);
        (await caller.TakeAsync())!.Id.Should().Be(first, "it runs");

        var ended = (await caller.ReportAsync(first, ClientCommandState.Succeeded, """{"from":"4.1","to":"4.2"}"""))!;
        ended.State.Should().Be(ClientCommandState.Succeeded);
        ended.EndedAt.Should().Be(caller.Now);
        ended.Result!.Value.GetProperty("to").GetString().Should().Be("4.2");
        (await caller.Commands.GetResultAsync<KioskUpdated>(first, Ct)).Value.Should().Be(new KioskUpdated("4.1", "4.2"));

        // The second one waited longer than it may.
        (await caller.TakeAsync()).Should().BeNull();
        (await caller.StateAsync(second)).Should().Be(ClientCommandState.Expired);
        (await caller.Commands.GetResultAsync<KioskUpdated>(second, Ct)).Error.Code
            .Should().Be(ClientCommandErrorCodes.CommandUnsuccessful);
        (await caller.Commands.GetResultAsync<KioskUpdated>(Guid.CreateVersion7(), Ct)).Error.Code
            .Should().Be(ClientCommandErrorCodes.CommandNotFound);
    }

    [Fact]
    public async Task FR019_AReport_AnswersTheCommandOnlyWhenItChangedIt() {
        await using var caller = await CallerAsync();
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        await caller.TakeAsync();

        (await caller.ReportAsync(command, ClientCommandState.Failed, error: "disk full", principal: "another")).Should().BeNull();
        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Sent);
        var failed = await caller.ReportAsync(command, ClientCommandState.Failed, error: "disk full");
        failed!.Error.Should().Be("disk full");
        (await caller.ReportAsync(command, ClientCommandState.Failed, error: "disk full")).Should().BeNull("it arrived twice");
        (await caller.ReportAsync(command, ClientCommandState.Succeeded)).Should().BeNull("it has ended");
        (await caller.ReportAsync(command, ClientCommandState.Running)).Should().BeNull("it has ended");
        (await caller.ReportAsync(Guid.CreateVersion7(), ClientCommandState.Succeeded)).Should().BeNull("nobody sent it");
        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Failed);
        (await caller.Commands.GetResultAsync<KioskUpdated>(command, Ct)).Error.Message.Should().Contain("disk full");
    }

    [Fact]
    public async Task FR019_AReportThatCannotBeAccepted_IsRefused() {
        await using var caller = await CallerAsync();
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        await caller.TakeAsync();
        var tooLarge = JsonElement.Parse('"' + new string('x', ClientCommandLimits.MaxBytes) + '"');
        foreach (var report in new ClientCommandReport[] {
                     new() { Id = command, State = ClientCommandState.Waiting },
                     new() { Id = command, State = ClientCommandState.Sent },
                     new() { Id = command, State = ClientCommandState.Expired },
                     new() { Id = command, State = ClientCommandState.Cancelled },
                     new() { Id = command, State = ClientCommandState.Succeeded, Result = tooLarge },
                     new() { Id = command, State = ClientCommandState.Succeeded, Result = default(JsonElement) },
                     new() { Id = command, State = ClientCommandState.Failed, Error = new string('x', 501) },
                     new() { Id = command, State = ClientCommandState.Failed, Error = "a\0b" }
                 })
            (await caller.Inbox.ReportAsync(caller.Principal, report, Ct)).Error.Code.Should().Be(ClientCommandErrorCodes.ReportInvalid);

        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Sent);
        (await caller.ReportAsync(command, ClientCommandState.Failed, error: new string('x', 500))).Should().NotBeNull();
    }

    [Fact]
    public async Task FR003_AtMostAHundredAreOpen_AndArgumentsHaveALimit() {
        await using var caller = await CallerAsync();
        for (var index = 0; index < ClientCommandLimits.MaxOpen; index++) await caller.SendAsync(new UpdateKiosk("4.2"));

        (await caller.Commands.SendAsync(caller.Principal, new UpdateKiosk("4.2"), cancellationToken: Ct)).Error.Code
            .Should().Be(ClientCommandErrorCodes.CommandsFull);
        (await caller.Commands.SendAsync(caller.Principal + "-b", new UpdateKiosk("4.2"), cancellationToken: Ct)).IsSuccess
            .Should().BeTrue("another principal has its own");
        var large = async () => await caller.SendAsync(new UpdateKiosk(new string('x', ClientCommandLimits.MaxBytes)));
        await large.Should().ThrowAsync<ArgumentException>().WithMessage("*larger than 16384 bytes*");
    }

    [Fact]
    public async Task FR004_ExpiryIsTheDeclarationsOrTheCalls_AndHasLimits() {
        await using var caller = await CallerAsync();

        (await caller.Commands.FindAsync(await caller.SendAsync(new ShowMessage("a")), Ct))!.ExpiresAt
            .Should().Be(caller.Now + TimeSpan.FromSeconds(30));
        (await caller.Commands.FindAsync(await caller.SendAsync(new ShowMessage("a"), TimeSpan.FromDays(30)), Ct))!.ExpiresAt
            .Should().Be(caller.Now + TimeSpan.FromDays(30));
        foreach (var expires in new[] { TimeSpan.FromSeconds(4), TimeSpan.FromDays(31) }) {
            var send = async () => await caller.SendAsync(new ShowMessage("a"), expires);
            await send.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }
    }

    [Fact]
    public async Task FR004_FR015_ACommandWhoseTimeIsOver_IsNotAnswered_ButItsOutcomeCountsForAMoment() {
        await using var caller = await CallerAsync();
        var sent = await caller.SendAsync(new ShowMessage("a"));
        await caller.TakeAsync();
        caller.Time.Advance(TimeSpan.FromSeconds(31));
        (await caller.TakeAsync()).Should().BeNull();
        (await caller.ReportAsync(sent, ClientCommandState.Succeeded)).Should().NotBeNull("the outcome was under way");

        var running = await caller.SendAsync(new ShowMessage("b"));
        var next = await caller.SendAsync(new UpdateKiosk("4.2"));
        await caller.TakeAsync();
        await caller.ReportAsync(running, ClientCommandState.Running);
        caller.Time.Advance(TimeSpan.FromSeconds(60) + LedgerCommand.Grace);

        (await caller.TakeAsync())!.Id.Should().Be(next, "a client that died does not hold up the next one");
        (await caller.StateAsync(running)).Should().Be(ClientCommandState.Expired);
        (await caller.ReportAsync(running, ClientCommandState.Succeeded)).Should().BeNull();
    }

    [Fact]
    public async Task FR007_Replace_CancelsWhatWaits_AndCancelWhatWasNotSent() {
        await using var caller = await CallerAsync();
        var sent = await caller.SendAsync(new ShowMessage("a"));
        await caller.TakeAsync();
        var other = await caller.SendAsync(new UpdateKiosk("4.2"));
        var replaced = await caller.SendAsync(new ShowMessage("b"));
        var newest = await caller.SendAsync(new ShowMessage("c"));

        (await caller.StateAsync(sent)).Should().Be(ClientCommandState.Sent);
        (await caller.StateAsync(other)).Should().Be(ClientCommandState.Waiting);
        (await caller.StateAsync(replaced)).Should().Be(ClientCommandState.Cancelled);
        (await caller.StateAsync(newest)).Should().Be(ClientCommandState.Waiting);

        (await caller.Commands.CancelAsync(sent, Ct)).Error.Code.Should().Be(ClientCommandErrorCodes.CommandSent);
        (await caller.Commands.CancelAsync(replaced, Ct)).Error.Code.Should().Be(ClientCommandErrorCodes.CommandSent);
        (await caller.Commands.CancelAsync(Guid.CreateVersion7(), Ct)).Error.Code.Should().Be(ClientCommandErrorCodes.CommandNotFound);
        (await caller.Commands.CancelAsync(other, Ct)).Value.State.Should().Be(ClientCommandState.Cancelled);
        await caller.ReportAsync(sent, ClientCommandState.Succeeded);
        (await caller.TakeAsync())!.Id.Should().Be(newest);
    }

    [Fact]
    public async Task FR008_TheCommandsOfAPrincipal_AreReadInPages_TheNewestFirst() {
        await using var caller = await CallerAsync();
        var sent = new List<Guid>();
        for (var index = 0; index < 5; index++) sent.Add(await caller.SendAsync(new UpdateKiosk("4.2")));
        sent.Reverse();

        var first = await caller.Commands.ListAsync(caller.Principal, new ClientCommandQuery { Limit = 3 }, Ct);
        var second = await caller.Commands.ListAsync(caller.Principal, new ClientCommandQuery { Limit = 3, Before = first.Next }, Ct);

        first.Items.Concat(second.Items).Select(static command => command.Id).Should().Equal(sent);
        second.Next.Should().BeNull();
        first.Items.Should().OnlyContain(command => command.PrincipalId == caller.Principal && command.TenantId == null);
        (await caller.Commands.ListAsync("nobody", cancellationToken: Ct)).Items.Should().BeEmpty();
    }

    // The first review of the spec: one key per principal alone let the commands of one tenant hold up those of another.
    [Fact]
    public async Task FR012_FR013_TheSamePrincipalId_InTwoTenantsAndInNone_IsThreePrincipals() {
        await using var none = await CallerAsync();
        await using var acme = new CommandCaller(none.Root, "acme", none.Principal);
        await using var globex = new CommandCaller(none.Root, "globex", none.Principal);
        CommandCaller[] callers = [none, acme, globex];
        var sent = new Dictionary<CommandCaller, Guid>();
        foreach (var caller in callers) sent[caller] = await caller.SendAsync(new ShowMessage("a"));

        foreach (var caller in callers) {
            (await caller.TakeAsync())!.Id.Should().Be(sent[caller], "nobody waits for another tenant");
            await caller.SendAsync(new ShowMessage("b"));
        }

        foreach (var other in new[] { none, globex }) {
            (await other.ReportAsync(sent[acme], ClientCommandState.Running)).Should().BeNull();
            (await other.ReportAsync(sent[acme], ClientCommandState.Succeeded)).Should().BeNull();
        }

        (await acme.StateAsync(sent[acme])).Should().Be(ClientCommandState.Sent);
        (await globex.Commands.FindAsync(sent[acme], Ct)).Should().BeNull();
        (await globex.Commands.CancelAsync(sent[acme], Ct)).Error.Code.Should().Be(ClientCommandErrorCodes.CommandNotFound);
        (await globex.Commands.ListAsync(none.Principal, cancellationToken: Ct)).Items.Should().HaveCount(2)
            .And.OnlyContain(static command => command.TenantId == "globex" && command.State != ClientCommandState.Cancelled);
        (await none.Commands.FindAsync(sent[acme], Ct))!.TenantId.Should().Be("acme", "a caller in no tenant sees every one");
        (await none.Commands.ListAsync(none.Principal, cancellationToken: Ct)).Items.Select(static command => command.TenantId)
            .Distinct().Should().BeEquivalentTo([null, "acme", "globex"]);
        foreach (var caller in callers) (await caller.ReportAsync(sent[caller], ClientCommandState.Succeeded)).Should().NotBeNull();
    }

    [Fact]
    public async Task FR012_TheLimitIsThatOfAPrincipalInItsTenant() {
        await using var none = await CallerAsync();
        await using var acme = new CommandCaller(none.Root, "acme", none.Principal);
        for (var index = 0; index < ClientCommandLimits.MaxOpen; index++) await acme.SendAsync(new UpdateKiosk("4.2"));

        await none.SendAsync(new UpdateKiosk("4.2"));

        (await acme.Commands.SendAsync(acme.Principal, new UpdateKiosk("4.2"), cancellationToken: Ct)).Error.Code
            .Should().Be(ClientCommandErrorCodes.CommandsFull);
    }

    [Fact]
    public async Task FR013_WhoIsInNoTenant_NamesOne_AndACallerInATenantNamesNoOther() {
        await using var none = await CallerAsync();
        await using var acme = new CommandCaller(none.Root, "acme", none.Principal);
        await using var system = new CommandCaller(none.Root, "globex", none.Principal);
        var toAcme = new ClientCommandOptions { TenantId = "acme" };

        var first = (await none.Commands.SendAsync(none.Principal, new UpdateKiosk("4.2"), toAcme, Ct)).Value;
        Guid second;
        using (system.Services.GetRequiredService<ITenantContext>().SystemScope())
            second = (await system.Commands.SendAsync(none.Principal, new UpdateKiosk("4.3"), toAcme, Ct)).Value;
        (await acme.Commands.SendAsync(none.Principal, new UpdateKiosk("4.4"), toAcme, Ct)).IsSuccess.Should().BeTrue("it is its own");

        (await none.TakeAsync()).Should().BeNull();
        (await acme.TakeAsync())!.Id.Should().Be(first);
        await acme.ReportAsync(first, ClientCommandState.Succeeded);
        (await acme.TakeAsync())!.Id.Should().Be(second);
        var foreign = async () => await acme.Commands.SendAsync(none.Principal, new UpdateKiosk("4.2"),
            new ClientCommandOptions { TenantId = "globex" }, Ct);
        await foreign.Should().ThrowAsync<ArgumentException>().WithMessage("*'globex'*'acme'*");
        (await none.Commands.CancelAsync((await acme.Commands.ListAsync(none.Principal, cancellationToken: Ct)).Items[0].Id, Ct))
            .Value.TenantId.Should().Be("acme", "work in no tenant cancels every one");
    }

    [Fact]
    public async Task FR016_AWatcher_GetsWhatIsNext_AndThenEachOneThatFollows() {
        await using var caller = await CallerAsync();
        var first = await caller.SendAsync(new UpdateKiosk("4.2"));
        await using var watch = new Watch(caller);
        await watch.HasAsync(first);

        var second = await caller.SendAsync(new UpdateKiosk("4.3"));
        await caller.ReportAsync(first, ClientCommandState.Running);
        await caller.ReportAsync(first, ClientCommandState.Succeeded);
        await watch.HasAsync(first, second);
        await caller.ReportAsync(second, ClientCommandState.Succeeded);
        var third = await caller.SendAsync(new UpdateKiosk("4.4"));

        await watch.HasAsync(first, second, third);
    }

    [Fact]
    public async Task FR015_FR016_WhoWatchesAgain_GetsTheSameCommandAgain_AndSoDoTwoWhoWatch() {
        await using var caller = await CallerAsync();
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        await using (var broken = new Watch(caller)) await broken.HasAsync(command);

        await using var one = new Watch(caller);
        await using var two = new Watch(caller);

        await one.HasAsync(command);
        await two.HasAsync(command);
    }

    [Fact]
    public async Task FR016_AWatcher_GetsTheNextOne_WhenTheTimeOfTheOneBeforeIsOver() {
        await using var caller = await CallerAsync();
        var first = await caller.SendAsync(new ShowMessage("a"));
        await using var watch = new Watch(caller);
        await watch.HasAsync(first);
        var second = await caller.SendAsync(new UpdateKiosk("4.2"));

        caller.Time.Advance(TimeSpan.FromSeconds(30) + LedgerCommand.Grace);

        await watch.HasAsync(first, second);
    }

    [Fact]
    public async Task FR017_AWatch_IsInTheTenantOfItsCaller_AndEndsWithItsToken() {
        await using var none = await CallerAsync();
        await using var acme = new CommandCaller(none.Root, "acme", none.Principal);
        await using var watch = new Watch(acme);
        await none.SendAsync(new UpdateKiosk("4.1"));
        var command = await acme.SendAsync(new UpdateKiosk("4.2"));

        await watch.HasAsync(command);
        await watch.StopAsync();

        watch.Ended.Should().BeOfType<OperationCanceledException>();
        watch.Commands.Should().Equal(command);
    }

    [Fact]
    public async Task ACommandNoModuleDeclares_CannotBeSent() {
        await using var caller = await CallerAsync();

        var send = async () => await caller.Commands.SendAsync(caller.Principal, new Undeclared(), cancellationToken: Ct);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no declared client command*");
    }

    private sealed record Undeclared : IClientCommand;
}

/// <summary>One caller: a scope, in a tenant or in none, and the principal it speaks of.</summary>
internal sealed class CommandCaller : IAsyncDisposable {
    private readonly AsyncServiceScope _scope;
    private readonly IDisposable? _tenant;

    public CommandCaller(IServiceProvider root, string? tenant = null, string? principal = null) {
        Root = root;
        Principal = principal ?? "kiosk-" + Guid.CreateVersion7().ToString("N");
        _scope = root.CreateAsyncScope();
        _tenant = tenant is null ? null : Services.GetRequiredService<ITenantContext>().Scope(tenant);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public IServiceProvider Root { get; }

    public string Principal { get; }

    public IServiceProvider Services => _scope.ServiceProvider;

    public IClientCommands Commands => Services.GetRequiredService<IClientCommands>();

    public IClientCommandInbox Inbox => Services.GetRequiredService<IClientCommandInbox>();

    public FakeTimeProvider Time => (FakeTimeProvider)Root.GetRequiredService<TimeProvider>();

    public DateTimeOffset Now => CommandTimes.Now(Time);

    public async Task<Guid> SendAsync(IClientCommand command, TimeSpan? expires = null) {
        return (await Commands.SendAsync(Principal, command, new ClientCommandOptions { Expires = expires }, Ct)).Value;
    }

    public ValueTask<ClientCommandToRun?> TakeAsync() {
        return Inbox.TakeAsync(Principal, Ct);
    }

    public async Task<SentClientCommand?> ReportAsync(Guid id, ClientCommandState state, string? result = null, string? error = null,
        string? principal = null) {
        return (await Inbox.ReportAsync(principal ?? Principal, new ClientCommandReport {
            Id = id, State = state, Result = result is null ? null : JsonElement.Parse(result), Error = error
        }, Ct)).Value;
    }

    public async Task<ClientCommandState> StateAsync(Guid command) {
        return (await Commands.FindAsync(command, Ct))!.State;
    }

    public async ValueTask DisposeAsync() {
        _tenant?.Dispose();
        await _scope.DisposeAsync();
    }
}

/// <summary>A client that watches, and what it got.</summary>
internal sealed class Watch : IAsyncDisposable {
    private readonly List<Guid> _commands = [];
    private readonly Task _loop;
    private readonly CancellationTokenSource _stop = new();

    public Watch(CommandCaller caller) {
        var commands = caller.Inbox.WatchAsync(caller.Principal, _stop.Token);
        _loop = Task.Run(async () => {
            try {
                await foreach (var command in commands)
                    lock (_commands)
                        _commands.Add(command.Id);
            }
            catch (Exception ex) {
                Ended = ex;
            }
        });
    }

    public Exception? Ended { get; private set; }

    public IReadOnlyList<Guid> Commands {
        get {
            lock (_commands) return [.. _commands];
        }
    }

    public async Task HasAsync(params Guid[] commands) {
        await DeviceOpenWorkContractTests.Eventually(() => Commands.Count >= commands.Length);
        Commands.Should().Equal(commands);
    }

    public async Task StopAsync() {
        await _stop.CancelAsync();
        await _loop;
    }

    public async ValueTask DisposeAsync() {
        await StopAsync();
        _stop.Dispose();
    }
}

/// <summary>The contract in memory (FR-023).</summary>
public sealed class InMemoryClientCommandTests : ClientCommandContractTests, IAsyncDisposable {
    private readonly ServiceProvider _services = ClientCommandTestsModuleElarionModuleServices.ConfigureDefaultServices(
            new ServiceCollection()
                .AddLogging()
                .AddSingleton<TimeProvider>(DeviceClock.Create())
                .AddSingleton<ITenantResolver, NoTenantResolver>()
                .AddElarionTenantScoping()
                .AddElarionInMemoryClientCommands())
        .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    protected override Task<IServiceProvider> ServicesAsync() {
        return Task.FromResult<IServiceProvider>(_services);
    }

    public ValueTask DisposeAsync() {
        return _services.DisposeAsync();
    }
}

/// <summary>The contract on PostgreSQL, each test on a node of its own that runs what a host runs.</summary>
public abstract class PostgreSqlClientCommandContractTests(PostgreSqlClientCommandsFixture fixture, StoreHost kind)
    : ClientCommandContractTests, IAsyncDisposable {
    private CommandNode? _node;

    protected override async Task<IServiceProvider> ServicesAsync() {
        _node = await CommandNode.StartAsync(fixture.CreatePeer(await fixture.GetHostAsync(kind)));
        return _node.Host.Services;
    }

    public async ValueTask DisposeAsync() {
        if (_node is not null) await _node.DisposeAsync();
    }
}

/// <summary>The contract on the SQL session alone.</summary>
[Trait("Category", "Integration")]
public sealed class SqlClientCommandTests(PostgreSqlClientCommandsFixture fixture)
    : PostgreSqlClientCommandContractTests(fixture, StoreHost.Sql), IClassFixture<PostgreSqlClientCommandsFixture>;

/// <summary>The contract with an EF Core context in the session.</summary>
[Trait("Category", "Integration")]
public sealed class EntityFrameworkClientCommandTests(PostgreSqlClientCommandsFixture fixture)
    : PostgreSqlClientCommandContractTests(fixture, StoreHost.EntityFrameworkCore), IClassFixture<PostgreSqlClientCommandsFixture>;

/// <summary>Hosts with client commands on PostgreSQL.</summary>
public sealed class PostgreSqlClientCommandsFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddSingleton<TimeProvider>(DeviceClock.Create());
        services.AddSingleton<ITenantResolver, NoTenantResolver>();
        services.AddElarionTenantScoping();
        services.AddElarionPostgreSqlClientCommands();
        ClientCommandTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
    }
}

/// <summary>A host whose watches run.</summary>
internal sealed class CommandNode(StoreTestHost host, bool owned) : IAsyncDisposable {
    public StoreTestHost Host => host;

    public ClientCommandWatches Watches => host.Services.GetRequiredService<ClientCommandWatches>();

    public static async Task<CommandNode> StartAsync(StoreTestHost host, bool owned = true) {
        var node = new CommandNode(host, owned);
        await node.Watches.StartAsync(TestContext.Current.CancellationToken);
        return node;
    }

    public async ValueTask DisposeAsync() {
        await Watches.StopAsync(CancellationToken.None);
        if (owned) await host.DisposeAsync();
    }
}
