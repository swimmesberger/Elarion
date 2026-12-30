using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Transactions;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Caching;

/// <summary>
/// The <see cref="IHandlerCache"/> of the framework: results in the memory of the node, which leave every node with the commit of the
/// command that made them old (ADR-0301).
/// </summary>
/// <remarks>
/// In a host with several stores (an <see cref="IScopeStore"/> resolves), the store the scope is in is part of every key and tag. A hit
/// never runs the handler, so it never opens the store either: only the key keeps the result of one store from answering in another.
/// The application's own store has a namespace like any other, and a scope in no store bypasses the cache.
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
    private const string OwnStoreSegment = "store:own";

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
            var origin = ResolveStore();
            if (origin.Kind == StoreScopeKind.None) {
                // Fails closed: without a store there is no namespace that names whose result this is. A shared "no store" namespace
                // would be poisoned by a handler that enters a store itself.
                return await BypassAsync("bypass-no-store").ConfigureAwait(false);
            }

            // Reads its own changes, which nobody else may see and which may still be rolled back.
            if (IsInUnitOfWork()) return await BypassAsync("bypass-in-transaction").ConfigureAwait(false);

            // Before the look at what is kept, and only then: what is computed from here on has every change anyway. A node that
            // does not listen yet has nothing it could answer from.
            if (freshness.MustBeCurrent && store.IsHearing && !await nodes.CatchUpAsync(ct).ConfigureAwait(false))
                return await BypassAsync("bypass-not-hearing").ConfigureAwait(false);

            // A policy's own tags count as cached too, so that one that no registration names is still evicted with the commit.
            cachedTags.Saw(policy.Tags);
            var key = CreatePhysicalKey(policy.KeyPrefix, origin, physicalScope, policy.CreateKey(request));
            while (true) {
                var slot = store.Enter(key, (origin, physicalScope, policy), static state => CreateEntryTags(
                    state.origin, state.policy.Scope, state.physicalScope, state.policy.Tags), policy.Expiration, out var isNew);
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
            foreach (var text in HandlerCacheEviction.Write(CreateInvalidationTags(ResolveStore(), physicalScope, policy.Tags)))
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

    private static string CreatePhysicalKey(string keyPrefix, StoreNamespace origin, string physicalScope, string requestKey) {
        // Prefixing each part avoids accidental collisions between scopes and request keys.
        return origin.Segment is null
            ? $"{keyPrefix}:scope:{physicalScope}:request:{requestKey}"
            : $"{keyPrefix}:{origin.Segment}:scope:{physicalScope}:request:{requestKey}";
    }

    /// <summary>
    /// The tags of a kept result. A <see cref="HandlerCacheScope.CurrentUser"/>-scoped one carries its user-namespaced tags <b>and</b> the
    /// global ones, so a <see cref="HandlerCacheScope.Global"/>-scoped eviction (the <c>[CacheInvalidate]</c> default) reaches every user's
    /// results. A user-scoped eviction still clears only the calling user's.
    /// </summary>
    /// <remarks>
    /// With several stores a result carries that same set twice: once for all of them and once inside the namespace of its store. An
    /// eviction in a store clears that store's; one in the application's own store, or in none, clears the results of every store
    /// (see <see cref="CreateInvalidationTags"/>).
    /// </remarks>
    private static string[] CreateEntryTags(
        StoreNamespace origin,
        HandlerCacheScope scope,
        string physicalScope,
        IReadOnlyList<string> tags) {
        var perUser = scope != HandlerCacheScope.Global;
        var namespaceCount = (perUser ? 2 : 1) * (origin.Segment is null ? 1 : 2);
        var physicalTags = new string[namespaceCount * tags.Count];
        var offset = 0;

        AppendTags(physicalTags, ref offset, physicalScope, tags);
        if (perUser) AppendTags(physicalTags, ref offset, GlobalScope, tags);
        if (origin.Segment is null) return physicalTags;

        AppendTags(physicalTags, ref offset, $"{origin.Segment}:{physicalScope}", tags);
        if (perUser) AppendTags(physicalTags, ref offset, $"{origin.Segment}:{GlobalScope}", tags);
        return physicalTags;
    }

    /// <summary>
    /// The tags an eviction clears: exactly the requested scope's namespace. Global clears the global namespace, which every result
    /// carries (see <see cref="CreateEntryTags"/>); CurrentUser clears only the calling user's.
    /// </summary>
    /// <remarks>
    /// In one of several stores, that namespace is the store's plus the one of the application's own store: a command there changes the
    /// rows of its store alone, so the others keep their results, while a result cached in the application's own store may have been
    /// gathered from all of them. A command in the application's own store clears the results of every store, since a handler in any of
    /// them may have read the application's own rows; so does one in no store, which nothing keeps from reaching any.
    /// </remarks>
    private static string[] CreateInvalidationTags(StoreNamespace origin, string physicalScope, IReadOnlyList<string> tags) {
        var offset = 0;
        if (origin.Kind != StoreScopeKind.Keyed) {
            var everyStore = new string[tags.Count];
            AppendTags(everyStore, ref offset, physicalScope, tags);
            return everyStore;
        }

        var physicalTags = new string[tags.Count * 2];
        AppendTags(physicalTags, ref offset, $"{origin.Segment}:{physicalScope}", tags);
        AppendTags(physicalTags, ref offset, $"{OwnStoreSegment}:{physicalScope}", tags);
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

    private StoreNamespace ResolveStore() {
        var scope = StoreScope.In(services);
        return scope.Kind switch {
            // A host with one database: keys and tags name no store.
            StoreScopeKind.Only => new StoreNamespace(scope.Kind, null),
            StoreScopeKind.Own => new StoreNamespace(scope.Kind, OwnStoreSegment),
            // Hashed like user ids, because a hint can be read by whoever may connect to the database. The fixed-length hex segment also
            // can never read as the segment of the application's own store, whatever a key looks like.
            StoreScopeKind.Keyed => new StoreNamespace(scope.Kind, $"store:{Hash(scope.Key!)}"),
            _ => default
        };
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

    /// <summary>
    /// The store dimension of a key or tag. <see cref="Segment"/> is the namespace text of the store, and <see langword="null"/> when
    /// there is none to add.
    /// </summary>
    private readonly record struct StoreNamespace(StoreScopeKind Kind, string? Segment);
}
