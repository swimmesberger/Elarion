using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Sql.Tenancy;

/// <summary>
/// The hand-out to every tenant (spec 0070, FR-011 to FR-013): the active tenants as the catalog lists them now, a scope
/// inside each, a few at a time, and in each an enqueue through <see cref="IJobs"/> with a once-key of the job that hands
/// out and the command. Scoped: it asks the scope's <see cref="IJobContext"/> which job runs.
/// </summary>
/// <remarks>
/// The call knows that it runs in a job across tenants from the job the scope runs: the scope's job context names the
/// command, and the descriptor of that command's job says whether the build marked it as one of the application's own store
/// (<see cref="JobDescriptor.OwnStore"/>). That holds under a store per tenant, where such a job runs on the catalog, and
/// on an instance per tenant, where it runs inside the instance's one tenant.
/// </remarks>
internal sealed class TenantJobs(
    IServiceProvider services,
    ITenantCatalog catalog,
    IJobContext? context,
    TenantJobDescriptors jobs,
    IElarionJsonSerialization? json,
    ILogger<TenantJobs>? logger) : ITenantJobs {
    /// <inheritdoc />
    public async Task<IReadOnlyList<TenantJob>> EnqueueInEachAsync<TCommand>(TCommand command,
        TenantJobsOptions? options = null, CancellationToken cancellationToken = default)
        where TCommand : class, ICommand {
        ArgumentNullException.ThrowIfNull(command);
        options ??= new TenantJobsOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConcurrency, 1, nameof(options));
        if (options is { DueAt: not null, Delay: not null })
            throw new ArgumentException(
                "The tenants' jobs are due at a time or after a delay, not both: set TenantJobsOptions.DueAt or "
                + "TenantJobsOptions.Delay.", nameof(options));

        var parent = RunningJobAcrossTenants();
        var descriptor = jobs.For(typeof(TCommand));
        if (descriptor.OwnStore)
            throw new InvalidOperationException(
                $"The command '{typeof(TCommand).FullName}' cannot be handed out to the tenants: its job "
                + $"'{descriptor.Name}' is itself a job across tenants, which runs once for the whole application. Enqueue "
                + "it with IJobs, or hand out a command whose job runs in a tenant.");

        // Refused here, before any tenant, as each tenant's enqueue would refuse it (spec 0084, FR-003).
        if (options.Queue is { } queue && queue != descriptor.Queue && !descriptor.OtherQueues.Contains(queue))
            throw new ArgumentException(
                $"The job '{descriptor.Name}' cannot wait in the queue '{queue}': it declares the queues "
                + string.Join(", ", descriptor.OtherQueues.Prepend(descriptor.Queue).Select(static name => $"'{name}'"))
                + ". Name one of them in TenantJobsOptions.Queue, or list the queue in the OtherQueues of its [Job].",
                nameof(options));

        var jobOptions = new JobOptions {
            DueAt = options.DueAt,
            Delay = options.Delay,
            OnceKey = TenantHandOutKey.Of(parent, descriptor, command, json!.Options),
            Queue = options.Queue
        };
        var tenants = await catalog.ListAsync(TenantState.Active, cancellationToken).ConfigureAwait(false);
        var enqueued = new ConcurrentDictionary<string, EnqueuedJob>(StringComparer.Ordinal);
        var results = await TenantLoop.RunAsync(tenants, static tenant => tenant.TenantId, options.MaxConcurrency,
            async (tenant, token) => {
                // A scope of its own inside the tenant, without a unit of work: the tenant's job commits by itself.
                await using var scope = TenantScopedServices.CreateScope(services, tenant.TenantId);
                var job = await scope.ServiceProvider.GetRequiredService<IJobs>()
                    .EnqueueAsync(command, jobOptions, token).ConfigureAwait(false);
                enqueued[tenant.TenantId] = job;
            },
            (tenantId, ex) => logger?.LogWarning(ex, "The job {JobName} could not be handed out to tenant {TenantId}.",
                descriptor.Name, tenantId),
            cancellationToken).ConfigureAwait(false);

        var handedOut = results.Where(static result => result.Succeeded)
            .Select(result => new TenantJob { TenantId = result.TenantId, Job = enqueued[result.TenantId] })
            .ToList();
        var failed = results.Where(static result => !result.Succeeded).ToList();
        if (failed.Count > 0) throw new TenantJobsException(failed, handedOut);

        return handedOut;
    }

    // The id of the job across tenants this scope runs (FR-013), or a refusal that says why there is none.
    private Guid RunningJobAcrossTenants() {
        if (context is not { JobId: { } id, CommandType: { } commandType } || json is null)
            throw new InvalidOperationException(
                "ITenantJobs.EnqueueInEachAsync runs only in a job across tenants ([Job] with [AcrossTenants]), and this "
                + "scope runs no job. The hand-out is made once because such a job starts again after a crash and then "
                + "adds only what is missing; outside of one, a crash would leave some tenants without their work. "
                + "Enqueue a job across tenants that hands the command out, or enqueue the command in one tenant with IJobs.");

        // The delivery of an event has no command that names its job, and it belongs to the tenant of its publish.
        if (!jobs.TryFor(commandType, out var running) || !running.OwnStore)
            throw new InvalidOperationException(
                $"ITenantJobs.EnqueueInEachAsync cannot run in {(running is null ? "the delivery of an event" : $"the job '{running.Name}'")}: it is a job of the tenant it was "
                + "enqueued in, and the hand-out runs only in a job across tenants, once for the whole application. Mark "
                + "the job [AcrossTenants] and [NoTransaction], or do only the work of the tenant the job runs in.");

        return id;
    }
}

