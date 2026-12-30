using System.Transactions;
using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Settings;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Coordination;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>
/// A setting that changes on one node fires the watches of another, with the commit of the write and only then (spec 0150), written
/// in an EF Core host and in an EF-free host. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSettingsChangesTests(PostgreSqlSettingsStoreFixture fixture)
    : IClassFixture<PostgreSqlSettingsStoreFixture>, IAsyncLifetime {
    private readonly List<IAsyncDisposable> _owned = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() {
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() {
        foreach (var owned in _owned) await owned.DisposeAsync();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0150_FR018_AWrite_FiresTheWatchesOfEveryNode_AndNoOther(StoreHost kind) {
        var (here, there) = await NodesAsync(kind);
        var key = UniqueKey();
        var changed = Watch(there, key);
        var changedHere = Watch(here, key);
        var other = Watch(there, UniqueKey());
        var alices = there.Services.GetRequiredService<ISettingsChangeSource>().Watch(SettingsScope.User("alice"), key);

        await using (var scope = here.CreateScope()) await SetAsync(scope, key);

        changedHere.HasChanged.Should().BeTrue("the node that wrote has heard it when the write returns");
        await CatchUpAsync(there);
        changed.HasChanged.Should().BeTrue();
        other.HasChanged.Should().BeFalse();
        alices.HasChanged.Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0150_FR018_AWriteInAUnitOfWork_IsToldWithItsCommit(StoreHost kind) {
        var (here, there) = await NodesAsync(kind);
        var key = UniqueKey();
        var changed = Watch(there, key);

        await using (var scope = here.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await SetAsync(scope, key);
            await CatchUpAsync(there);
            changed.HasChanged.Should().BeFalse();
            await transaction.CommitAsync(Ct);
        }

        await CatchUpAsync(there);
        changed.HasChanged.Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Spec0150_FR018_WhatIsRolledBack_IsNeverTold(StoreHost kind) {
        var (here, there) = await NodesAsync(kind);
        var (kept, undone, discarded) = (UniqueKey(), UniqueKey(), UniqueKey());
        var (keptWatch, undoneWatch, discardedWatch) = (Watch(there, kept), Watch(there, undone), Watch(there, discarded));

        await using (var scope = here.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await SetAsync(scope, discarded);
            await transaction.RollbackAsync(Ct);
        }

        await using (var scope = here.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await SetAsync(scope, kept);
            await transaction.CreateSavepointAsync("sp1", Ct);
            await SetAsync(scope, undone);
            await transaction.RollbackToSavepointAsync("sp1", Ct);
            await transaction.CommitAsync(Ct);
        }

        await CatchUpAsync(there);
        keptWatch.HasChanged.Should().BeTrue();
        undoneWatch.HasChanged.Should().BeFalse();
        discardedWatch.HasChanged.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0150_FR018_AWriteInATransactionScope_IsToldWhenItCompletes(bool completes) {
        var (here, there) = await NodesAsync(StoreHost.Sql);
        var key = UniqueKey();
        var changed = Watch(there, key);

        await using (var scope = here.CreateScope()) {
            using var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
            await SetAsync(scope, key);
            using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled)) await CatchUpAsync(there);
            changed.HasChanged.Should().BeFalse();
            if (completes) transaction.Complete();
        }

        if (completes) {
            await Wait.UntilAsync(() => changed.HasChanged);
            return;
        }

        await CatchUpAsync(here);
        await CatchUpAsync(there);
        changed.HasChanged.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0150_FR014_WhenTheNodeHears_ForTheFirstTimeOrAgain_EveryWatchFires() {
        var (here, _) = await NodesAsync(StoreHost.Sql);
        var there = Own(fixture.CreatePeer(here));

        // Watched before the node listens: a change of that moment is lost.
        await Wait.UntilAsync(FiresAsync(there, () => Task.CompletedTask));
        await HearingAsync(there);

        await Wait.UntilAsync(FiresAsync(there, async () => {
            var hints = (PostgreSqlHints)there.Services.GetRequiredService<INodeHints>();
            (await here.ScalarAsync<bool>("SELECT pg_terminate_backend($1)", hints.ListenerProcessId)).Should().BeTrue();
        }));

        await HearingAsync(there);
        var key = UniqueKey();
        var changed = Watch(there, key);
        await using (var scope = here.CreateScope()) await SetAsync(scope, key);
        await CatchUpAsync(there);
        changed.HasChanged.Should().BeTrue();
    }

    private static Func<bool> FiresAsync(StoreTestHost node, Func<Task> after) {
        var watches = new[] { Watch(node, UniqueKey()), Watch(node, UniqueKey()) };
        var happening = after();
        return () => happening.IsCompletedSuccessfully && watches.All(static watch => watch.HasChanged);
    }

    private async Task<(StoreTestHost Here, StoreTestHost There)> NodesAsync(StoreHost kind) {
        var here = await fixture.GetHostAsync(kind);
        var there = Own(fixture.CreatePeer(here));
        await HearingAsync(here);
        await HearingAsync(there);
        return (here, there);
    }

    private T Own<T>(T owned) where T : IAsyncDisposable {
        _owned.Add(owned);
        return owned;
    }

    private static string UniqueKey() {
        return $"app:{Guid.NewGuid():N}";
    }

    private static IChangeToken Watch(StoreTestHost node, string key) {
        return node.Services.GetRequiredService<ISettingsChangeSource>().Watch(SettingsScope.Global, key);
    }

    private static async Task SetAsync(StoreTestScope scope, string key) {
        await scope.Get<ISettingsStore>().SetAsync(SettingsScope.Global, key, "v", null, cancellationToken: Ct);
    }

    private static Task HearingAsync(StoreTestHost node) {
        return node.Services.HearsSettingsAsync(Ct);
    }

    private static async Task CatchUpAsync(StoreTestHost node) {
        (await node.Services.GetRequiredService<INodeHints>().CatchUpAsync(Ct)).Should().BeTrue();
    }
}

/// <summary>Settings over a channel of the application's own instead of PostgreSQL's (FR-021).</summary>
public sealed class OutsideChannelSettingsChangesTests(SqliteSettingsStoreFixture fixture) : IClassFixture<SqliteSettingsStoreFixture> {
    [Fact]
    public async Task Spec0150_FR021_AWrite_IsToldOverTheApplicationsChannel_WithItsCommit() {
        var ct = TestContext.Current.CancellationToken;
        var channel = new OutsideChannel();
        await using var here = channel.AddNode();
        await using var there = channel.AddNode();
        await using var writes = await fixture.CreateHostAsync(StoreHost.Sql, services => services.ReplaceNodeHints(here));
        var changed = new SettingsChangeLog();
        await using var listening = there.Listen(SettingsChangeHint.Channel, changed);

        await using (var scope = writes.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct);
            await scope.Get<ISettingsStore>().SetAsync(SettingsScope.Global, "app:title", "v", null, cancellationToken: ct);
            here.Sent.Should().Be(0);
            await transaction.CommitAsync(ct);
        }

        (await there.CatchUpAsync(ct)).Should().BeTrue();
        changed.Changed.Should().Equal((SettingsScope.Global, "app:title"));
    }
}

internal static class SettingsChangesTestExtensions {
    /// <summary>Returns once the node hears of every changed setting; a watch from then on fires for a change only.</summary>
    public static async Task HearsSettingsAsync(this IServiceProvider node, CancellationToken ct) {
        node.GetRequiredService<ISettingsChangeSource>().Watch(SettingsScope.Global, "none");
        var hints = node.GetRequiredService<INodeHints>();
        await hints.ListeningAsync(SettingsChangeHint.Channel, ct);
        (await hints.CatchUpAsync(ct)).Should().BeTrue();
    }
}
