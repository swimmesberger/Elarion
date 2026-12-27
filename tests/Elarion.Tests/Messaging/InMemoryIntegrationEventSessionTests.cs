using AwesomeAssertions;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Messaging.InMemory;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Messaging;

/// <summary>
/// The in-memory integration bus follows the unit of work it is published in on every host, not only through an EF Core
/// context: on the SQL session (here SQLite, no EF Core) the buffer takes part in the session's transaction, so a commit
/// delivers, a rollback drops, and a rollback to a savepoint drops what was published after it. Outside a transaction an
/// event is delivered at once, as the job store writes its jobs at once.
/// </summary>
/// <remarks>
/// Absence is asserted without a delay: the pump has one reader and delivers in order, so once a sentinel published
/// after the event under test has arrived, the event would have arrived before it.
/// </remarks>
public sealed class InMemoryIntegrationEventSessionTests {
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task OnTheSqlSession_ACommittedUnitOfWork_DeliversItsEvent() {
        await using var host = await Host.StartAsync(static services => services.AddElarionSqlite("Data Source=:memory:"));

        await using (var scope = host.Provider.CreateAsyncScope()) {
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
            await using var tx = await uow.BeginAsync(new UnitOfWorkOptions(), host.Ct);
            await bus.PublishAsync(new SampleEvent("committed"), host.Ct);
            await tx.CommitAsync(host.Ct);
        }

        await host.Recorder.WaitForSentinelAsync(host.Provider, host.Ct);
        host.Recorder.Items.Should().Equal("committed");
    }