/// <summary>The jobs of the host by the command they run: those of its modules and those a package makes (<see cref="IJobDescriptorSource"/>).</summary>
/// <remarks>Two jobs that run one command stop the host at its start, so the last one is as good as the first here.</remarks>
internal sealed class TenantJobDescriptors(IEnumerable<JobDescriptor> descriptors, IEnumerable<IJobDescriptorSource> sources) {
    private readonly FrozenDictionary<Type, JobDescriptor> _byCommand = descriptors
        .Concat(sources.SelectMany(static source => source.Descriptors))
        .GroupBy(static descriptor => descriptor.CommandType)
        .ToFrozenDictionary(static jobs => jobs.Key, static jobs => jobs.Last());

    /// <summary>The job whose handler takes <paramref name="commandType"/>, if a composed handler with <c>[Job]</c> does.</summary>
    public bool TryFor(Type commandType, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out JobDescriptor? descriptor) {
        return _byCommand.TryGetValue(commandType, out descriptor);
    }

    /// <summary>The job that runs <paramref name="commandType"/>.</summary>
    /// <exception cref="InvalidOperationException">No composed handler with <c>[Job]</c> takes the command.</exception>
    public JobDescriptor For(Type commandType) {
        return TryFor(commandType, out var descriptor)
            ? descriptor
            : throw new InvalidOperationException(
                $"The command '{commandType.FullName}' cannot be handed out to the tenants: no composed handler with [Job] takes it. "
                + "Add [Job(\"name\")] to its handler, and compose the handler's module and switch it on.");
    }
}

/// <summary>
/// The once-key of a hand-out (spec 0070, FR-012): the id of the job that hands out and a SHA-256 hash of the command as
/// the job store writes it, brought into a form that does not depend on the order a dictionary's entries or a set's
/// elements were added in, so the same command gives the same key in every attempt and on every node.
/// </summary>
/// <remarks>
/// <para>
/// The command is serialized as the job store serializes it (its descriptor, with the canonical options), and the JSON
/// is then written again: every object's members in ordinal order, which covers dictionaries, whose order is no part of
/// the command; and the elements of a collection whose declared type is a set in the ordinal order of their own form.
/// The canonical options' metadata of the command's type says which collection is a set. A list keeps its order, which is
/// part of the command.
/// </para>
/// <para>
/// A collection declared as neither (<c>IEnumerable&lt;T&gt;</c>, <c>ICollection&lt;T&gt;</c>,
/// <c>IReadOnlyCollection&lt;T&gt;</c>) is refused: it may hold a set at run time, whose order can differ between
/// attempts or processes (a hashed set of strings is ordered by a hash that differs per process), and a different order
/// would hand the command out a second time without a word. A set behind a member of type <see cref="object"/> or behind
/// a polymorphic base type is not seen.
/// </para>
/// </remarks>
internal static class TenantHandOutKey {
    private const string Prefix = "elarion.handout:";

    // Sets, whose elements' order is no part of the value: as declared, or as a base type of the declared type.
    private static readonly FrozenSet<Type> Sets = new[] {
        typeof(ISet<>), typeof(IReadOnlySet<>), typeof(HashSet<>), typeof(SortedSet<>), typeof(IImmutableSet<>),
        typeof(ImmutableHashSet<>), typeof(ImmutableSortedSet<>), typeof(FrozenSet<>)
    }.ToFrozenSet();

