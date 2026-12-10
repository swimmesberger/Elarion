using System.Data.Common;
using System.Transactions;
using AwesomeAssertions;
using Elarion.Settings;
using Elarion.Settings.Sql;
using Elarion.Sql;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>
/// The default in-process notifier of the SQL settings store: without a session transaction it announces at once,
/// unless a System.Transactions ambient transaction (<c>TransactionScope</c>) holds the write — then the session has
/// no transaction of its own, but the write is not yet durable, so the announcement rides the ambient transaction's
/// completion (announced on commit, dropped on rollback). With a session transaction it defers into the scope's
/// dispatch, enlisted in the session. No database needed: the notifier only inspects the session's transaction state.
/// </summary>
public sealed class SessionSettingsChangeNotifierTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class RecordingPublisher : ISettingsChangePublisher {
        public List<(SettingsScope Scope, string Key)> Published { get; } = [];

        public void Publish(SettingsScope scope, string key) {
            Published.Add((scope, key));
        }
    }

    /// <summary>A session that never opens a connection; its transaction is whatever the test sets.</summary>
    private sealed class FakeSession(DbTransaction? transaction = null) : ISqlSession {
        public DbTransaction? CurrentTransaction { get; } = transaction;

        public ValueTask<DbConnection> GetConnectionAsync(CancellationToken cancellationToken = default) {
            throw new NotSupportedException();
        }

        public ValueTask DisposeAsync() {
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A stand-in transaction object: the notifier only checks that one is open.</summary>
    private sealed class FakeTransaction : DbTransaction {
        public override System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => null;

        public override void Commit() {
        }

        public override void Rollback() {
        }
    }

    private static (SessionSettingsChangeNotifier Notifier, RecordingPublisher Publisher,
        SettingsChangeDispatchTests.RecordingEnlistment Enlistment) CreateNotifier() {
        var publisher = new RecordingPublisher();
        var dispatch = new SettingsChangeDispatch(publisher, NullLogger<SettingsChangeDispatch>.Instance);
        var enlistment = new SettingsChangeDispatchTests.RecordingEnlistment();
        return (new SessionSettingsChangeNotifier(dispatch, enlistment), publisher, enlistment);
    }

    [Fact]
    public async Task NoTransaction_AnnouncedImmediately() {
        var (notifier, publisher, enlistment) = CreateNotifier();

        await notifier.NotifyAsync(new FakeSession(), SettingsScope.Global, "app:title", Ct);

        publisher.Published.Should().ContainSingle().Which.Key.Should().Be("app:title");
        enlistment.Participants.Should().BeEmpty();
    }

    [Fact]
    public async Task SessionTransaction_DefersIntoTheEnlistedDispatch() {
        var (notifier, publisher, enlistment) = CreateNotifier();
        var session = new FakeSession(new FakeTransaction());

        await notifier.NotifyAsync(session, SettingsScope.Global, "app:title", Ct);
        await notifier.NotifyAsync(session, SettingsScope.Global, "app:smtp", Ct);

        publisher.Published.Should().BeEmpty();
        var participant = enlistment.Participants.Should().ContainSingle().Subject;
        await participant.LeaveAsync(true, Ct);
        publisher.Published.Select(change => change.Key).Should().Equal("app:title", "app:smtp");
    }

    [Fact]
    public async Task AmbientTransactionScope_AnnouncedOnlyAfterCommit() {
        var (notifier, publisher, _) = CreateNotifier();

        using (var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) {
            await notifier.NotifyAsync(new FakeSession(), SettingsScope.Global, "app:title", Ct);

            // Pre-commit: announcing now would let a watcher observe a value that is not yet durable.
            publisher.Published.Should().BeEmpty();
            transaction.Complete();
        }

        publisher.Published.Should().ContainSingle().Which.Key.Should().Be("app:title");
    }

    [Fact]
    public async Task AmbientTransactionScope_DroppedOnRollback() {
        var (notifier, publisher, _) = CreateNotifier();

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) {
            await notifier.NotifyAsync(new FakeSession(), SettingsScope.Global, "app:title", Ct);
            // Disposed without Complete(): the ambient transaction aborts.
        }

        publisher.Published.Should().BeEmpty();
    }
}