    [Fact]
    public async Task OnTheSqlSession_ACallerCancellingRightAfterTheCommit_StillGetsItsEventDelivered() {
        await using var host = await Host.StartAsync(static services => services.AddElarionSqlite("Data Source=:memory:"));
        using var caller = new CancellationTokenSource();

        await using (var scope = host.Provider.CreateAsyncScope()) {
            // Enlisted before the buffer, so it leaves first: a client that disconnects the moment the commit is durable.
            scope.ServiceProvider.GetRequiredService<ISqlSessionEnlistment>().Enlist(new CancelOnCommit(caller));
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
            await using var tx = await uow.BeginAsync(new UnitOfWorkOptions(), host.Ct);
            await bus.PublishAsync(new SampleEvent("committed"), host.Ct);
            await tx.CommitAsync(caller.Token);
        }

        await host.Recorder.WaitForSentinelAsync(host.Provider, host.Ct);
        host.Recorder.Items.Should().Equal("committed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnTheSqlSession_AUnitOfWorkThatRollsBack_DropsItsEvent(bool explicitRollback) {
        await using var host = await Host.StartAsync(static services => services.AddElarionSqlite("Data Source=:memory:"));

        await using (var scope = host.Provider.CreateAsyncScope()) {
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
            await using var tx = await uow.BeginAsync(new UnitOfWorkOptions(), host.Ct);
            await bus.PublishAsync(new SampleEvent("rolled back"), host.Ct);
            // Disposing an uncommitted unit of work rolls it back as well.
            if (explicitRollback) await tx.RollbackAsync(host.Ct);
        }

        await host.Recorder.WaitForSentinelAsync(host.Provider, host.Ct);
        host.Recorder.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task OnTheSqlSession_ARollbackToASavepoint_DropsOnlyTheEventsPublishedAfterIt() {
        await using var host = await Host.StartAsync(static services => services.AddElarionSqlite("Data Source=:memory:"));

        await using (var scope = host.Provider.CreateAsyncScope()) {
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
            await using var tx = await uow.BeginAsync(new UnitOfWorkOptions(), host.Ct);
            await bus.PublishAsync(new SampleEvent("before"), host.Ct);
            await tx.CreateSavepointAsync("failure", host.Ct);
            await bus.PublishAsync(new SampleEvent("undone"), host.Ct);
            // The idempotency decorator's shape: undo the command's work, keep the transaction and commit it.
            await tx.RollbackToSavepointAsync("failure", host.Ct);
            await bus.PublishAsync(new SampleEvent("after"), host.Ct);
            await tx.CommitAsync(host.Ct);
        }

        await host.Recorder.WaitForSentinelAsync(host.Provider, host.Ct);
        host.Recorder.Items.Should().Equal("before", "after");
    }

    [Fact]
    public async Task OnTheSqlSession_ANestedUnitOfWorkThatRollsBack_DropsOnlyItsOwnEvents() {
        await using var host = await Host.StartAsync(static services => services.AddElarionSqlite("Data Source=:memory:"));

        await using (var scope = host.Provider.CreateAsyncScope()) {
            await PublishNestedAsync(scope.ServiceProvider, host.Ct);
        }

        await host.Recorder.WaitForSentinelAsync(host.Provider, host.Ct);
        host.Recorder.Items.Should().Equal("outer", "inner committed");
    }

    [Fact]
    public async Task OnTheSqlSession_AnEventOutsideAUnitOfWork_IsDeliveredAtOnce() {
        await using var host = await Host.StartAsync(static services => services.AddElarionSqlite("Data Source=:memory:"));

        await using var scope = host.Provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
        await bus.PublishAsync(new SampleEvent("at once"), host.Ct);

        // The publishing scope is still open: nothing it does later can hold the event back.
        await host.Recorder.WaitForSentinelAsync(host.Provider, host.Ct);
        host.Recorder.Items.Should().Equal("at once");
    }

    [Fact]
    public async Task WithAContextOnTheSession_ACommittedUnitOfWork_DeliversItsEventOnce() {
        await using var host = await Host.StartAsync(static services => {
            services.AddElarionSqlite("Data Source=:memory:");
            services.AddElarionDbContext<MarkerContext>((options, connection) => options.UseSqlite(connection));
            // The interceptor attached as well: the context replays the session's commit through it, which must not
            // deliver a second time.
            services.AddElarionInMemoryIntegrationEventBus<MarkerContext>();
        });

        await using (var scope = host.Provider.CreateAsyncScope()) {
            var context = scope.ServiceProvider.GetRequiredService<MarkerContext>();
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
            await using var tx = await uow.BeginAsync(new UnitOfWorkOptions(), host.Ct);
            // In the transaction: a database in memory lives only as long as the session keeps its connection open.
            await scope.ServiceProvider.GetRequiredService<ISqlSession>()
                .ExecuteAsync($"CREATE TABLE Markers (Id TEXT PRIMARY KEY)", host.Ct);
            context.Markers.Add(new MarkerRow { Id = Guid.CreateVersion7() });
            await bus.PublishAsync(new SampleEvent("committed"), host.Ct);
            // The session saves the context before it commits.
            await tx.CommitAsync(host.Ct);
        }

        await host.Recorder.WaitForSentinelAsync(host.Provider, host.Ct);
        host.Recorder.Items.Should().Equal("committed");
    }

    [Fact]
    public async Task WithAContextOnTheSession_ANestedUnitOfWorkThatRollsBack_DropsOnlyItsOwnEvents() {
        await using var host = await Host.StartAsync(static services => {
            services.AddElarionSqlite("Data Source=:memory:");
            services.AddElarionDbContext<MarkerContext>((options, connection) => options.UseSqlite(connection));
            services.AddElarionInMemoryIntegrationEventBus<MarkerContext>();
        });

        await using (var scope = host.Provider.CreateAsyncScope()) {
            // Resolving the context enlists it, so it replays every savepoint through the interceptor.
            scope.ServiceProvider.GetRequiredService<MarkerContext>();
            await PublishNestedAsync(scope.ServiceProvider, host.Ct);
        }

        await host.Recorder.WaitForSentinelAsync(host.Provider, host.Ct);
        host.Recorder.Items.Should().Equal("outer", "inner committed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithAContextOffTheSession_ItsOwnTransactionHoldsTheEvent(bool commit) {
        await using var host = await Host.StartAsync(static services => {
            services.AddElarionSqlite("Data Source=:memory:");
            services.AddDbContext<MarkerContext>(options => options.UseSqlite("Data Source=:memory:"));
            services.AddElarionInMemoryIntegrationEventBus<MarkerContext>();
        });

        await using (var scope = host.Provider.CreateAsyncScope()) {
            var context = scope.ServiceProvider.GetRequiredService<MarkerContext>();
            var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
            await using var tx = await context.Database.BeginTransactionAsync(host.Ct);
            await bus.PublishAsync(new SampleEvent("held"), host.Ct);

            await host.Recorder.WaitForSentinelAsync(host.Provider, host.Ct);
            host.Recorder.Items.Should().BeEmpty();

            if (commit) await tx.CommitAsync(host.Ct);
            else await tx.RollbackAsync(host.Ct);
        }

        await host.Recorder.WaitForSentinelAsync(host.Provider, host.Ct);
        host.Recorder.Items.Should().Equal(commit ? ["held"] : []);
    }

    [Fact]
    public async Task WithoutADatabase_AnEventInAUnitOfWork_IsDeliveredAtOnce() {
        // What UseInMemory registers: a unit of work that commits and rolls back nothing, so there is nothing to wait for.
        await using var host = await Host.StartAsync(static services => services.AddElarionInMemoryStores());

        await using (var scope = host.Provider.CreateAsyncScope()) {
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
            await using var tx = await uow.BeginAsync(new UnitOfWorkOptions(), host.Ct);
            await bus.PublishAsync(new SampleEvent("in memory"), host.Ct);

            await host.Recorder.WaitForSentinelAsync(host.Provider, host.Ct);
            host.Recorder.Items.Should().Equal("in memory");
            await tx.CommitAsync(host.Ct);
        }
    }

    // An outer unit of work with a nested one that rolls back and a second nested one that commits.
    private static async Task PublishNestedAsync(IServiceProvider services, CancellationToken ct) {
        var uow = services.GetRequiredService<IUnitOfWork>();
        var bus = services.GetRequiredService<IIntegrationEventBus>();
        await using var outer = await uow.BeginAsync(new UnitOfWorkOptions(), ct);
        await bus.PublishAsync(new SampleEvent("outer"), ct);

        await using (var inner = await uow.BeginAsync(new UnitOfWorkOptions(), ct)) {
            await bus.PublishAsync(new SampleEvent("inner rolled back"), ct);
            await inner.RollbackAsync(ct);
        }

        await using (var inner = await uow.BeginAsync(new UnitOfWorkOptions(), ct)) {
            await bus.PublishAsync(new SampleEvent("inner committed"), ct);
            await inner.CommitAsync(ct);
        }

        await outer.CommitAsync(ct);
    }

    private sealed record SampleEvent(string Value) : IIntegrationEvent;

    private sealed class CancelOnCommit(CancellationTokenSource caller) : ISqlSessionParticipant {
        public void Join(System.Data.Common.DbTransaction transaction) {
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken) {
            return ValueTask.CompletedTask;
        }

        public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
            if (committed) caller.Cancel();
            return ValueTask.CompletedTask;
        }

        public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MarkerRow {
        public Guid Id { get; set; }
    }

    private sealed class MarkerContext(DbContextOptions<MarkerContext> options) : DbContext(options) {
        public DbSet<MarkerRow> Markers => Set<MarkerRow>();
    }

    /// <summary>A started provider with the in-memory bus and a recording consumer, stopped on dispose.</summary>
    private sealed class Host : IAsyncDisposable {
        private readonly CancellationTokenSource _cts = new(WaitTimeout);
        private IHostedService? _pump;

        private Host(ServiceProvider provider, EventRecorder recorder) {
            Provider = provider;
            Recorder = recorder;
        }

        public ServiceProvider Provider { get; }

        public EventRecorder Recorder { get; }

        public CancellationToken Ct => _cts.Token;

        public static async Task<Host> StartAsync(Action<IServiceCollection> configure) {
            var recorder = new EventRecorder();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(recorder);
            services.AddSingleton(new EventSubscriptionDescriptor {
                EventType = typeof(SampleEvent),
                Plane = EventPlane.Integration,
                ServiceType = typeof(EventRecorder),
                Order = 0,
                InvokeAsync = static (sp, evt, _, _) => {
                    sp.GetRequiredService<EventRecorder>().Add(((SampleEvent)evt).Value);
                    return ValueTask.CompletedTask;
                }
            });
            configure(services);
            services.AddElarionInMemoryEventBus();
            var host = new Host(services.BuildServiceProvider(), recorder);
            host._pump = host.Provider.GetServices<IHostedService>().OfType<EventDispatchPump>().Single();
            await host._pump.StartAsync(host.Ct);
            return host;
        }

        public async ValueTask DisposeAsync() {
            if (_pump is not null) await _pump.StopAsync(CancellationToken.None);
            await Provider.DisposeAsync();
            _cts.Dispose();
        }
    }

    private sealed class EventRecorder {
        private const string Sentinel = "sentinel";
        private readonly object _gate = new();
        private readonly List<string> _items = [];
        private readonly SemaphoreSlim _sentinel = new(0);

        public IReadOnlyList<string> Items {
            get {
                lock (_gate) {
                    return _items.ToArray();
                }
            }
        }

        public void Add(string item) {
            if (item == Sentinel) {
                _sentinel.Release();
                return;
            }

            lock (_gate) {
                _items.Add(item);
            }
        }

        /// <summary>Publishes a sentinel outside any unit of work and waits until the pump delivered it.</summary>
        public async Task WaitForSentinelAsync(IServiceProvider provider, CancellationToken ct) {
            await using (var scope = provider.CreateAsyncScope()) {
                var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
                await bus.PublishAsync(new SampleEvent(Sentinel), ct);
            }

            await _sentinel.WaitAsync(ct);
        }
    }
}
