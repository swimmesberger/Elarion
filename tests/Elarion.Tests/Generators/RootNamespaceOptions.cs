using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Tests.Generators;

/// <summary>
/// The MSBuild properties a generator driver passes on: the <c>RootNamespace</c>, so a test compilation with a unique
/// assembly name still gets its generated statics (<c>ElarionPermissions</c>, <c>ElarionFeatureFlags</c>) in the
/// namespace its source uses, and, for a host, <c>ElarionBootstrapper=true</c>, which makes the library-shaped test
/// compilation an application assembly that gets the bootstrapper and the composition entry (ADR-0152).
/// </summary>
internal sealed class RootNamespaceOptions : AnalyzerConfigOptionsProvider {
    private static readonly AnalyzerConfigOptions None = new Options(new Dictionary<string, string>());

    public RootNamespaceOptions(string? rootNamespace, bool bootstrapperHost = false,
        IReadOnlyDictionary<string, string>? properties = null) {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (rootNamespace is not null) values["build_property.RootNamespace"] = rootNamespace;
        if (bootstrapperHost) values["build_property.ElarionBootstrapper"] = "true";
        if (properties is not null)
            foreach (var (key, value) in properties)
                values["build_property." + key] = value;
        GlobalOptions = new Options(values);
    }

    /// <summary>The options of an application assembly: the bootstrapper and the composition entry are generated.</summary>
    public static RootNamespaceOptions Host { get; } = new(null, bootstrapperHost: true);

    public override AnalyzerConfigOptions GlobalOptions { get; }

    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) {
        return None;
    }

    public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) {
        return None;
    }

    private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) {
            return values.TryGetValue(key, out value);
        }
    }
}
