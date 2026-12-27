using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary><c>[DeviceKind]</c> (spec 0120, FR-001, FR-002): a kind is registered with its module, or is <c>ELDEV001</c>.</summary>
public sealed class DeviceKindGeneratorTests {
    private const string Preamble =
        """
        using System;
        using Elarion.Abstractions.Modules;
        using Elarion.Devices;

        #nullable enable
        namespace Sample.Greenhouse {
            [AppModule("Greenhouse")]
            public static class GreenhouseModule { }

            public sealed record ValveStatus(bool Open);

            public sealed record MeterStatus(double Litres);

        """;

    [Fact]
    public void Spec0120_FR001_AKind_IsRegisteredWithItsModule() {
        var result = Run(Preamble + """
                [DeviceKind("greenhouse.valve", OfflineAfter = "3m")]
                public sealed class Valve : IDeviceKind<ValveStatus>;

                [DeviceKind("greenhouse.meter")]
                internal sealed class Meter : IDeviceKind<MeterStatus>;
            }
            """);

        var registration = File(result, "GreenhouseDeviceKindExtensions.g.cs");
        registration.Should().Contain("Name = \"greenhouse.valve\",")
            .And.Contain("Type = typeof(global::Sample.Greenhouse.Valve),")
            .And.Contain("StatusType = typeof(global::Sample.Greenhouse.ValveStatus),")
            .And.Contain("OfflineAfter = new global::System.TimeSpan(1800000000L),")
            .And.Contain("StatusType = typeof(global::Sample.Greenhouse.MeterStatus),");
        registration.Split("OfflineAfter").Should().HaveCount(2, "the meter has no limit");
        Generated(result).Should().Contain("global::Sample.Greenhouse.GreenhouseDeviceKindExtensions.AddGreenhouseDeviceKinds(services);")
            .And.Contain("        AddDeviceKinds(services);")
            .And.Contain("JsonTypeInfo<global::Sample.Greenhouse.ValveStatus>", "a status is read and written as JSON");
    }

    [Theory]
    [InlineData("Valve", "", "IDeviceKind<ValveStatus>", "lowercase letters")]
    [InlineData("", "", "IDeviceKind<ValveStatus>", "lowercase letters")]
    [InlineData("a_b", "", "IDeviceKind<ValveStatus>", "lowercase letters")]
    [InlineData("a", ", OfflineAfter = \"soon\"", "IDeviceKind<ValveStatus>", "'soon' cannot be read")]
    [InlineData("a", ", OfflineAfter = \"59s\"", "IDeviceKind<ValveStatus>", "between one minute and 90 days")]
    [InlineData("a", ", OfflineAfter = \"91d\"", "IDeviceKind<ValveStatus>", "between one minute and 90 days")]
    [InlineData("a", "", "IDisposable", "does not implement IDeviceKind<TStatus>")]
    [InlineData("a", "", "IDeviceKind<ValveStatus>, IDeviceKind<MeterStatus>", "more than once")]
    public void Spec0120_FR002_ADeclarationThatCannotBeUsed_IsReported(string name, string more, string contract, string reason) {
        var body = contract == "IDisposable" ? " { public void Dispose() { } }" : ";";
        var result = Run(Preamble + $$"""
                [DeviceKind("{{name}}"{{more}})]
                public sealed class Valve : {{contract}}{{body}}
            }
            """, expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELDEV001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("DeviceKindExtensions.g.cs"));
    }

    [Theory]
    [InlineData("public sealed class Valve<T> : IDeviceKind<ValveStatus>;", "type parameters")]
    [InlineData("public static class Outer { private sealed class Valve : IDeviceKind<ValveStatus>; }", "private")]
    public void Spec0120_FR002_AClassTheRegistrationCannotName_IsReported(string type, string reason) {
        var source = type.Contains("private") ? type.Replace("private sealed", "[DeviceKind(\"a\")] private sealed")
            : "[DeviceKind(\"a\")] " + type;

        Run(Preamble + source + "\n}", expectErrors: true).Diagnostics.Should().ContainSingle().Which
            .GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
    }

