using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Agents.Independent;
using Elarion.AppPasswords;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Agents;

/// <summary>What a service account does as an agent (ADR-0328).</summary>
public sealed record AgentPurpose {
    /// <summary>The most characters the instructions have.</summary>
    public const int MaxInstructionsLength = 20_000;

    /// <summary>What the agent is to do, in the words of whoever looks after it. They give it no right.</summary>
    public required string Instructions { get; init; }

    /// <summary>The occasions that do not wake it although its account may know of them.</summary>
    public IReadOnlyList<string> MutedOccasions { get; init; } = [];

    /// <summary>When it wakes by the clock, or <see langword="null"/> for never.</summary>
    public AgentSchedule? Schedule { get; init; }
}

/// <summary>An independent agent as it is kept: a service account with a purpose.</summary>
public sealed record IndependentAgent {
    /// <summary>The service account, which is the agent's id.</summary>
    public required Guid ServiceAccountId { get; init; }

    /// <summary>Its purpose.</summary>
    public required AgentPurpose Purpose { get; init; }

    /// <summary>The version of the purpose, which the next change has to name.</summary>
    public required long Version { get; init; }

    /// <summary>Whether somebody turned it on. It can still be kept from running by its account or the configuration.</summary>
    public required bool IsOn { get; init; }

    /// <summary>Who turned it on last.</summary>
    public string? ResponsibleUserId { get; init; }

    /// <summary>The next time its schedule comes, or <see langword="null"/> while it is off or has none.</summary>
    public DateTimeOffset? NextRunAt { get; init; }
}

/// <summary>The error codes of the independent agents.</summary>
public static class IndependentAgentErrorCodes {
    /// <summary>No service account of that id can be an agent: there is none, or it accepts app passwords.</summary>
    public const string NotFound = "independent_agents.not_found";

    /// <summary>Somebody changed the purpose since the version the change is based on.</summary>
    public const string Changed = "independent_agents.changed";

    /// <summary>There is no such task in this store.</summary>
    public const string TaskNotFound = "independent_agents.task_not_found";

    /// <summary>Only a task that has ended is repeated.</summary>
    public const string TaskNotEnded = "independent_agents.task_not_ended";

    /// <summary>The call is in none of the host's stores, or in the application's own, which has no agents.</summary>
    public const string StoreRequired = "independent_agents.store_required";

    /// <summary>An agent that is off gets no task.</summary>
    public const string Off = "independent_agents.off";

    /// <summary>An agent gets no task from what follows from its own work.</summary>
    public const string CausedByItself = "independent_agents.caused_by_itself";

    /// <summary>An agent without instructions cannot be turned on.</summary>
    public const string NoInstructions = "independent_agents.no_instructions";
}

/// <summary>
/// The independent agents of a store (ADR-0328): their purposes, and the switch of each. It asks for no permission; the
/// operations of the module do, and so does the application's own handler that calls this.
/// </summary>
[UsesCapability(ElarionCapability.Agents)]
public sealed class IndependentAgents {
    private readonly IServiceProvider _services;
    private readonly ISqlSession _session;
    private readonly IUnitOfWork _unitOfWork;
    private readonly AgentTaskStore _tasks;
    private readonly AgentTaskMessages _messages;
    private readonly IServiceAccounts _accounts;
    private readonly TimeProvider _time;
    private readonly ICurrentUser? _user;
    private readonly IAuditScope? _audit;

    internal IndependentAgents(IServiceProvider services, ISqlSession session, IUnitOfWork unitOfWork, AgentTaskStore tasks, AgentTaskMessages messages,
        IServiceAccounts accounts, TimeProvider time, ICurrentUser? user, IAuditScope? audit) {
        _services = services;
        _session = session;
        _unitOfWork = unitOfWork;
        _tasks = tasks;
        _messages = messages;
        _accounts = accounts;
        _time = time;
        _user = user;
        _audit = audit;
    }

    /// <summary>Finds an agent, or <see langword="null"/> when the account has no purpose in this store.</summary>
    /// <param name="serviceAccountId">The service account.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <exception cref="InvalidOperationException">The host has several stores, and the scope is in none or in the application's own.</exception>
    public async ValueTask<IndependentAgent?> FindAsync(Guid serviceAccountId, CancellationToken ct = default) {
        AgentStore.Require(_services);
        return await _session.QueryFirstOrDefaultAsync<IndependentAgentRow>(
                $"""
                 SELECT {IndependentAgentRow.Columns} FROM elarion_independent_agents
                 WHERE service_account_id = {serviceAccountId}
                 """, ct)
            .ConfigureAwait(false) is { } row ? ToAgent(row) : null;
    }

