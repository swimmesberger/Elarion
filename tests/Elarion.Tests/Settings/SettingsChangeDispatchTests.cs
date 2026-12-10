using System.Data.Common;
using AwesomeAssertions;
using Elarion.Settings;
using Elarion.Settings.InProcess;
using Elarion.Settings.Sql;
using Elarion.Sql;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>
/// Unit tests for the session participant that commit-gates in-process settings change notifications (ADR-0142): it
/// announces at once when told to, announces the buffer when the session's transaction commits, drops it on rollback
/// and on joining a new transaction, and truncates it to a savepoint's mark on a rollback to that savepoint. Driven
/// through the participant API against a real in-process change source; no database needed.
/// </summary>
public sealed class SettingsChangeDispatchTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SettingsChangeDispatch Create(out InProcessSettingsChangeSource source) {
        source = new InProcessSettingsChangeSource();
        return new SettingsChangeDispatch(source, NullLogger<SettingsChangeDispatch>.Instance);
    }

    [Fact]
    public void PublishNow_AnnouncesImmediately() {
        var dispatch = Create(out var source);
        var token = source.Watch(SettingsScope.Global, "app");

        dispatch.PublishNow(SettingsScope.Global, "app:title");

        token.HasChanged.Should().BeTrue();
    }

    [Fact]
    public void Defer_DoesNotAnnounceBeforeTheTransactionEnds() {
        var dispatch = Create(out var source);
        var token = source.Watch(SettingsScope.Global, "app");

        dispatch.Defer(SettingsScope.Global, "app:title");

        token.HasChanged.Should().BeFalse();
    }

    [Fact]
    public async Task LeaveCommitted_AnnouncesEveryDeferredChange() {
        var dispatch = Create(out var source);
        var title = source.Watch(SettingsScope.Global, "app:title");
        var smtp = source.Watch(SettingsScope.Global, "app:smtp");
        dispatch.Defer(SettingsScope.Global, "app:title");
        dispatch.Defer(SettingsScope.Global, "app:smtp:host");

        await dispatch.LeaveAsync(true, Ct);

        title.HasChanged.Should().BeTrue();
        smtp.HasChanged.Should().BeTrue();
    }

    [Fact]
    public async Task LeaveRolledBack_DropsDeferredChanges() {
        var dispatch = Create(out var source);
        var token = source.Watch(SettingsScope.Global, "app");
        dispatch.Defer(SettingsScope.Global, "app:title");

        await dispatch.LeaveAsync(false, Ct);
        await dispatch.LeaveAsync(true, Ct);

        token.HasChanged.Should().BeFalse();
    }

    [Fact]
    public async Task Join_StartsTheNewTransactionWithAnEmptyBuffer() {
        var dispatch = Create(out var source);
        var token = source.Watch(SettingsScope.Global, "app");
        dispatch.Defer(SettingsScope.Global, "app:title");

        dispatch.Join(null!);
        await dispatch.LeaveAsync(true, Ct);

        token.HasChanged.Should().BeFalse();
    }

    [Fact]
    public async Task RollbackToSavepoint_DropsChangesAfterTheSavepointOnly() {
        var dispatch = Create(out var source);
        var before = source.Watch(SettingsScope.Global, "app:before");
        var after = source.Watch(SettingsScope.Global, "app:after");
        dispatch.Defer(SettingsScope.Global, "app:before:x");
        await dispatch.SavepointAsync(SqlSavepointAction.Created, "sp1", Ct);
        dispatch.Defer(SettingsScope.Global, "app:after:y");

        await dispatch.SavepointAsync(SqlSavepointAction.RolledBackTo, "sp1", Ct);
        await dispatch.LeaveAsync(true, Ct);

        before.HasChanged.Should().BeTrue();
        after.HasChanged.Should().BeFalse();
    }

    [Fact]
    public async Task RollbackToAnOuterSavepoint_DropsTheInnerSavepointsToo() {
        var dispatch = Create(out var source);
        var first = source.Watch(SettingsScope.Global, "app:first");
        var second = source.Watch(SettingsScope.Global, "app:second");
        var third = source.Watch(SettingsScope.Global, "app:third");
        dispatch.Defer(SettingsScope.Global, "app:first");
        await dispatch.SavepointAsync(SqlSavepointAction.Created, "outer", Ct);
        dispatch.Defer(SettingsScope.Global, "app:second");
        await dispatch.SavepointAsync(SqlSavepointAction.Created, "inner", Ct);
        dispatch.Defer(SettingsScope.Global, "app:third");

        await dispatch.SavepointAsync(SqlSavepointAction.RolledBackTo, "outer", Ct);
        await dispatch.LeaveAsync(true, Ct);

        first.HasChanged.Should().BeTrue();
        second.HasChanged.Should().BeFalse();
        third.HasChanged.Should().BeFalse();
    }

    [Fact]
    public async Task RollbackToASavepointCreatedBeforeEnlisting_DropsEverythingBuffered() {
        var dispatch = Create(out var source);
        var token = source.Watch(SettingsScope.Global, "app");
        dispatch.Defer(SettingsScope.Global, "app:title");

        // The savepoint was created before the dispatch enlisted, so every buffered change was written after it.
        await dispatch.SavepointAsync(SqlSavepointAction.RolledBackTo, "unseen", Ct);
        await dispatch.LeaveAsync(true, Ct);

        token.HasChanged.Should().BeFalse();
    }

    [Fact]
    public async Task ReleaseSavepoint_KeepsChangesBufferedAfterIt() {
        var dispatch = Create(out var source);
        var after = source.Watch(SettingsScope.Global, "app:after");
        dispatch.Defer(SettingsScope.Global, "app:before:x");
        await dispatch.SavepointAsync(SqlSavepointAction.Created, "sp1", Ct);
        dispatch.Defer(SettingsScope.Global, "app:after:y");

        await dispatch.SavepointAsync(SqlSavepointAction.Released, "sp1", Ct);
        await dispatch.LeaveAsync(true, Ct);

        after.HasChanged.Should().BeTrue();
    }

    [Fact]
    public async Task AThrowingWatcher_DoesNotEscapeTheCommit() {
        var dispatch = new SettingsChangeDispatch(new ThrowingPublisher(), NullLogger<SettingsChangeDispatch>.Instance);
        dispatch.Defer(SettingsScope.Global, "app:title");

        var leave = async () => await dispatch.LeaveAsync(true, Ct);

        await leave.Should().NotThrowAsync();
    }

    [Fact]
    public void EnlistIn_EnlistsOncePerScope() {
        var dispatch = Create(out _);
        var enlistment = new RecordingEnlistment();

        dispatch.EnlistIn(enlistment);
        dispatch.EnlistIn(enlistment);

        enlistment.Participants.Should().ContainSingle().Which.Should().BeSameAs(dispatch);
    }

    private sealed class ThrowingPublisher : ISettingsChangePublisher {
        public void Publish(SettingsScope scope, string key) {
            throw new InvalidOperationException("watcher failed");
        }
    }

    internal sealed class RecordingEnlistment : ISqlSessionEnlistment {
        public List<ISqlSessionParticipant> Participants { get; } = [];

        public DbConnection Connection => throw new NotSupportedException();

        public void Enlist(ISqlSessionParticipant participant) {
            Participants.Add(participant);
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) {
            return ValueTask.CompletedTask;
        }
    }
}