    [Fact]
    public void Spec0120_FR002_TwoDeclarationsOfOneKind_AreBothReported() {
        var result = Run(Preamble + """
                [DeviceKind("a")] public sealed class One : IDeviceKind<ValveStatus>;
                [DeviceKind("a")] public sealed class Two : IDeviceKind<ValveStatus>;
            }
            """, expectErrors: true);

        result.Diagnostics.Should().HaveCount(2).And.OnlyContain(static diagnostic => diagnostic.Id == "ELDEV001");
        result.Diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Greenhouse.One, Sample.Greenhouse.Two");
    }

    [Fact]
    public void Spec0120_FR001_AKindInNoModule_IsReported() {
        var result = Run(Preamble + """
            }
            namespace Elsewhere {
                [DeviceKind("a")] public sealed class One : IDeviceKind<Sample.Greenhouse.ValveStatus>;
            }
            """, expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture)
            .Should().Contain("under no [AppModule]");
    }

    [Fact]
    public void Spec0121_FR001_AConfiguration_IsRegisteredWithItsSource() {
        var result = Run(Preamble + """
                public sealed record ValveSettings(int Seconds);

                internal sealed class ValveSettingsSource : IDeviceConfigurationSource<ValveSettings> {
                    public System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result<ValveSettings>> GetAsync(
                        DeviceIdentity device, System.Threading.CancellationToken ct) => throw new NotSupportedException();
                }

                [DeviceKind("greenhouse.valve")]
                internal sealed class Valve : IDeviceKind<ValveStatus>, IConfiguredBy<ValveSettingsSource>;
            }
            """);

        File(result, "GreenhouseDeviceKindExtensions.g.cs").Should()
            .Contain("Configuration = global::Elarion.Devices.DeviceConfigurationDescriptor.For<global::Sample.Greenhouse.ValveSettingsSource, global::Sample.Greenhouse.ValveSettings>(),")
            .And.Contain("TryAddScoped<global::Sample.Greenhouse.ValveSettingsSource>(services);");
        Generated(result).Should().Contain("JsonTypeInfo<global::Sample.Greenhouse.ValveSettings>");
    }

    [Theory]
    [InlineData("public sealed class Source { }", "IConfiguredBy<Source>", "does not implement IDeviceConfigurationSource")]
    [InlineData("public abstract class Source : IDeviceConfigurationSource<ValveStatus> { public abstract System.Threading.Tasks.ValueTask<Elarion.Abstractions.Result<ValveStatus>> GetAsync(DeviceIdentity device, System.Threading.CancellationToken ct); }",
        "IConfiguredBy<Source>", "cannot")]
    [InlineData("public sealed class Source { }", "IConfiguredBy<Source>, IConfiguredBy<ValveStatus>", "more than once")]
    public void Spec0121_FR001_ASourceThatCannotBeUsed_IsReported(string source, string contracts, string reason) {
        var result = Run(Preamble + $$"""
                {{source}}
                [DeviceKind("a")]
                public sealed class Valve : IDeviceKind<ValveStatus>, {{contracts}};
            }
            """, expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELDEV001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason == "cannot" ? "not a class" : reason);
    }

    [Fact]
    public void AnIrrelevantEdit_ReusesTheOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new DeviceKindGenerator(),
            Preamble + "[DeviceKind(\"a\", OfflineAfter = \"3m\")] public sealed class Valve : IDeviceKind<ValveStatus>;\n}",
            "DeviceKinds", "DeviceKindsCombined");
    }

    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "DeviceKindGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new DeviceKindGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        var result = driver.GetRunResult();
        if (!expectErrors) {
            result.Diagnostics.Should().BeEmpty();
            output.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        }

        return result;
    }

    private static string Generated(GeneratorDriverRunResult result) {
        return string.Concat(result.GeneratedTrees.Select(static tree => tree.GetText().ToString()));
    }

    private static string File(GeneratorDriverRunResult result, string name) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), name, StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
    }
}