    /// <summary>
    /// Gives a service account its purpose, or changes it. The next task runs with it; one that runs keeps the text it began with.
    /// </summary>
    /// <remarks>
    /// In a host with several stores the first purpose makes the account an agent of the scope's store. Only code of the application and
    /// a caller who works for the whole application can give it; for everybody else the account is not found (ADR-0329).
    /// </remarks>
    /// <param name="serviceAccountId">The service account, which must refuse app passwords.</param>
    /// <param name="version">The version the change is based on; 0 for the first purpose.</param>
    /// <param name="purpose">The purpose, which replaces the one before.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<IndependentAgent>> SetPurposeAsync(Guid serviceAccountId, long version, AgentPurpose purpose,
        CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(purpose);
        if (AgentStore.Refuse(_services) is { } refused) return refused;
        if (purpose.Instructions.Length > AgentPurpose.MaxInstructionsLength)
            return AppError.Validation("The instructions are too long.", new Dictionary<string, string[]> {
                ["instructions"] = [$"The instructions have up to {AgentPurpose.MaxInstructionsLength} characters."]
            });
        var now = _time.GetUtcNow();
        if (purpose.Schedule?.Check(now) is { } wrong)
            return AppError.Validation(wrong, new Dictionary<string, string[]> { ["schedule"] = [wrong] });
        if (!await CanBeAgentAsync(serviceAccountId, ct).ConfigureAwait(false)) return NoSuchAgent();

        var muted = purpose.MutedOccasions.Distinct(StringComparer.Ordinal).ToArray();
        await using var unit = await _unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        var before = await _tasks.LockAgentAsync(serviceAccountId, ct).ConfigureAwait(false);
        // Before the version: one that does not fit would tell that the account exists.
        if (before is null && !AgentStore.MayGiveFirstPurpose(_services)) return NoSuchAgent();
        if ((before?.Version ?? 0) != version) return Changed();

        // It counts from now when it is another one; one that stays keeps its time, which may have come already.
        var next = before is not { IsOn: true } ? null
            : before.Schedule == purpose.Schedule ? before.NextAt
            : purpose.Schedule?.NextAfter(now);
        var written = before is null
            ? await _session.QueryFirstOrDefaultAsync<IndependentAgentRow>(
                    $"""
                     INSERT INTO elarion_independent_agents (service_account_id, is_on, instructions, muted_occasions,
                         cron, time_zone, times_turned_off, version)
                     VALUES ({serviceAccountId}, false, {purpose.Instructions}, {SqlArray.Of(muted)}, {purpose.Schedule?.Cron},
                         {purpose.Schedule?.TimeZone}, 0, 1)
                     ON CONFLICT (service_account_id) DO NOTHING
                     RETURNING {IndependentAgentRow.Columns}
                     """, ct).ConfigureAwait(false)
            : await _session.QueryFirstOrDefaultAsync<IndependentAgentRow>(
                    $"""
                     UPDATE elarion_independent_agents
                     SET instructions = {purpose.Instructions}, muted_occasions = {SqlArray.Of(muted)}, cron = {purpose.Schedule?.Cron},
                         time_zone = {purpose.Schedule?.TimeZone}, next_at = {next}, version = version + 1
                     WHERE service_account_id = {serviceAccountId}
                     RETURNING {IndependentAgentRow.Columns}
                     """, ct).ConfigureAwait(false);
        // Two first purposes at once: the second waited for the first one's row and found it.
        if (written is null) return Changed();

