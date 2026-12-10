using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// What the host's composition entry calls from its referenced assemblies (ADR-0152, ADR-0153): each assembly's
/// <c>ElarionAssemblyServices</c>, each package's default registration, and each declared port. Read from the
/// <c>[assembly: AssemblyMetadata]</c> entries of the references, cached per reference, and sorted, so the generated
/// composition is deterministic.
/// </summary>
internal sealed record HostReferences(
    EquatableArray<string> AssemblyServices,
    EquatableArray<string> PackageDefaults,
    EquatableArray<PortDiscovery.Port> Ports) {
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

    private static HostReferences Read(MetadataReference reference, CancellationToken ct) {
        var services = new List<string>();
        var defaults = new List<string>();
        var ports = new List<PortDiscovery.Port>();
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
            }

        return new HostReferences(services.ToEquatableArray(), defaults.ToEquatableArray(), ports.ToEquatableArray());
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
            list.SelectMany(static r => r.Ports)
                .Distinct()
                .OrderBy(static p => p.Module, StringComparer.Ordinal)
                .ThenBy(static p => p.TypeFqn, StringComparer.Ordinal)
                .ToEquatableArray());
    }
}