    // The interfaces of a collection that keeps an order.
    private static readonly FrozenSet<Type> Lists = new[] {
        typeof(IList<>), typeof(IReadOnlyList<>), typeof(IImmutableList<>), typeof(IImmutableQueue<>),
        typeof(IImmutableStack<>), typeof(System.Collections.IList)
    }.ToFrozenSet();

    /// <summary>The once-key of <paramref name="command"/> handed out by the job <paramref name="parent"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// The canonical options have no metadata of the command, or the command holds a collection that is neither a list
    /// nor a set.
    /// </exception>
    public static string Of(Guid parent, JobDescriptor descriptor, object command, JsonSerializerOptions options) {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(descriptor, command, options)));
        return Prefix + parent.ToString("N") + ":" + Convert.ToHexStringLower(hash);
    }

    /// <summary>The command as the job store writes it, in the form that the key hashes.</summary>
    public static string Canonical(JobDescriptor descriptor, object command, JsonSerializerOptions options) {
        if (!options.TryGetTypeInfo(descriptor.CommandType, out var info))
            throw new InvalidOperationException(
                $"The command '{descriptor.CommandType.FullName}' cannot be handed out: the canonical JSON options have no "
                + "metadata of it, so it cannot be compared with an earlier hand-out. Compose the module of its job with "
                + "its JSON context.");

        var node = JsonNode.Parse(descriptor.Serialize(command, options));
        return Write(node, info, options, descriptor.CommandType.Name);
    }

    private static string Write(JsonNode? node, JsonTypeInfo? info, JsonSerializerOptions options, string path) {
        switch (node) {
            case JsonObject members: {
                var properties = info?.Kind == JsonTypeInfoKind.Object
                    ? info.Properties.ToDictionary(static property => property.Name, StringComparer.Ordinal)
                    : null;
                var values = info?.Kind == JsonTypeInfoKind.Dictionary ? Of(info.ElementType, options) : null;
                var written = members.OrderBy(static member => member.Key, StringComparer.Ordinal).Select(member => {
                    var declared = properties is null
                        ? values
                        : properties.TryGetValue(member.Key, out var property) ? Of(property.PropertyType, options) : null;
                    return "\"" + JsonEncodedText.Encode(member.Key).Value + "\":"
                           + Write(member.Value, declared, options, path + "." + member.Key);
                });
                return "{" + string.Join(",", written) + "}";
            }
            case JsonArray elements: {
                var isSet = false;
                JsonTypeInfo? element = null;
                if (info is { Kind: JsonTypeInfoKind.Enumerable }) {
                    isSet = IsSet(info.Type, path);
                    element = Of(info.ElementType, options);
                }

                var written = elements.Select((value, index) => Write(value, element, options, $"{path}[{index}]"))
                    .ToList();
                if (isSet) written.Sort(StringComparer.Ordinal);
                return "[" + string.Join(",", written) + "]";
            }
            case null:
                return "null";
            default:
                return node.ToJsonString();
        }
    }

    private static JsonTypeInfo? Of(Type? type, JsonSerializerOptions options) {
        return type is not null && options.TryGetTypeInfo(type, out var info) ? info : null;
    }

    // Whether the elements of a collection declared as `type` form a set; a list keeps its order; anything else is refused.
    private static bool IsSet(Type type, string path) {
        if (type.IsArray) return false;

        for (var current = type; current is not null; current = current.BaseType)
            if (current.IsGenericType && Sets.Contains(current.GetGenericTypeDefinition()))
                return true;

        if (!type.IsInterface && !type.IsAbstract) return false;

        if (Lists.Contains(type.IsGenericType ? type.GetGenericTypeDefinition() : type)) return false;

        throw new InvalidOperationException(
            $"The command cannot be handed out: '{path}' is declared as '{Display(type)}', which may hold a list or a set, and "
            + "the hand-out compares commands to give each tenant its job once. A set's order can differ between attempts "
            + "and processes, and the command would be handed out again. Declare it as a list (IReadOnlyList<T>, T[]) when "
            + "its order is part of the command, or as a set (IReadOnlySet<T>, HashSet<T>) when it is not.");
    }

    private static string Display(Type type) {
        return type.IsGenericType
            ? type.Name[..type.Name.IndexOf('`')] + "<" + string.Join(", ", type.GetGenericArguments().Select(Display)) + ">"
            : type.Name;
    }
}
