using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.Metrics;
using Elarion.Abstractions.Mail;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Elarion.Mail;

/// <summary>
/// The OpenTelemetry metrics of mail; a host registers <see cref="MeterName"/>. The spans of the calls are those of the queue
/// (<c>Elarion.Queues</c>). Nothing here has a recipient or the content of a mail.
/// </summary>
public static class MailTelemetry {
    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.Mail";

    private static readonly Meter MeterInstance = new(MeterName);

    /// <summary>
    /// Counts the mails that got a state that is an end, by it (<c>elarion.mail.state</c>: <c>sent</c>, <c>delivered</c>,
    /// <c>bounced</c>, <c>failed</c>, <c>expired</c>, <c>uncertain</c>, <c>cancelled</c> or <c>captured</c>).
    /// </summary>
    public static readonly Counter<long> Ended = MeterInstance.CreateCounter<long>(
        "elarion.mail.ended", "{mail}", "Mails that got a state that is an end");

    /// <summary>
    /// Counts how often an account rested, by the reason (<c>elarion.mail.reason</c>: <c>account</c> when the service refused its key,
    /// <c>limit</c>, <c>no_answer</c>).
    /// </summary>
    public static readonly Counter<long> Holds = MeterInstance.CreateCounter<long>(
        "elarion.mail.holds", "{hold}", "Rests of a mail account");

    internal static void RecordEnded(MailState state) {
        if (Ended.Enabled) Ended.Add(1, new KeyValuePair<string, object?>("elarion.mail.state", state.ToString().ToLowerInvariant()));
    }
}

/// <summary>Why an account rests.</summary>
internal enum MailRestReason {
    Account,
    Limit,
    NoAnswer
}

/// <summary>
/// Tells of a rest once an hour for each account and reason and not at each call: a wrong key is tried every five minutes.
/// </summary>
internal sealed class MailRestLog(TimeProvider time, ILogger<MailRestLog> logger) {
    private static readonly TimeSpan Again = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<(string Account, string Reason), DateTimeOffset> _told = new();

    public void Rests(MailAccount account, MailRestReason reason, string said, DateTimeOffset until) {
        MailTelemetry.Holds.Add(1, new KeyValuePair<string, object?>("elarion.mail.reason", reason switch {
            MailRestReason.Account => "account",
            MailRestReason.Limit => "limit",
            _ => "no_answer"
        }));
        if (IsNew(account.ToString(), reason.ToString()))
            logger.LogWarning("The mails of the account {Account} wait until {Until:O}: {Reason}", account.ToString(), until, said);
    }

    public void MayNotRead(MailAccount account, string said) {
        if (IsNew(account.ToString(), nameof(MayNotRead)))
            logger.LogWarning(
                "The API key of the mail account {Account} may send mails and not read their receipts, so nobody learns what became of them: "
                + "{Reason} Use a key that may read, or set Elarion:Mail:Receipts to None.", account.ToString(), said);
    }

    /// <summary>The account works again, so its next rest is news.</summary>
    public void Works(MailAccount account) {
        var name = account.ToString();
        foreach (var reason in Enum.GetNames<MailRestReason>()) _told.TryRemove((name, reason), out _);
    }

    private bool IsNew(string account, string reason) {
        var now = time.GetUtcNow();
        var isNew = false;
        _told.AddOrUpdate((account, reason), _ => {
            isNew = true;
            return now;
        }, (_, last) => {
            isNew = now - last >= Again;
            return isNew ? now : last;
        });
        return isNew;
    }
}

/// <summary>Runs what a change of a mail is told by once its transaction committed, and drops what was rolled back.</summary>
internal sealed class MailNotice : ISqlSessionParticipant {
    private readonly List<Action> _committed = [];

    // How many there were when each savepoint was created, the oldest first.
    private readonly List<(string Name, int Mark)> _savepoints = [];
    private bool _enlisted;

    public void AfterCommit(ISqlSession session, Action action) {
        if (session.CurrentTransaction is null || session is not ISqlSessionEnlistment enlistment) {
            action();
            return;
        }

        if (!_enlisted) {
            _enlisted = true;
            // It joins the open transaction at once, which empties what it holds: the action is added after.
            enlistment.Enlist(this);
        }

        _committed.Add(action);
    }

    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
        Clear();
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        if (committed)
            foreach (var action in _committed)
                action();
        Clear();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        var index = _savepoints.FindLastIndex(savepoint => savepoint.Name == name);
        switch (action) {
            case SqlSavepointAction.Created:
                _savepoints.Add((name, _committed.Count));
                break;
            case SqlSavepointAction.RolledBackTo:
                // One created before this joined: everything is after it.
                var mark = index < 0 ? 0 : _savepoints[index].Mark;
                _committed.RemoveRange(mark, _committed.Count - mark);
                _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
                break;
            case SqlSavepointAction.Released:
                if (index >= 0) _savepoints.RemoveRange(index, _savepoints.Count - index);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private void Clear() {
        _committed.Clear();
        _savepoints.Clear();
    }
}