        if (next is { } at) await _messages.SendScheduleAsync(serviceAccountId, at, ct).ConfigureAwait(false);
        Audit(serviceAccountId, "schedule", Text(before?.Schedule), Text(written.Schedule));
        Audit(serviceAccountId, "instructions", before?.Instructions, written.Instructions);
        Audit(serviceAccountId, "mutedOccasions", before is null ? null : string.Join(", ", before.MutedOccasions),
            string.Join(", ", written.MutedOccasions));
        await unit.CommitAsync(ct).ConfigureAwait(false);
        return ToAgent(written);
    }

    /// <summary>
    /// Turns an agent on and makes the caller responsible for it, also when it was on. What was announced before gives it no task.
    /// </summary>
    /// <param name="serviceAccountId">The agent.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<IndependentAgent>> TurnOnAsync(Guid serviceAccountId, CancellationToken ct = default) {
        if (AgentStore.Refuse(_services) is { } refused) return refused;
        if (!await CanBeAgentAsync(serviceAccountId, ct).ConfigureAwait(false)) return NoSuchAgent();

        await using var unit = await _unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        var before = await _tasks.LockAgentAsync(serviceAccountId, ct).ConfigureAwait(false);
        if (before is null && !AgentStore.MayGiveFirstPurpose(_services)) return NoSuchAgent();
        if (string.IsNullOrWhiteSpace(before?.Instructions))
            return AppError.BusinessRule("Write instructions before you turn the agent on.", IndependentAgentErrorCodes.NoInstructions);

        // A schedule counts from the moment the agent is turned on (FR-022).
        var now = _time.GetUtcNow();
        var next = before.IsOn ? before.NextAt : before.Schedule?.NextAfter(now);
        var responsible = _user is { IsAuthenticated: true } user ? user.UserId : null;
        var written = await _session.QueryFirstOrDefaultAsync<IndependentAgentRow>(
                $"""
                 UPDATE elarion_independent_agents
                 SET is_on = true, responsible_user_id = {responsible},
                     on_since = CASE WHEN is_on THEN on_since ELSE {now} END, next_at = {next}
                 WHERE service_account_id = {serviceAccountId}
                 RETURNING {IndependentAgentRow.Columns}
                 """, ct)
            .ConfigureAwait(false);
        if (next is { } at) await _messages.SendScheduleAsync(serviceAccountId, at, ct).ConfigureAwait(false);
        Audit(serviceAccountId, "on", before.IsOn ? "true" : "false", "true");
        Audit(serviceAccountId, "responsible", before.ResponsibleUserId, responsible);
        await unit.CommitAsync(ct).ConfigureAwait(false);
        return ToAgent(written!);
    }

    /// <summary>
    /// Turns an agent off. Once this answered, no task of it begins an operation: what waits ends as cancelled, and what runs ends
    /// before its next call.
    /// </summary>
    /// <param name="serviceAccountId">The agent.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<IndependentAgent>> TurnOffAsync(Guid serviceAccountId, CancellationToken ct = default) {
        if (AgentStore.Refuse(_services) is { } refused) return refused;
        await using var unit = await _unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        if (await _tasks.LockAgentAsync(serviceAccountId, ct).ConfigureAwait(false) is not { } before) return NoSuchAgent();
        if (!before.IsOn) return ToAgent(before);

        var written = await _session.QueryFirstOrDefaultAsync<IndependentAgentRow>(
                $"""
                 UPDATE elarion_independent_agents SET is_on = false, on_since = NULL, next_at = NULL,
                     times_turned_off = times_turned_off + 1
                 WHERE service_account_id = {serviceAccountId}
                 RETURNING {IndependentAgentRow.Columns}
                 """, ct)
            .ConfigureAwait(false);
        await _tasks.StopAllAsync(serviceAccountId, ct).ConfigureAwait(false);
        Audit(serviceAccountId, "on", "true", "false");
        await unit.CommitAsync(ct).ConfigureAwait(false);
        return ToAgent(written!);
    }

    /// <summary>
    /// Gives an agent that is on a task now, also when a task of its schedule waits, and leaves the next time of its schedule as it is.
    /// It counts for the limits and answers the id of the task.
    /// </summary>
    /// <param name="serviceAccountId">The agent.</param>
    /// <param name="ct">A cancellation token.</param>
    public ValueTask<Result<Guid>> RunNowAsync(Guid serviceAccountId, CancellationToken ct = default) {
        return GiveAsync(serviceAccountId, null,
            [new AgentTaskText(null, "Somebody asked you to look now, without a particular reason.", _time.GetUtcNow())], 0, ct);
    }

    /// <summary>
    /// Gives the agent of a task that ended a new one with the same texts and key, also when another one of the key waits. It runs with the
    /// instructions in force then, counts for the limits, and answers its id.
    /// </summary>
    /// <param name="taskId">The task to repeat.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<Guid>> RepeatTaskAsync(Guid taskId, CancellationToken ct = default) {
        if (AgentStore.Refuse(_services) is { } refused) return refused;
        if (await _tasks.FindAsync(taskId, ct).ConfigureAwait(false) is not { } task) return NoSuchTask();
        if (task.IsOpen)
            return AppError.BusinessRule("The task has not ended. Cancel it first, or wait for its end.", IndependentAgentErrorCodes.TaskNotEnded);

        return await GiveAsync(task.ServiceAccountId, task.TaskKey, AgentTaskTexts.Read(task.Texts), task.TextsLeftOut, ct).ConfigureAwait(false);
    }

    private async ValueTask<Result<Guid>> GiveAsync(Guid serviceAccountId, string? key, IReadOnlyList<AgentTaskText> texts, int textsLeftOut,
        CancellationToken ct) {
        if (AgentStore.Refuse(_services) is { } refused) return refused;
        // Its task would end as cancelled, which nobody who asks for one wants to find out later.
        if (!_services.GetRequiredService<AgentAccounts>().Enabled)
            return AppError.BusinessRule("The configuration of the application keeps its independent agents off.", IndependentAgentErrorCodes.Off);

        await using var unit = await _unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        if (await _tasks.LockAgentAsync(serviceAccountId, ct).ConfigureAwait(false) is not { } agent) return NoSuchAgent();
        if (!agent.IsOn) return AppError.BusinessRule("The agent is off. Turn it on first.", IndependentAgentErrorCodes.Off);

        // Code of the application may call this too, from an operation the agent itself called.
        var cause = await _tasks.FindCauseAsync(ct).ConfigureAwait(false);
        if (cause?.Chain.Contains(serviceAccountId) == true)
            return AppError.BusinessRule("An agent does not give itself a task.", IndependentAgentErrorCodes.CausedByItself);

        var ranBy = _user is { IsAuthenticated: true } user ? user.UserId : null;
        var task = await _tasks.AddAsync(serviceAccountId, AgentWokenBy.Person, ranBy, key, texts, textsLeftOut, cause, ct)
            .ConfigureAwait(false);
        await unit.CommitAsync(ct).ConfigureAwait(false);
        return task!.Value;
    }

    /// <summary>
    /// Cancels a task. One that waits ends now; one that runs ends before its next call. One that has ended stays as it is.
    /// </summary>
    /// <param name="taskId">The task.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result> CancelTaskAsync(Guid taskId, CancellationToken ct = default) {
        if (AgentStore.Refuse(_services) is { } refused) return refused;
        await using var unit = await _unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        if (await _tasks.FindAsync(taskId, ct).ConfigureAwait(false) is not { } task)
            return NoSuchTask();

        // Agent before task, as every other statement; a start of the task holds the agent's row until it has begun.
        await _tasks.LockAgentAsync(task.ServiceAccountId, ct).ConfigureAwait(false);
        await _tasks.StopAsync(taskId, ct).ConfigureAwait(false);
        await unit.CommitAsync(ct).ConfigureAwait(false);
        return Result.Success();
    }

    // FR-003: only an account that refuses app passwords is one, so nobody else can sign in as it.
    private async ValueTask<bool> CanBeAgentAsync(Guid serviceAccountId, CancellationToken ct) {
        return await _accounts.FindAsync(serviceAccountId, ct).ConfigureAwait(false) is { AllowsAppPasswords: false };
    }

    // FR-046: on the record of the operation that called this, when the host keeps a trail.
    private void Audit(Guid serviceAccountId, string property, string? before, string? after) {
        if (_audit is not { IsActive: true } audit || string.Equals(before, after, StringComparison.Ordinal)) return;

        audit.SetResource("independentAgents", serviceAccountId.ToString());
        audit.AddChange(new AuditChange {
            Entity = "independentAgent", EntityId = serviceAccountId.ToString(), Property = property, OldValue = before,
            NewValue = after, Kind = AuditChangeKind.Modified
        });
    }

    private static string? Text(AgentSchedule? schedule) => schedule is null ? null : $"{schedule.Cron} ({schedule.TimeZone})";

    private static IndependentAgent ToAgent(IndependentAgentRow row) {
        return new IndependentAgent {
            ServiceAccountId = row.ServiceAccountId, Version = row.Version, IsOn = row.IsOn,
            ResponsibleUserId = row.ResponsibleUserId, NextRunAt = row.NextAt,
            Purpose = new AgentPurpose {
                Instructions = row.Instructions, MutedOccasions = row.MutedOccasions, Schedule = row.Schedule
            }
        };
    }

    internal static AppError NoSuchTask() => AppError.NotFound("There is no such task.", IndependentAgentErrorCodes.TaskNotFound);

    private static AppError NoSuchAgent() {
        return AppError.NotFound("There is no such agent. An agent is a service account that refuses app passwords.",
            IndependentAgentErrorCodes.NotFound);
    }

    private static AppError Changed() {
        return AppError.Conflict("Somebody changed the agent meanwhile. Load it again.", IndependentAgentErrorCodes.Changed);
    }
}
