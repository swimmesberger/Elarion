using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary><c>[ClientCommand]</c> on a command to a device (spec 0121, FR-010; spec 0144, FR-024): a command is registered with its module, or is <c>ELCMD001</c>.</summary>
public sealed class DeviceCommandGeneratorTests {
    private const string Preamble =
        """
        using System;
        using Elarion.Abstractions.Connections;
        using Elarion.Abstractions.Modules;
        using Elarion.Devices;

        #nullable enable
        namespace Sample.Greenhouse {
            [AppModule("Greenhouse")]
            public static class GreenhouseModule { }

            public sealed record ValveStatus(bool Open);

            public sealed record Opened(int Percent);

            [DeviceKind("greenhouse.valve")]
            public sealed class Valve : IDeviceKind<ValveStatus>;

            [DeviceKind("greenhouse.meter")]
            public sealed class Meter : IDeviceKind<ValveStatus>;

            public sealed class NoKind;

        """;

    [Fact]
    public void ACommand_IsRegisteredWithItsModule() {
        var result = Run(Preamble + """
                [ClientCommand("open", Expires = "30s", RunsFor = "1h", Replace = true)]
                public sealed record OpenValve(int Percent) : IDeviceCommand<Valve, Opened>;

                [ClientCommand("open")]
                internal sealed record OpenMeter : IDeviceCommand<Meter>;
            }
            """);

        var registration = File(result, "GreenhouseClientCommandExtensions.g.cs");
        registration.Should().Contain("Name = \"open\",")
            .And.Contain("Kind = \"greenhouse.valve\",")
            .And.Contain("Type = typeof(global::Sample.Greenhouse.OpenValve),")
            .And.Contain("Expires = new global::System.TimeSpan(300000000L),")
            .And.Contain("RunsFor = new global::System.TimeSpan(36000000000L),")
            .And.Contain("Kind = \"greenhouse.meter\",")
            .And.Contain("Expires = new global::System.TimeSpan(1200000000L),")
            .And.Contain("RunsFor = new global::System.TimeSpan(6000000000L),");
        registration.Split("Replace = true").Should().HaveCount(2);
        Generated(result).Should()
            .Contain("global::Sample.Greenhouse.GreenhouseClientCommandExtensions.AddGreenhouseClientCommands(services);")
            .And.Contain("        AddClientCommands(services);")
            .And.Contain("JsonTypeInfo<global::Sample.Greenhouse.OpenValve>")
            .And.Contain("JsonTypeInfo<global::Sample.Greenhouse.Opened>");
    }

    [Theory]
    [InlineData("Open", "", "sealed record", "IDeviceCommand<Valve>", "lowercase letters")]
    [InlineData("a", ", Expires = \"soon\"", "sealed record", "IDeviceCommand<Valve>", "Expires 'soon' cannot be read")]
    [InlineData("a", ", Expires = \"31d\"", "sealed record", "IDeviceCommand<Valve>", "between five seconds and 30 days")]
    [InlineData("a", ", RunsFor = \"100ms\"", "sealed record", "IDeviceCommand<Valve>", "RunsFor")]
    [InlineData("a", "", "abstract record", "IDeviceCommand<Valve>", "can be created")]
    [InlineData("a", "", "sealed record", "IDeviceCommand", "nor, for a command to a device, IDeviceCommand<TKind>")]
    [InlineData("a", "", "sealed record", "IDeviceCommand<NoKind>", "NoKind is not marked [DeviceKind]")]
    [InlineData("a", "", "sealed record", "IDeviceCommand<Valve>, IDeviceCommand<Meter>", "more than one kind")]
    [InlineData("a", "", "sealed record", "IDeviceCommand<Valve, Opened>, IDeviceCommand<Valve, ValveStatus>", "more than one type of result")]
    [InlineData("a", "", "sealed record", "IDeviceCommand<Valve>, IClientCommand", "implements both")]
    [InlineData("a", "", "sealed record", "IDeviceCommand, IClientCommand<Opened>", "implements both")]
    public void ADeclarationThatCannotBeUsed_IsReported(string name, string more, string type, string contract, string reason) {
        var result = Run(Preamble + $$"""
                [ClientCommand("{{name}}"{{more}})]
                public {{type}} Open : {{contract}};
            }
            """, expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELCMD001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("ClientCommandExtensions.g.cs"));
    }

    // The registry says what a host without devices lacks, and a name belongs to a kind.
    [Fact]
    public void ACommandToAnotherClient_CanHaveTheSameName_AndAloneNeedsAProviderOfClientCommands() {
        var result = Run(Preamble + """
                [ClientCommand("open")] public sealed record OpenValve : IDeviceCommand<Valve>;
                [ClientCommand("open")] public sealed record OpenPage : IClientCommand;
            }
            """);

        File(result, "GreenhouseClientCommandExtensions.g.cs").Should()
            .Contain("new global::Elarion.Devices.DeviceCommandDescriptor")
            .And.Contain("new global::Elarion.Abstractions.Connections.ClientCommandDescriptor");
        File(result, "Sample_Greenhouse_GreenhouseModuleElarionModuleServices.ClientCommandUses.g.cs").Should()
            .Contain("ElarionCapability.ClientCommands, Module = \"Greenhouse\", Handler = \"OpenPage\"")
            .And.Contain("ElarionCapability.Devices, Module = \"Greenhouse\", Handler = \"OpenValve\"");
    }

    [Fact]
    public void TwoDeclarationsOfOneNameForOneKind_AreBothReported() {
        var result = Run(Preamble + """
                [ClientCommand("a")] public sealed record One : IDeviceCommand<Valve>;
                [ClientCommand("a")] public sealed record Two : IDeviceCommand<Valve>;
            }
            """, expectErrors: true);

        result.Diagnostics.Should().HaveCount(2).And.OnlyContain(static diagnostic => diagnostic.Id == "ELCMD001");
        result.Diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Greenhouse.One, Sample.Greenhouse.Two");
    }

    [Fact]
    public void ACommandInNoModule_IsReported() {
        var result = Run(Preamble + """
            }
            namespace Elsewhere {
                [ClientCommand("a")] public sealed record One : IDeviceCommand<Sample.Greenhouse.Valve>;
            }
            """, expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture)
            .Should().Contain("under no [AppModule]");
    }

    [Fact]
    public void AnIrrelevantEdit_ReusesTheOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new ClientCommandGenerator(),
            Preamble + "[ClientCommand(\"a\", Expires = \"3m\")] public sealed record Open : IDeviceCommand<Valve>;\n}",
            "ClientCommands", "ClientCommandsCombined");
    }

    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "DeviceCommandGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new DeviceKindGenerator().AsSourceGenerator(), new ClientCommandGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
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
