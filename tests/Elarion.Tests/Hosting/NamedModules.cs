using Elarion.Abstractions.Hosting;
using Elarion.Hosting;

namespace Elarion.Tests.Hosting;

/// <summary>What the generated composition of a host says of the opt-in modules it names (ADR-0317), for a host a test composes by hand.</summary>
internal static class NamedModules {
    public static void NameModules(this IElarionBuilder elarion, params string[] modules) {
        var assembly = new ElarionComposedAssembly { Name = "Sample.Host", Version = "1.0.0" };
        elarion.Describe(new ElarionCompositionDescription {
            Application = assembly,
            Modules = [.. modules.Select(module => new ElarionComposedModule { Name = module, Assembly = assembly, IsOptIn = true })]
        });
    }
}
