using AwesomeAssertions;
using Elarion.Settings;
using Elarion.Abstractions.Pipeline;
using Elarion.Settings.PostgreSql;
using Elarion.Settings.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>
/// Cross-instance change-notification tests for the PostgreSQL <c>LISTEN/NOTIFY</c> settings change source:
/// two independent source+listener pairs over one database — the multi-node topology — where a write observed
/// by one node must fire the other node's watch tokens. The store writes through the SQL session of an EF Core host and
/// of an EF-free host, so <c>pg_notify</c> rides the unit of work's transaction in both. Skips when Docker is
/// unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSettingsChangeSourceIntegrationTests(PostgreSqlSettingsStoreFixture fixture)
    : IClassFixture<PostgreSqlSettingsStoreFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan FireTimeout = TimeSpan.FromSeconds(15);

    // Long enough for a wrongly-sent notification to arrive, short enough to keep the suite fast.
    private static readonly TimeSpan QuietWindow = TimeSpan.FromMilliseconds(750);

    private static string UniqueKey() {
        return $"app:{Guid.NewGuid():N}";
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task WriteOnOneNode_FiresWatcherOnOtherNode(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var nodeA = await ChangeNode.StartAsync(host.ConnectionString, Ct);
        await using var nodeB = await ChangeNode.StartAsync(host.ConnectionString, Ct);
        var key = UniqueKey();
        var fired = WaitForFire(nodeB.Source.Watch(SettingsScope.Global, key));

        await using var scope = host.CreateScope();
        var store = CreateStore(scope, nodeA.Options);
        await store.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);

        await fired.WaitAsync(FireTimeout, Ct);
    }

    [Fact]
    public async Task PublishOnOneNode_FiresMatchingPrefixWatchersEverywhere() {
        var connectionString = await ConnectionStringAsync();
        await using var nodeA = await ChangeNode.StartAsync(connectionString, Ct);
        await using var nodeB = await ChangeNode.StartAsync(connectionString, Ct);

        var matching = WaitForFire(nodeB.Source.Watch(SettingsScope.Global, "app:theme"));
        var otherPrefix = WaitForFire(nodeB.Source.Watch(SettingsScope.Global, "jobs"));
        var otherScope = WaitForFire(nodeB.Source.Watch(SettingsScope.User("someone-else")));
        var local = WaitForFire(nodeA.Source.Watch(SettingsScope.Global, "app:theme"));

        nodeA.Source.Publish(SettingsScope.Global, "app:theme:accent");

        await matching.WaitAsync(FireTimeout, Ct);
        // The publishing node observes its own change through the same loop-back path.
        await local.WaitAsync(FireTimeout, Ct);

        await Task.Delay(QuietWindow, Ct);
        otherPrefix.IsCompleted.Should().BeFalse();
        otherScope.IsCompleted.Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task TransactionalWrite_NotifiesOnlyOnCommit(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var node = await ChangeNode.StartAsync(host.ConnectionString, Ct);
        var key = UniqueKey();
        var fired = WaitForFire(node.Source.Watch(SettingsScope.Global, key));

        await using var scope = host.CreateScope();
        var store = CreateStore(scope, node.Options);
        await using (var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            await store.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);

            // NOTIFY rides the caller's transaction: nothing is delivered before commit.
            await Task.Delay(QuietWindow, Ct);
            fired.IsCompleted.Should().BeFalse();

            await transaction.CommitAsync(Ct);
        }

        await fired.WaitAsync(FireTimeout, Ct);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task RolledBackWrite_NeverNotifies(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var node = await ChangeNode.StartAsync(host.ConnectionString, Ct);
        var key = UniqueKey();
        var fired = WaitForFire(node.Source.Watch(SettingsScope.Global, key));

        await using (var scope = host.CreateScope()) {
            var store = CreateStore(scope, node.Options);
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await store.SetAsync(SettingsScope.Global, key, "v1", null, cancellationToken: Ct);
            await transaction.RollbackAsync(Ct);
        }

        await Task.Delay(QuietWindow, Ct);
        fired.IsCompleted.Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task WriteRolledBackToASavepoint_NeverNotifies(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var node = await ChangeNode.StartAsync(host.ConnectionString, Ct);
        var keptKey = UniqueKey();
        var undoneKey = UniqueKey();
        var kept = WaitForFire(node.Source.Watch(SettingsScope.Global, keptKey));
        var undone = WaitForFire(node.Source.Watch(SettingsScope.Global, undoneKey));

        await using (var scope = host.CreateScope()) {
            var store = CreateStore(scope, node.Options);
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await store.SetAsync(SettingsScope.Global, keptKey, "v1", null, cancellationToken: Ct);
            await transaction.CreateSavepointAsync("sp1", Ct);
            await store.SetAsync(SettingsScope.Global, undoneKey, "v1", null, cancellationToken: Ct);
            await transaction.RollbackToSavepointAsync("sp1", Ct);
            await transaction.CommitAsync(Ct);
        }

        // The NOTIFY issued after the savepoint was rolled back with it; the one before commits with the transaction.
        await kept.WaitAsync(FireTimeout, Ct);
        await Task.Delay(QuietWindow, Ct);
        undone.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task FirstListenEstablishment_FiresPreexistingWatchers() {
        var connectionString = await ConnectionStringAsync();
        // Watch BEFORE the listener starts: notifications sent in that window are lost (the first connect
        // attempt can back off), so the first establishment itself must make watchers re-read — not only
        // reconnects.
        var options = new PostgreSqlSettingsChangeOptions();
        await using var source = new PostgreSqlSettingsChangeSource(
            NpgsqlDataSource.Create(connectionString),
            true,
            options,
            NullLogger<PostgreSqlSettingsChangeSource>.Instance);
        var fired = WaitForFire(source.Watch(SettingsScope.Global));

        var listener = new PostgreSqlSettingsChangeListener(
            source, options, NullLogger<PostgreSqlSettingsChangeListener>.Instance);
        await listener.StartAsync(Ct);
        try {
            await listener.Listening.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await fired.WaitAsync(FireTimeout, Ct);
        }
        finally {
            await listener.StopAsync(CancellationToken.None);
            listener.Dispose();
        }
    }

    [Fact]
    public async Task TerminatedListenConnection_ReconnectsFiresAllWatchers_AndStaysLive() {
        var connectionString = await ConnectionStringAsync();
        await using var node = await ChangeNode.StartAsync(connectionString, Ct);
        var fired = WaitForFire(node.Source.Watch(SettingsScope.Global));

        await TerminateListenBackendsAsync(connectionString, Ct);

        // The re-established LISTEN makes every watcher re-read (changes may have been missed) …
        await fired.WaitAsync(FireTimeout, Ct);

        // … and notifications flow again end-to-end.
        var refired = WaitForFire(node.Source.Watch(SettingsScope.Global));
        node.Source.Publish(SettingsScope.Global, UniqueKey());
        await refired.WaitAsync(FireTimeout, Ct);
    }

    /// <summary>
    /// Kills this test's settings LISTEN backend(s) server-side, simulating a dropped listen connection. Only the
    /// backends of this database that listen on the settings channel: the container is shared with the other store
    /// fixtures, and killing their connections fails their setup with 57P01.
    /// </summary>
    private static async Task TerminateListenBackendsAsync(string connectionString, CancellationToken ct) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT count(*) FILTER (WHERE pg_terminate_backend(pid)) FROM pg_stat_activity " +
            "WHERE pid <> pg_backend_pid() AND datname = current_database() AND query ILIKE 'LISTEN %' " +
            "AND query ILIKE '%' || @channel || '%'";
        command.Parameters.AddWithValue("channel", new PostgreSqlSettingsChangeOptions().ChannelName);
        var terminated = (long)(await command.ExecuteScalarAsync(ct))!;
        terminated.Should().BePositive("the test must drop the listener it is about to watch reconnect");
    }

    /// <summary>The database of the EF-free host: these tests need the settings table, not a store host.</summary>
    private async Task<string> ConnectionStringAsync() {
        return (await fixture.GetHostAsync(StoreHost.Sql)).ConnectionString;
    }

    /// <summary>The store on <paramref name="scope"/>'s session, announcing through the node's channel.</summary>
    private static ISettingsStore CreateStore(StoreScope scope, PostgreSqlSettingsChangeOptions options) {
        // One database: the catalog session is the write's session, so the notification rides its transaction and the
        // after-commit path is never taken.
        var afterCommit = new SessionSettingsChangeNotifier(
            new SettingsChangeDispatch(new Elarion.Settings.InProcess.InProcessSettingsChangeSource(),
                NullLogger<SettingsChangeDispatch>.Instance),
            scope.Get<Elarion.Sql.ISqlSessionEnlistment>());
        return new SqlSettingsStore(scope.Session,
            new PostgreSqlTransactionalSettingsChangeNotifier(options, afterCommit, scope.Get<Elarion.Sql.ISqlCatalogSession>()),
            TimeProvider.System);
    }

    private static Task WaitForFire(IChangeToken token) {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.RegisterChangeCallback(static state => ((TaskCompletionSource)state!).TrySetResult(), completion);
        return completion.Task;
    }

    /// <summary>One "node": a change source with its running listener over a dedicated data source.</summary>
    private sealed class ChangeNode : IAsyncDisposable {
        private readonly PostgreSqlSettingsChangeListener _listener;

        private ChangeNode(
            PostgreSqlSettingsChangeSource source,
            PostgreSqlSettingsChangeListener listener,
            PostgreSqlSettingsChangeOptions options) {
            Source = source;
            _listener = listener;
            Options = options;
        }

        public PostgreSqlSettingsChangeSource Source { get; }

        public PostgreSqlSettingsChangeOptions Options { get; }

        public static async Task<ChangeNode> StartAsync(string connectionString, CancellationToken cancellationToken) {
            var options = new PostgreSqlSettingsChangeOptions();
            var source = new PostgreSqlSettingsChangeSource(
                NpgsqlDataSource.Create(connectionString),
                true,
                options,
                NullLogger<PostgreSqlSettingsChangeSource>.Instance);
            var listener = new PostgreSqlSettingsChangeListener(
                source, options, NullLogger<PostgreSqlSettingsChangeListener>.Instance);

            await listener.StartAsync(cancellationToken);
            await listener.Listening.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return new ChangeNode(source, listener, options);
        }

        public async ValueTask DisposeAsync() {
            await _listener.StopAsync(CancellationToken.None);
            _listener.Dispose();
            await Source.DisposeAsync();
        }
    }
}
