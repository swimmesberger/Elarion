using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace Elarion.Tests;

/// <summary>
/// One <see cref="PortableExecutableReference"/> per assembly path, shared by every Roslyn compilation the tests
/// build. Roslyn reuses metadata only between compilations that hold the same reference instance; creating a
/// fresh reference for each of the several hundred trusted-platform assemblies on every compilation made the
/// generator and analyzer tests hold tens of gigabytes when run in parallel.
/// </summary>
internal static class SharedMetadataReferences {
    private static readonly ConcurrentDictionary<string, PortableExecutableReference> Cache = new(StringComparer.Ordinal);

    /// <summary>The shared reference for the assembly at <paramref name="path"/>.</summary>
    public static PortableExecutableReference FromFile(string path) =>
        Cache.GetOrAdd(path, static p => MetadataReference.CreateFromFile(p));

    private static readonly Lazy<HashSet<string>> PackagedModules = new(static () => {
        var trusted = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?.Split(Path.PathSeparator) ?? [];
        var modules = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in trusted.Where(static p => Path.GetFileName(p).StartsWith("Elarion.", StringComparison.Ordinal)))
            if (ShipsAModule(path))
                modules.Add(path);
        return modules;
    });

    /// <summary>
    /// The paths of <paramref name="trusted"/> without the framework packages that ship a module (the Agents module,
    /// ADR-0207) or a part of one (the operations on workflow runs, a part of the Jobs module that Elarion.Workflows
    /// carries): referencing one composes its module, so a test that asserts which modules a host composes leaves
    /// them out.
    /// </summary>
    public static IEnumerable<string> WithoutPackagedModules(IEnumerable<string> trusted) =>
        trusted.Where(static path => !PackagedModules.Value.Contains(path));

    private static bool ShipsAModule(string path) {
        using var stream = File.OpenRead(path);
        using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
        if (!pe.HasMetadata)
            return false;
        var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes()) {
            var attribute = reader.GetCustomAttribute(handle);
            var blob = reader.GetBlobReader(attribute.Value);
            if (blob.Length < 4)
                continue;
            blob.ReadUInt16();
            // AssemblyMetadataAttribute(string key, string value): the first fixed argument is the key.
            try {
                if (blob.ReadSerializedString() is "Elarion.Manifest.Module.v3" or "Elarion.Manifest.ModulePart.v1")
                    return true;
            }
            catch (BadImageFormatException) {
            }
        }

        return false;
    }
}
