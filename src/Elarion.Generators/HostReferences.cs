using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// What the host's composition entry calls from its referenced assemblies (ADR-0152, ADR-0153): each assembly's
/// <c>ElarionAssemblyServices</c>, each package's default registration, and each declared port. Read from the
/// <c>[assembly: AssemblyMetadata]</c> entries of the references, cached per reference, and sorted, so the generated
/// composition is deterministic. <paramref name="OptInPorts"/> are the ports of opt-in modules (ADR-0317), which the host
/// has only with the module.
/// </summary>
internal sealed record HostReferences(
    EquatableArray<string> AssemblyServices,
    EquatableArray<string> PackageDefaults,
    EquatableArray<PortDiscovery.Port> Ports,
    EquatableArray<PortDiscovery.Port> OptInPorts) {
    /// <summary>The manifest key a package names its <c>IElarionPackageDefaults</c> type under.</summary>
    public const string PackageDefaultsKey = "Elarion.Manifest.PackageDefaults.v1";

    /// <summary>The composition entries of every reference of the compilation.</summary>
    public static IncrementalValueProvider<HostReferences> Collect(IncrementalGeneratorInitializationContext context) {
        return context.MetadataReferencesProvider
            .Select(static (reference, ct) => Read(reference, ct))
            .Collect()
            .Select(static (all, _) => Combine(all))
            .WithTrackingName("BootstrapperHostReferences");
    }

    /// <summary>These references with the ports of the opt-in modules the host names among <see cref="Ports"/>.</summary>
    public HostReferences Compose(HostOptIns optIns) {
        return OptInPorts.IsEmpty
            ? this
            : this with {
                Ports = Sort(Ports.Concat(OptInPorts.Where(port => optIns.Composes(port.Module, true)))),
                OptInPorts = EquatableArray<PortDiscovery.Port>.Empty
            };
    }

    private static HostReferences Read(MetadataReference reference, CancellationToken ct) {
        var services = new List<string>();
        var defaults = new List<string>();
        var ports = new List<PortDiscovery.Port>();
        var optIn = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in AssemblyMetadataReader.ReadRawEntries(reference, ct))
            switch (key) {
                case Generators.AssemblyServices.ManifestKey:
                    services.Add(value);
                    break;
                case PackageDefaultsKey:
                    defaults.Add(value);
                    break;
                case PortDiscovery.ManifestKey when PortDiscovery.Parse(value) is { } port:
                    ports.Add(port);
                    break;
                case ElarionManifest.ModuleKey
                    when ElarionManifest.TryDecodeModule(value, out var module) && module is { OptIn: true }:
                    optIn.Add(module.ModuleName);
                    break;
            }

        return new HostReferences(
            services.ToEquatableArray(),
            defaults.ToEquatableArray(),
            ports.Where(port => !optIn.Contains(port.Module)).ToEquatableArray(),
            ports.Where(port => optIn.Contains(port.Module)).ToEquatableArray());
    }

    private static HostReferences Combine(IEnumerable<HostReferences> all) {
        var list = all.ToList();
        return new HostReferences(
            list.SelectMany(static r => r.AssemblyServices)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static s => s, StringComparer.Ordinal)
                .ToEquatableArray(),
            list.SelectMany(static r => r.PackageDefaults)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static s => s, StringComparer.Ordinal)
                .ToEquatableArray(),
            Sort(list.SelectMany(static r => r.Ports)),
            Sort(list.SelectMany(static r => r.OptInPorts)));
    }

    private static EquatableArray<PortDiscovery.Port> Sort(IEnumerable<PortDiscovery.Port> ports) {
        return ports
            .Distinct()
            .OrderBy(static p => p.Module, StringComparer.Ordinal)
            .ThenBy(static p => p.TypeFqn, StringComparer.Ordinal)
            .ToEquatableArray();
    }
}
