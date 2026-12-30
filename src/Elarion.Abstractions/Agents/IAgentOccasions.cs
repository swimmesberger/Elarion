using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Agents;

/// <summary>
/// Announces that something happened that independent agents may have to look at (ADR-0328). The caller does not know which
/// agents there are: each one that is on, whose account holds the permission of the occasion and for which the occasion is not
/// muted gets a task.
/// </summary>
/// <remarks>
/// The tasks are written in the caller's unit of work, so they commit or roll back with it. The text is what the application
/// says, with ids in it, and never what a stranger wrote: an agent reads the record itself, with its own rights.
/// </remarks>
/// <example>
/// <code>
/// [ConsumeEvent]
/// public sealed class AnnounceMail(IAgentOccasions occasions) : IHandler&lt;MailArrived&gt; {
///     public async ValueTask&lt;Result&gt; HandleAsync(MailArrived mail, CancellationToken ct) {
///         if (!mail.IsFromCustomer) return Result.Success();
///         await occasions.AnnounceAsync("inbox.mailArrived", mail.ThreadId.ToString(), $"Mail {mail.MailId} arrived.", ct);
///         return Result.Success();
///     }
/// }
/// </code>
/// </example>
[UsesCapability(ElarionCapability.Agents)]
public interface IAgentOccasions {
    /// <summary>The most characters a key has.</summary>
    const int MaxKeyLength = 200;

    /// <summary>The most characters a text has.</summary>
    const int MaxTextLength = 2000;

    /// <summary>Announces an occasion and answers who heard it. That nobody did is no error.</summary>
    /// <param name="occasion">The name of an occasion the host declares.</param>
    /// <param name="key">
    /// What it is about, such as the id of a mail thread, 1 to 200 characters. While a task of an agent waits for the key, the
    /// text is added to it. One key is one thing for an agent, whichever occasion names it.
    /// </param>
    /// <param name="text">What happened, up to 2,000 characters.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <exception cref="ArgumentException">The host declares no such occasion, or the key or the text has a wrong length.</exception>
    ValueTask<OccasionAnnouncement> AnnounceAsync(string occasion, string key, string text, CancellationToken ct = default);
}

/// <summary>Who heard an announced occasion.</summary>
public sealed record OccasionAnnouncement {
    /// <summary>An announcement nobody heard.</summary>
    public static OccasionAnnouncement Unheard { get; } = new();

    /// <summary>The tasks that got the text, one per agent that heard it.</summary>
    public IReadOnlyList<AnnouncedAgentTask> Tasks { get; init; } = [];

    /// <summary>The service accounts of the agents that got none, because the occasion follows from their own work.</summary>
    public IReadOnlyList<Guid> CausedByThemselves { get; init; } = [];
}

/// <summary>A task that got the text of an announcement.</summary>
/// <param name="ServiceAccountId">The agent's service account.</param>
/// <param name="TaskId">The task.</param>
/// <param name="IsNew">Whether the announcement made the task; otherwise it waited already and took the text in.</param>
public sealed record AnnouncedAgentTask(Guid ServiceAccountId, Guid TaskId, bool IsNew);
