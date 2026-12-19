using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Elarion.Abstractions.Pipeline;
using Elarion.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Workflows;

/// <summary>
/// The identity of the code this process runs, as a stalled run records it (spec 0083, FR-032): a run stalled by one build
/// is replayed again only by a node of another build, so a node of the build that stalled it does not try it over and
/// over, and a node of a new build tries it once.
/// </summary>
/// <remarks>
/// <para>
/// The identity is a hash of the module version ids of every assembly the code of a run can come from: the entry
/// assembly; the composed workflow classes and their inputs; the composed jobs' handlers and commands, steps that run as
/// jobs included; and every composed request handler with its request and response types, which is where a step's handler
/// and its answer type live. A generic type counts with its type arguments, so the answer <c>T</c> of a
/// <c>Result&lt;List&lt;T&gt;&gt;</c> counts. The handlers are those the generated registrations hold as
/// <see cref="HandlerMetadata"/>, keyed by request type; nothing is scanned. Assemblies of the runtime (<c>System</c>,
/// <c>System.*</c>, <c>Microsoft.*</c>, <c>mscorlib</c>, <c>netstandard</c>) are left out: they change with a runtime
/// update, not with the application's code.
/// </para>
/// <para>
/// A deterministic build gives an assembly the same version id for the same source, so two nodes of one build agree, and a
/// change to any of these assemblies gives a new identity. A change to an assembly none of them is, such as a helper
/// library a handler calls, is not seen as a new build; a stalled run then goes on when an operator accepts the change, or
/// with the next build that touches one. A change that is no change for the run (a new handler of another module) gives a
/// new identity too, and costs one replay of each stalled run. Where the runtime cannot give a module version id, the
/// assembly's full name and informational version stand in for it.
/// </para>
/// </remarks>
/// <param name="id">The identity, at most 64 characters.</param>
internal sealed class WorkflowBuild(string id) {
    /// <summary>The identity, as <c>elarion_workflow_runs.stall_build</c> keeps it.</summary>
    public string Id { get; } = id;

    /// <summary>The identity of the code composed in <paramref name="services"/>.</summary>
    public static WorkflowBuild Of(IServiceProvider services) {
        ArgumentNullException.ThrowIfNull(services);
        return Of(AssembliesOf(services));
    }

    /// <summary>The identity of <paramref name="assemblies"/>, each by <paramref name="versionOf"/> or its module version id.</summary>
    public static WorkflowBuild Of(IEnumerable<Assembly> assemblies, Func<Assembly, string>? versionOf = null) {
        ArgumentNullException.ThrowIfNull(assemblies);
        versionOf ??= VersionOf;
        var parts = assemblies.Distinct().Select(versionOf).Order(StringComparer.Ordinal);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts)));
        return new WorkflowBuild(Convert.ToHexStringLower(hash.AsSpan(0, 16)));
    }

    /// <summary>The assemblies the code of a run composed in <paramref name="services"/> can come from, by name.</summary>
    public static IReadOnlyList<Assembly> AssembliesOf(IServiceProvider services) {
        ArgumentNullException.ThrowIfNull(services);
        return AssembliesOf(services.GetRequiredService<WorkflowCatalog>(), services.GetService<JobCatalog>(),
            services.GetKeyedServices<HandlerMetadata>(KeyedService.AnyKey), Assembly.GetEntryAssembly());
    }

    /// <summary>The assemblies of the given workflows, jobs, handlers and entry assembly, without the runtime's, by name.</summary>
    public static IReadOnlyList<Assembly> AssembliesOf(WorkflowCatalog workflows, JobCatalog? jobs,
        IEnumerable<HandlerMetadata> handlers, Assembly? entry) {
        ArgumentNullException.ThrowIfNull(workflows);
        ArgumentNullException.ThrowIfNull(handlers);
        var assemblies = new HashSet<Assembly>();
        if (entry is not null) assemblies.Add(entry);
        foreach (var workflow in workflows.Workflows) {
            Add(assemblies, workflow.WorkflowType);
            Add(assemblies, workflow.InputType);
        }

        if (jobs is not null)
            foreach (var job in jobs.All) {
                Add(assemblies, job.HandlerType);
                Add(assemblies, job.CommandType);
            }

        foreach (var handler in handlers) {
            Add(assemblies, handler.HandlerType);
            Add(assemblies, handler.RequestType);
            Add(assemblies, handler.ResponseType);
        }

        return [.. assemblies.Where(static a => !IsRuntime(a)).OrderBy(static a => a.FullName, StringComparer.Ordinal)];
    }

    private static void Add(HashSet<Assembly> assemblies, Type type) {
        while (type.HasElementType) type = type.GetElementType()!;
        if (type.IsGenericParameter) return;
        assemblies.Add(type.Assembly);
        if (!type.IsGenericType) return;
        foreach (var argument in type.GenericTypeArguments) Add(assemblies, argument);
    }

    private static bool IsRuntime(Assembly assembly) {
        var name = assembly.GetName().Name ?? "";
        return name is "System" or "mscorlib" or "netstandard"
               || name.StartsWith("System.", StringComparison.Ordinal)
               || name.StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    private static string VersionOf(Assembly assembly) {
        try {
            var mvid = assembly.ManifestModule.ModuleVersionId;
            if (mvid != Guid.Empty) return mvid.ToString("N");
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException) {
            // The name and version below.
        }

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return $"{assembly.FullName}|{informational}";
    }
}
