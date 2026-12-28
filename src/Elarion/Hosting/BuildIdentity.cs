using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Hosting;

/// <summary>
/// The identity of the code this process runs: the same on every node of one build of an application, and another one for a
/// build with other code (ADR-0315). Whoever has it from two builds knows that they differ: a stalled workflow run keeps it,
/// so that a node of another build tries the run again. It is no version anybody chose, and it does not say which build is
/// newer.
/// </summary>
/// <remarks>
/// <para>
/// The identity is a hash of the module version ids of the assemblies the application's code lives in: the entry assembly,
/// every composed request handler with its request and response types, what packages add as
/// <see cref="BuildIdentityTypes"/>, and every assembly these reference, directly or not. A generic type counts with its
/// type arguments, so the answer <c>T</c> of a <c>Result&lt;List&lt;T&gt;&gt;</c> counts. The handlers are those the generated registrations hold as
/// <see cref="HandlerMetadata"/>, keyed by request type; nothing is scanned. Assemblies of the runtime (<c>System</c>,
/// <c>System.*</c>, <c>Microsoft.*</c>, <c>mscorlib</c>, <c>netstandard</c>) are left out: they change with a runtime
/// update, not with the application's code.
/// </para>
/// <para>
/// A deterministic build gives an assembly the same version id for the same source, so two nodes of one build agree, and a
/// change to any of these assemblies gives a new identity, also one to a library that holds the type of a member or a helper
/// a handler calls. Native AOT does not know what an assembly references, so there only the ones named first count. Where the
/// runtime cannot give a module version id, the assembly's full name and informational version stand in for it.
/// </para>
/// </remarks>
public sealed class BuildIdentity {
    /// <summary>
    /// The HTTP header that names the build in the answers of an endpoint which has its <see cref="BuildIdentity"/> as metadata:
    /// every operation of the operation wire, and the stream of client events (ADR-0316).
    /// </summary>
    public const string HttpHeader = "Elarion-Build";

    /// <summary>Creates the identity of a build that is known by <paramref name="value"/>.</summary>
    /// <param name="value">The identity, at most 64 characters.</param>
    public BuildIdentity(string value) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Length, 64, nameof(value));
        Value = value;
    }

    /// <summary>The identity; opaque, and safe in a key, a header and a log.</summary>
    public string Value { get; }

    /// <summary>
    /// The identity of the code composed in <paramref name="services"/>. It reads every handler, so a caller keeps it.
    /// </summary>
    /// <param name="services">The application's services.</param>
    public static BuildIdentity Of(IServiceProvider services) {
        ArgumentNullException.ThrowIfNull(services);
        return Of(AssembliesOf(services));
    }

    /// <summary>The identity of <paramref name="assemblies"/>, each by <paramref name="versionOf"/> or its module version id.</summary>
    internal static BuildIdentity Of(IEnumerable<Assembly> assemblies, Func<Assembly, string>? versionOf = null) {
        ArgumentNullException.ThrowIfNull(assemblies);
        versionOf ??= VersionOf;
        var parts = assemblies.Distinct().Select(versionOf).Order(StringComparer.Ordinal);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts)));
        return new BuildIdentity(Convert.ToHexStringLower(hash.AsSpan(0, 16)));
    }

    /// <summary>The assemblies the code composed in <paramref name="services"/> lives in, without the runtime's, by name.</summary>
    internal static IReadOnlyList<Assembly> AssembliesOf(IServiceProvider services) {
        ArgumentNullException.ThrowIfNull(services);
        var assemblies = new HashSet<Assembly>();
        if (Assembly.GetEntryAssembly() is { } entry) assemblies.Add(entry);
        foreach (var handler in services.GetKeyedServices<HandlerMetadata>(KeyedService.AnyKey)) {
            Add(assemblies, handler.HandlerType);
            Add(assemblies, handler.RequestType);
            Add(assemblies, handler.ResponseType);
        }

        foreach (var added in services.GetServices<BuildIdentityTypes>())
            foreach (var type in added.Types)
                Add(assemblies, type);

        AddReferenced(assemblies);
        return [.. assemblies.Where(static a => !IsRuntime(a.GetName())).OrderBy(static a => a.FullName, StringComparer.Ordinal)];
    }

    // An enum or a record a contract only has as the type of a member is in the assembly of neither the handler nor its request.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "A reference that was trimmed away is so on every node of the build, and what it held is not in the application.")]
    internal static void AddReferenced(HashSet<Assembly> assemblies) {
        var open = new Queue<Assembly>(assemblies);
        while (open.TryDequeue(out var assembly)) {
            if (IsRuntime(assembly.GetName())) continue;

            AssemblyName[] references;
            try {
                references = assembly.GetReferencedAssemblies();
            }
            catch (NotSupportedException) {
                return;
            }

            foreach (var reference in references) {
                if (IsRuntime(reference)) continue;

                try {
                    var referenced = Assembly.Load(reference);
                    if (assemblies.Add(referenced)) open.Enqueue(referenced);
                }
                catch (Exception ex) when (ex is IOException or BadImageFormatException) {
                    // It is not deployed, on no node: nothing the application runs needs it.
                }
            }
        }
    }

    private static void Add(HashSet<Assembly> assemblies, Type type) {
        while (type.HasElementType) type = type.GetElementType()!;
        if (type.IsGenericParameter) return;
        assemblies.Add(type.Assembly);
        if (!type.IsGenericType) return;
        foreach (var argument in type.GenericTypeArguments) Add(assemblies, argument);
    }

    private static bool IsRuntime(AssemblyName assembly) {
        var name = assembly.Name ?? "";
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

/// <summary>
/// Types whose assemblies count for the <see cref="BuildIdentity"/> beside those of the request handlers. A package that
/// composes application code of another kind registers one as a singleton.
/// </summary>
/// <param name="types">The types; their generic arguments count as well.</param>
public sealed class BuildIdentityTypes(IReadOnlyList<Type> types) {
    /// <summary>The types.</summary>
    public IReadOnlyList<Type> Types { get; } = types ?? throw new ArgumentNullException(nameof(types));
}
