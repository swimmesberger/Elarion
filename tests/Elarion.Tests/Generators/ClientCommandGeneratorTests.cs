using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary><c>[ClientCommand]</c> (spec 0144, FR-001 and FR-002): a command is registered with its module, or is <c>ELCMD001</c>.</summary>
public sealed class ClientCommandGeneratorTests {
    private const string Preamble =
        """
        using System;
        using System.Collections.Generic;
        using Elarion.Abstractions.Connections;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Results;

        #nullable enable
        namespace Sample.Greenhouse {
            [AppModule("Greenhouse")]
            public static class GreenhouseModule { }

            public sealed record Reading(double Celsius);

        """;

    [Fact]
    public void ACommand_IsRegisteredWithItsModule() {
        var result = Run(Preamble + """
                [ClientCommand("vent.open", Expires = "12h", RunsFor = "00:30:00", Replace = true)]
                public sealed record OpenVent(int Percent) : IClientCommand<Reading>;

                [ClientCommand("lamp.blink")]
                internal sealed record BlinkLamp : IClientCommand;

                [ClientCommand("a.list")]
                public sealed record ListAll : IClientCommand<IReadOnlyList<int>>;
            }
            """);

        var registration = File(result, "GreenhouseClientCommandExtensions.g.cs");
        registration.Should()
            .Contain("Type = typeof(global::Sample.Greenhouse.OpenVent),")
            .And.Contain("Type = typeof(global::Sample.Greenhouse.BlinkLamp),")
            .And.Contain("Name = \"vent.open\",")
            .And.Contain("Expires = new global::System.TimeSpan(432000000000L),")
            .And.Contain("RunsFor = new global::System.TimeSpan(18000000000L),")
            .And.Contain("Expires = new global::System.TimeSpan(1200000000L),")
            .And.Contain("RunsFor = new global::System.TimeSpan(6000000000L),")
            .And.Contain("ElarionCapability.ClientCommands, Module = \"Greenhouse\", Handler = \"OpenVent\"");
        registration.Split("Replace = true,").Should().HaveCount(2, "one of them replaces");
        // Spec 0161 FR-006: what the client brings back is a contract too, and lamp.blink brings nothing.
        registration.Should().Contain("ResultType = typeof(global::Sample.Greenhouse.Reading),")
            .And.Contain("ResultType = typeof(global::System.Collections.Generic.IReadOnlyList<int>),");
        registration.Split("ResultType = ").Should().HaveCount(3);
        registration.IndexOf("a.list", StringComparison.Ordinal).Should()
            .BeLessThan(registration.IndexOf("lamp.blink", StringComparison.Ordinal));
        Generated(result).Should()
            .Contain("global::Sample.Greenhouse.GreenhouseClientCommandExtensions.AddGreenhouseClientCommands(services);")
            .And.Contain("        AddClientCommands(services);")
            .And.Contain("JsonTypeInfo<global::Sample.Greenhouse.OpenVent>")
            .And.Contain("JsonTypeInfo<global::Sample.Greenhouse.BlinkLamp>")
            .And.Contain("JsonTypeInfo<global::Sample.Greenhouse.Reading>")
            .And.Contain("JsonTypeInfo<global::System.Collections.Generic.IReadOnlyList<int>>");
    }

    [Theory]
    [InlineData("Open", "", "public sealed record", "IClientCommand", "lowercase letters")]
    [InlineData("1a", "", "public sealed record", "IClientCommand", "starting with a letter")]
    [InlineData("a", ", Expires = \"soon\"", "public sealed record", "IClientCommand", "Expires 'soon' cannot be read")]
    [InlineData("a", ", RunsFor = \"soon\"", "public sealed record", "IClientCommand", "RunsFor 'soon' cannot be read")]
    [InlineData("a", ", Expires = \"4s\"", "public sealed record", "IClientCommand", "between five seconds and 30 days")]
    [InlineData("a", ", RunsFor = \"31d\"", "public sealed record", "IClientCommand", "between five seconds and 30 days")]
    [InlineData("a", "", "public abstract record", "IClientCommand", "can be created")]
    [InlineData("a", "", "public sealed record", "IDisposable", "does not implement IClientCommand")]
    [InlineData("a", "", "public sealed record", "IClientCommand<Reading>, IClientCommand<int>", "more than one type of result")]
    public void ADeclarationThatCannotBeUsed_IsReported(string name, string more, string type, string contract, string reason) {
        var body = contract == "IDisposable" ? " { public void Dispose() { } }" : ";";
        var result = Run(Preamble + $$"""
                [ClientCommand("{{name}}"{{more}})]
                {{type}} Open : {{contract}}{{body}}
            }
            """, expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELCMD001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("ClientCommandExtensions.g.cs"));
    }

    [Theory]
    [InlineData("[ClientCommand(\"a\")] private sealed record Open : IClientCommand<Reading>;", "its class is private")]
    [InlineData("private sealed record Secret; [ClientCommand(\"a\")] public sealed record Open : IClientCommand<Secret>;", "Secret is private")]
    public void WhatTheRegistrationCannotName_IsReported(string declaration, string reason) {
        var result = Run(Preamble + $$"""
                public static class Outer {
                    {{declaration}}
                }
            }
            """, expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
    }

    [Fact]
    public void TwoDeclarationsOfOneName_AreBothReported() {
        var result = Run(Preamble + """
                [ClientCommand("a")] public sealed record One : IClientCommand<Reading>;
                [ClientCommand("a")] public sealed record Two : IClientCommand<int>;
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
                [ClientCommand("a")] public sealed record One : IClientCommand<int>;
            }
            """, expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture)
            .Should().Contain("under no [AppModule]");
    }

    [Fact]
    public void AnIrrelevantEdit_ReusesTheOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new ClientCommandGenerator(),
            Preamble + "[ClientCommand(\"a\", Expires = \"30s\")] public sealed record Open : IClientCommand<Reading>;\n}",
            "ClientCommands", "ClientCommandsCombined");
    }

    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ClientCommandGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ClientCommandGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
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
