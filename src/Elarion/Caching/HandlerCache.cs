using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Transactions;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Caching;

/// <summary>
/// The <see cref="IHandlerCache"/> of the framework: results in the memory of the node, which leave every node with the commit of the
/// command that made them old (ADR-0301).
/// </summary>
/// <remarks>
/// When ambient tenant scoping is registered (an <see cref="ITenantContext"/> resolves), the tenant in scope is part of every key and
/// tag. A hit never runs the handler, so it never runs the tenant read filter either: only the key keeps one tenant's result from
/// answering another. A <see cref="ITenantContext.SystemScope">system scope</see> gets a namespace of its own, and a scope with no tenant
/// resolved bypasses the cache.
/// </remarks>
internal sealed class HandlerCache(
    HandlerCacheStore store,
    HandlerCacheTagRegistry cachedTags,
    IServiceProvider services,
    IElarionJsonSerialization json,
    INodeHints nodes,
    ICommitHints hints,
    ICacheFreshness freshness) : IHandlerCache {
    private const string GlobalScope = "global";
    private const string SystemTenantSegment = "tenant:system";

    /// <inheritdoc />
    public async ValueTask<TResponse> GetOrCreateAsync<TRequest, TResponse>(
        IHandlerCachePolicy<TRequest, TResponse> policy,
        TRequest request,
        Func<CancellationToken, ValueTask<TResponse>> factory,
        CancellationToken ct) {
        using var activity = HandlerCacheTelemetry.Source.StartActivity("handler cache get", ActivityKind.Internal);
        var started = Stopwatch.GetTimestamp();
        var outcome = "error";
        SetCacheTags(activity, "get", policy.KeyPrefix, policy.Scope, policy.Tags.Count);

        try {
            var physicalScope = CreatePhysicalScope(policy.Scope);
            ValidateTags(policy.Tags);
            var tenant = ResolveTenant();
            if (tenant.Kind == TenantKind.Unresolved) {
                // Fails closed, like the tenant read filter: with no tenant there is no namespace that names whose result this is. A
                // shared "no tenant" namespace would be poisoned by a handler that enters a tenant itself.
                return await BypassAsync("bypass-no-tenant").ConfigureAwait(false);
            }

            // Reads its own changes, which nobody else may see and which may still be rolled back.
            if (IsInUnitOfWork()) return await BypassAsync("bypass-in-transaction").ConfigureAwait(false);

            // Before the look at what is kept, and only then: what is computed from here on has every change anyway. A node that
            // does not listen yet has nothing it could answer from.
            if (freshness.MustBeCurrent && store.IsHearing && !await nodes.CatchUpAsync(ct).ConfigureAwait(false))
                return await BypassAsync("bypass-not-hearing").ConfigureAwait(false);

            // A policy's own tags count as cached too, so that one that no registration names is still evicted with the commit.
            cachedTags.Saw(policy.Tags);
            var key = CreatePhysicalKey(policy.KeyPrefix, tenant, physicalScope, policy.CreateKey(request));
            while (true) {
                var slot = store.Enter(key, (tenant, physicalScope, policy), static state => CreateEntryTags(
                    state.tenant, state.policy.Scope, state.physicalScope, state.policy.Tags), policy.Expiration, out var isNew);
                if (slot is null) return await BypassAsync("bypass-not-hearing").ConfigureAwait(false);

                if (isNew) {
                    var (response, kept) = await ComputeAsync(slot, policy, factory, activity, ct).ConfigureAwait(false);
                    outcome = kept ? "miss-factory-executed" : "miss-non-cacheable";
                    return response;
                }

                var result = await slot.Ended.WaitAsync(ct).ConfigureAwait(false);
                if (result.Payload is { } payload) {
                    outcome = "cached-or-coalesced";
                    return policy.Deserialize(payload, json.Options);
                }

                if (result.Failure is { } failure) failure.Throw();
                if (result.Response is TResponse failed) {
                    outcome = "cached-or-coalesced";
                    return failed;
                }

                // The request that computed it went away: whoever of those who wait comes first computes it.
            }
        }
        catch (Exception ex) {
            RecordException(activity, ex);
            throw;
        }
        finally {
            RecordCacheOutcome(activity, "get", outcome, started);
        }

        async ValueTask<TResponse> BypassAsync(string reason) {
            var response = await factory(ct).ConfigureAwait(false);
            outcome = reason;
            return response;
        }
    }

    /// <inheritdoc />
    public async ValueTask InvalidateWithCommitAsync(IHandlerCacheInvalidationPolicy policy, CancellationToken ct) {
        // The default eviction of a command whose resources no query of this host caches: nothing to do on the only node. Another
        // node may run another build, or be another host on the database, so it is told, but nobody waits for it (FR-026).
        var isCached = !policy.IsDefault || cachedTags.Contains(policy.Tags);
        if (!isCached && !nodes.ReachesOtherNodes) return;

        using var activity =
            HandlerCacheTelemetry.Source.StartActivity("handler cache invalidate", ActivityKind.Internal);
        var started = Stopwatch.GetTimestamp();
        var outcome = "error";
        SetCacheTags(activity, "invalidate", null, policy.Scope, policy.Tags.Count);

        try {
            var physicalScope = CreatePhysicalScope(policy.Scope);
            ValidateTags(policy.Tags);
            foreach (var text in HandlerCacheEviction.Write(CreateInvalidationTags(ResolveTenant(), physicalScope, policy.Tags)))
                if (isCached) await hints.SendAsync(HandlerCacheEviction.Channel, text, ct).ConfigureAwait(false);
                else hints.SendAfterCommit(HandlerCacheEviction.Channel, text);
            outcome = "success";
        }
        catch (Exception ex) {
            RecordException(activity, ex);
            throw;
        }
        finally {
            RecordCacheOutcome(activity, "invalidate", outcome, started);
        }
    }

    // Runs the handler in the scope of the caller that came first, and ends the slot for those who wait, whatever happens.
    private async ValueTask<(TResponse Response, bool IsKept)> ComputeAsync<TRequest, TResponse>(
        Slot slot,
        IHandlerCachePolicy<TRequest, TResponse> policy,
        Func<CancellationToken, ValueTask<TResponse>> factory,
        Activity? activity,
        CancellationToken ct) {
        activity?.AddEvent(new ActivityEvent("cache factory executed"));
        try {
            var response = await factory(ct).ConfigureAwait(false);
            if (ResultInspection.IsFailure(response)) {
                // A failure that only says that this caller went away is not the others'.
                store.Abandon(slot, ct.IsCancellationRequested ? null : response);
                return (response, false);
            }

            var payload = policy.Serialize(response, json.Options);
            store.Complete(slot, payload);
            // As every other caller gets it, so that what a result loses in JSON shows at the first call and not at the second.
            return (policy.Deserialize(payload, json.Options), true);
        }
        catch (Exception failure) {
            store.Abandon(slot, failure: ct.IsCancellationRequested ? null : ExceptionDispatchInfo.Capture(failure));
            throw;
        }
    }

    private bool IsInUnitOfWork() {
        return services.GetService<IUnitOfWork>() is { } unitOfWork && (unitOfWork.IsOpen || unitOfWork.HasPendingChanges)
            || Transaction.Current is not null;
    }

    private static string CreatePhysicalKey(string keyPrefix, TenantNamespace tenant, string physicalScope, string requestKey) {
        // Prefixing each part avoids accidental collisions between scopes and request keys.
        return tenant.Segment is null
            ? $"{keyPrefix}:scope:{physicalScope}:request:{requestKey}"
            : $"{keyPrefix}:{tenant.Segment}:scope:{physicalScope}:request:{requestKey}";
    }

    /// <summary>
    /// The tags of a kept result. A <see cref="HandlerCacheScope.CurrentUser"/>-scoped one carries its user-namespaced tags <b>and</b> the
    /// global ones, so a <see cref="HandlerCacheScope.Global"/>-scoped eviction (the <c>[CacheInvalidate]</c> default) reaches every user's
    /// results. A user-scoped eviction still clears only the calling user's.
    /// </summary>
    /// <remarks>
    /// Under tenant scoping a result carries that same set twice: once cross-tenant and once inside its tenant's namespace. An eviction
    /// inside a tenant clears the tenant's; a system-scope or tenant-less one clears the cross-tenant one, which reaches every tenant
    /// (see <see cref="CreateInvalidationTags"/>).
    /// </remarks>
    private static string[] CreateEntryTags(
        TenantNamespace tenant,
        HandlerCacheScope scope,
        string physicalScope,
        IReadOnlyList<string> tags) {
        var perUser = scope != HandlerCacheScope.Global;
        var namespaceCount = (perUser ? 2 : 1) * (tenant.Segment is null ? 1 : 2);
        var physicalTags = new string[namespaceCount * tags.Count];
        var offset = 0;

        AppendTags(physicalTags, ref offset, physicalScope, tags);
        if (perUser) AppendTags(physicalTags, ref offset, GlobalScope, tags);
        if (tenant.Segment is null) return physicalTags;

        AppendTags(physicalTags, ref offset, $"{tenant.Segment}:{physicalScope}", tags);
        if (perUser) AppendTags(physicalTags, ref offset, $"{tenant.Segment}:{GlobalScope}", tags);
        return physicalTags;
    }

    /// <summary>
    /// The tags an eviction clears: exactly the requested scope's namespace. Global clears the global namespace, which every result
    /// carries (see <see cref="CreateEntryTags"/>); CurrentUser clears only the calling user's.
    /// </summary>
    /// <remarks>
    /// Inside a tenant, that namespace is the tenant's own plus the system scope's: tenant-guarded writes can only change the tenant's
    /// rows, so other tenants keep their results, while a cross-tenant read cached under <see cref="ITenantContext.SystemScope"/> spans the
    /// rows that changed. A system scope, or a scope with no tenant resolved, clears the cross-tenant namespace every result carries: its
    /// writes are not tenant-guarded (or, with no tenant, can only reach data that is not tenant-scoped), so any tenant's results may be
    /// old.
    /// </remarks>
    private static string[] CreateInvalidationTags(TenantNamespace tenant, string physicalScope, IReadOnlyList<string> tags) {
        var offset = 0;
        if (tenant.Kind != TenantKind.Tenant) {
            var crossTenant = new string[tags.Count];
            AppendTags(crossTenant, ref offset, physicalScope, tags);
            return crossTenant;
        }

        var physicalTags = new string[tags.Count * 2];
        AppendTags(physicalTags, ref offset, $"{tenant.Segment}:{physicalScope}", tags);
        AppendTags(physicalTags, ref offset, $"{SystemTenantSegment}:{physicalScope}", tags);
        return physicalTags;
    }

    private static void AppendTags(string[] physicalTags, ref int offset, string tagNamespace, IReadOnlyList<string> tags) {
        foreach (var tag in tags) physicalTags[offset++] = $"{tagNamespace}:tag:{tag}";
    }

    private static void ValidateTags(IReadOnlyList<string> tags) {
        if (tags.Count == 0)
            throw new InvalidOperationException("Handler cache policies must define at least one tag.");

        foreach (var tag in tags)
            if (string.IsNullOrWhiteSpace(tag) || tag == "*")
                throw new InvalidOperationException($"Invalid handler cache tag '{tag}'.");
    }

    private TenantNamespace ResolveTenant() {
        // Tenant scoping is opt-in: without an ITenantContext, keys and tags have no tenant.
        var tenantContext = services.GetService<ITenantContext>();
        if (tenantContext is null) return new TenantNamespace(TenantKind.NotScoped, null);

        // Checked first, as the tenant read filter does: a system scope spans every tenant whatever is resolved.
        if (tenantContext.IsSystemScope) return new TenantNamespace(TenantKind.System, SystemTenantSegment);

        var tenantId = tenantContext.TenantId;
        if (string.IsNullOrWhiteSpace(tenantId)) return new TenantNamespace(TenantKind.Unresolved, null);

        // Hashed like user ids, because a hint can be read by whoever may connect to the database. The fixed-length hex segment also can
        // never read as the system segment, whatever a tenant id looks like.
        return new TenantNamespace(TenantKind.Tenant, $"tenant:{Hash(tenantId)}");
    }

    private string CreatePhysicalScope(HandlerCacheScope scope) {
        return scope switch {
            HandlerCacheScope.Global => GlobalScope,
            HandlerCacheScope.CurrentUser => $"user:{Hash(GetCurrentUserId())}",
            _ => throw new InvalidOperationException($"Unsupported handler cache scope '{scope}'.")
        };
    }

    private string GetCurrentUserId() {
        var currentUser = services.GetRequiredService<ICurrentUser>();
        if (!currentUser.IsAuthenticated || string.IsNullOrWhiteSpace(currentUser.UserId))
            throw new InvalidOperationException(
                "Current-user scoped handler caching requires an authenticated current user with a user id.");

        return currentUser.UserId;
    }

    private static string Hash(string value) {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static void SetCacheTags(
        Activity? activity,
        string operation,
        string? keyPrefix,
        HandlerCacheScope scope,
        int tagCount) {
        if (activity?.IsAllDataRequested != true) return;

        activity.SetTag("handler.cache.operation", operation);
        if (!string.IsNullOrWhiteSpace(keyPrefix)) activity.SetTag("handler.cache.policy_prefix", keyPrefix);

        activity.SetTag("handler.cache.scope", scope.ToString());
        activity.SetTag("handler.cache.tag_count", tagCount);
    }

    private static void RecordCacheOutcome(Activity? activity, string operation, string outcome, long started) {
        if (activity?.IsAllDataRequested == true) {
            activity.SetTag("handler.cache.outcome", outcome);
            activity.SetTag("handler.cache.factory_executed",
                outcome is "miss-factory-executed" or "miss-non-cacheable" || outcome.StartsWith("bypass-", StringComparison.Ordinal));

            if (outcome == "error") activity.SetStatus(ActivityStatusCode.Error);
        }

        HandlerCacheTelemetry.RecordOperation(operation, outcome, Stopwatch.GetElapsedTime(started));
    }

    private static void RecordException(Activity? activity, Exception exception) {
        activity?.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection {
            { "exception.type", exception.GetType().FullName },
            { "exception.message", exception.Message }
        }));
        activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
    }

    private enum TenantKind {
        NotScoped,
        Unresolved,
        System,
        Tenant
    }

    /// <summary>
    /// The tenant dimension of a key or tag. <see cref="Segment"/> is the namespace text for a tenant or the system scope, and
    /// <see langword="null"/> when there is none to add.
    /// </summary>
    private readonly record struct TenantNamespace(TenantKind Kind, string? Segment);
}
