using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Agents.Independent;
using Elarion.AppPasswords;
using Elarion.Sql;

namespace Elarion.Agents;

/// <summary>What a service account does as an agent (ADR-0328).</summary>
public sealed record AgentPurpose {
    /// <summary>The most characters the instructions have.</summary>
    public const int MaxInstructionsLength = 20_000;

    /// <summary>What the agent is to do, in the words of whoever looks after it. They give it no right.</summary>
    public required string Instructions { get; init; }

    /// <summary>The occasions that do not wake it although its account may know of them.</summary>
    public IReadOnlyList<string> MutedOccasions { get; init; } = [];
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
}

/// <summary>The error codes of the independent agents.</summary>
public static class IndependentAgentErrorCodes {
    /// <summary>No service account of that id can be an agent: there is none, or it accepts app passwords.</summary>
    public const string NotFound = "independent_agents.not_found";

    /// <summary>Somebody changed the purpose since the version the change is based on.</summary>
    public const string Changed = "independent_agents.changed";

    /// <summary>There is no such task in this store.</summary>
    public const string TaskNotFound = "independent_agents.task_not_found";

    /// <summary>An agent without instructions cannot be turned on.</summary>
    public const string NoInstructions = "independent_agents.no_instructions";
}

/// <summary>
/// The independent agents of a store (ADR-0328): their purposes, and the switch of each. It asks for no permission; the
/// operations of the module do, and so does the application's own handler that calls this.
/// </summary>
[UsesCapability(ElarionCapability.Agents)]
public sealed class IndependentAgents {
    private readonly ISqlSession _session;
    private readonly IUnitOfWork _unitOfWork;
    private readonly AgentTaskStore _tasks;
    private readonly IServiceAccounts _accounts;
    private readonly TimeProvider _time;
    private readonly ICurrentUser? _user;
    private readonly IAuditScope? _audit;

    internal IndependentAgents(ISqlSession session, IUnitOfWork unitOfWork, AgentTaskStore tasks, IServiceAccounts accounts,
        TimeProvider time, ICurrentUser? user, IAuditScope? audit) {
        _session = session;
        _unitOfWork = unitOfWork;
        _tasks = tasks;
        _accounts = accounts;
        _time = time;
        _user = user;
        _audit = audit;
    }

    /// <summary>Finds an agent, or <see langword="null"/> when the account has no purpose in this store.</summary>
    /// <param name="serviceAccountId">The service account.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<IndependentAgent?> FindAsync(Guid serviceAccountId, CancellationToken ct = default) {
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
    /// <param name="serviceAccountId">The service account, which must refuse app passwords.</param>
    /// <param name="version">The version the change is based on; 0 for the first purpose.</param>
    /// <param name="purpose">The purpose, which replaces the one before.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<IndependentAgent>> SetPurposeAsync(Guid serviceAccountId, long version, AgentPurpose purpose,
        CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(purpose);
        if (purpose.Instructions.Length > AgentPurpose.MaxInstructionsLength)
            return AppError.Validation("The instructions are too long.", new Dictionary<string, string[]> {
                ["instructions"] = [$"The instructions have up to {AgentPurpose.MaxInstructionsLength} characters."]
            });
        if (!await CanBeAgentAsync(serviceAccountId, ct).ConfigureAwait(false)) return NoSuchAgent();

        var muted = purpose.MutedOccasions.Distinct(StringComparer.Ordinal).ToArray();
        await using var unit = await _unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        var before = await _tasks.LockAgentAsync(serviceAccountId, ct).ConfigureAwait(false);
        if ((before?.Version ?? 0) != version) return Changed();

        var written = before is null
            ? await _session.QueryFirstOrDefaultAsync<IndependentAgentRow>(
                    $"""
                     INSERT INTO elarion_independent_agents (service_account_id, is_on, instructions, muted_occasions,
                         times_turned_off, version)
                     VALUES ({serviceAccountId}, false, {purpose.Instructions}, {SqlArray.Of(muted)}, 0, 1)
                     ON CONFLICT (service_account_id) DO NOTHING
                     RETURNING {IndependentAgentRow.Columns}
                     """, ct).ConfigureAwait(false)
            : await _session.QueryFirstOrDefaultAsync<IndependentAgentRow>(
                    $"""
                     UPDATE elarion_independent_agents
                     SET instructions = {purpose.Instructions}, muted_occasions = {SqlArray.Of(muted)}, version = version + 1
                     WHERE service_account_id = {serviceAccountId}
                     RETURNING {IndependentAgentRow.Columns}
                     """, ct).ConfigureAwait(false);
        // Two first purposes at once: the second waited for the first one's row and found it.
        if (written is null) return Changed();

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
        if (!await CanBeAgentAsync(serviceAccountId, ct).ConfigureAwait(false)) return NoSuchAgent();

        await using var unit = await _unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        var before = await _tasks.LockAgentAsync(serviceAccountId, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(before?.Instructions))
            return AppError.BusinessRule("Write instructions before you turn the agent on.", IndependentAgentErrorCodes.NoInstructions);

        var responsible = _user is { IsAuthenticated: true } user ? user.UserId : null;
        var written = await _session.QueryFirstOrDefaultAsync<IndependentAgentRow>(
                $"""
                 UPDATE elarion_independent_agents
                 SET is_on = true, responsible_user_id = {responsible},
                     on_since = CASE WHEN is_on THEN on_since ELSE {_time.GetUtcNow()} END
                 WHERE service_account_id = {serviceAccountId}
                 RETURNING {IndependentAgentRow.Columns}
                 """, ct)
            .ConfigureAwait(false);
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
        await using var unit = await _unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        if (await _tasks.LockAgentAsync(serviceAccountId, ct).ConfigureAwait(false) is not { } before) return NoSuchAgent();
        if (!before.IsOn) return ToAgent(before);

        var written = await _session.QueryFirstOrDefaultAsync<IndependentAgentRow>(
                $"""
                 UPDATE elarion_independent_agents SET is_on = false, on_since = NULL, times_turned_off = times_turned_off + 1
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
    /// Cancels a task. One that waits ends now; one that runs ends before its next call. One that has ended stays as it is.
    /// </summary>
    /// <param name="taskId">The task.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result> CancelTaskAsync(Guid taskId, CancellationToken ct = default) {
        await using var unit = await _unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        if (await _tasks.FindAsync(taskId, ct).ConfigureAwait(false) is not { } task)
            return AppError.NotFound("There is no such task.", IndependentAgentErrorCodes.TaskNotFound);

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

    private static IndependentAgent ToAgent(IndependentAgentRow row) {
        return new IndependentAgent {
            ServiceAccountId = row.ServiceAccountId, Version = row.Version, IsOn = row.IsOn,
            ResponsibleUserId = row.ResponsibleUserId,
            Purpose = new AgentPurpose { Instructions = row.Instructions, MutedOccasions = row.MutedOccasions }
        };
    }

    private static AppError NoSuchAgent() {
        return AppError.NotFound("There is no such agent. An agent is a service account that refuses app passwords.",
            IndependentAgentErrorCodes.NotFound);
    }

    private static AppError Changed() {
        return AppError.Conflict("Somebody changed the agent meanwhile. Load it again.", IndependentAgentErrorCodes.Changed);
    }
}
