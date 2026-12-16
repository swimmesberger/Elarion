using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// The MSBuild properties that decide what Elarion generates in an assembly (ADR-0152). Generation is on wherever the
/// generator runs, which is every assembly that references the <c>Elarion</c> package; an application assembly also
/// gets the bootstrapper. The <c>Elarion</c> package makes these properties visible to the compiler
/// (<c>buildTransitive/Elarion.targets</c>).
/// </summary>
internal static class ElarionBuildProperties {
    /// <summary><c>ElarionGeneration=false</c>: the assembly references Elarion for its types only, nothing is generated.</summary>
    public const string Generation = "build_property.ElarionGeneration";

    /// <summary><c>ElarionBootstrapper=true|false</c>: overrides whether the assembly gets the bootstrapper.</summary>
    public const string Bootstrapper = "build_property.ElarionBootstrapper";

    /// <summary>The test SDKs' <c>IsTestProject</c>: a test project is an executable that is no application.</summary>
    public const string IsTestProject = "build_property.IsTestProject";

    /// <summary>Whether generation is on: everywhere unless <c>ElarionGeneration</c> is <c>false</c>.</summary>
    public static bool IsGenerationEnabled(AnalyzerConfigOptions options) {
        return !IsFalse(options, Generation);
    }

    /// <summary>
    /// Whether the assembly gets the bootstrapper: generation is on, and either <c>ElarionBootstrapper</c> says
    /// <c>true</c>, or it is unset and the assembly is an executable that is no test project.
    /// </summary>
    public static bool IsBootstrapperHost(AnalyzerConfigOptions options, OutputKind outputKind) {
        if (!IsGenerationEnabled(options))
            return false;

        if (IsTrue(options, Bootstrapper))
            return true;

        if (IsFalse(options, Bootstrapper))
            return false;

        return outputKind is OutputKind.ConsoleApplication or OutputKind.WindowsApplication
                   or OutputKind.WindowsRuntimeApplication
               && !IsTrue(options, IsTestProject);
    }

    /// <summary>Whether the assembly is a test project.</summary>
    public static bool IsTest(AnalyzerConfigOptions options) {
        return IsTrue(options, IsTestProject);
    }

    private static bool IsTrue(AnalyzerConfigOptions options, string key) {
        return options.TryGetValue(key, out var value)
               && string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFalse(AnalyzerConfigOptions options, string key) {
        return options.TryGetValue(key, out var value)
               && string.Equals(value.Trim(), "false", StringComparison.OrdinalIgnoreCase);
    }
}
