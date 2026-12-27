using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary><c>[ClientCall]</c> (spec 0133, FR-001 and FR-002): a call is registered with its module, or is <c>ELCALL001</c>.</summary>
public sealed class ClientCallGeneratorTests {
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
    public void ACall_IsRegisteredWithItsModule() {
        var result = Run(Preamble + """
                [ClientCall("sensor.read", Timeout = "15s")]
                public sealed record ReadSensor(int Channel) : IClientCall<Reading>;

                [ClientCall("lamp.blink")]
                internal sealed record BlinkLamp : IClientCall<Unit>;

                [ClientCall("a.list")]
                public sealed record ListAll : IClientCall<IReadOnlyList<int>>;
            }
            """);

        var registration = File(result, "GreenhouseClientCallExtensions.g.cs");
        registration.Should()
            .Contain("new global::Elarion.Abstractions.Connections.ClientCallDescriptor<global::Sample.Greenhouse.ReadSensor, global::Sample.Greenhouse.Reading>")
            .And.Contain("ClientCallDescriptor<global::Sample.Greenhouse.BlinkLamp, global::Elarion.Abstractions.Results.Unit>")
            .And.Contain("ClientCallDescriptor<global::Sample.Greenhouse.ListAll, global::System.Collections.Generic.IReadOnlyList<int>>")
            .And.Contain("Name = \"sensor.read\",")
            .And.Contain("Timeout = new global::System.TimeSpan(150000000L),")
            .And.Contain("Timeout = new global::System.TimeSpan(100000000L),");
        registration.IndexOf("a.list", StringComparison.Ordinal).Should()
            .BeLessThan(registration.IndexOf("lamp.blink", StringComparison.Ordinal));
        Generated(result).Should()
            .Contain("global::Sample.Greenhouse.GreenhouseClientCallExtensions.AddGreenhouseClientCalls(services);")
            .And.Contain("        AddClientCalls(services);")
            .And.Contain("JsonTypeInfo<global::Sample.Greenhouse.ReadSensor>")
            .And.Contain("JsonTypeInfo<global::Sample.Greenhouse.BlinkLamp>")
            .And.Contain("JsonTypeInfo<global::Sample.Greenhouse.Reading>")
            .And.NotContain("JsonTypeInfo<global::Elarion.Abstractions.Results.Unit>");
    }

    [Theory]
    [InlineData("Open", "", "public sealed record", "IClientCall<Reading>", "lowercase letters")]
    [InlineData("1a", "", "public sealed record", "IClientCall<Reading>", "starting with a letter")]
    [InlineData("device.read", "", "public sealed record", "IClientCall<Reading>", "belong to the device protocol")]
    [InlineData("devices.read", "", "public sealed record", "IClientCall<Reading>", "belong to the device protocol")]
    [InlineData("a", ", Timeout = \"soon\"", "public sealed record", "IClientCall<Reading>", "Timeout 'soon' cannot be read")]
    [InlineData("a", ", Timeout = \"500ms\"", "public sealed record", "IClientCall<Reading>", "Timeout")]
    [InlineData("a", ", Timeout = \"61s\"", "public sealed record", "IClientCall<Reading>", "between one and 60 seconds")]
    [InlineData("a", "", "public abstract record", "IClientCall<Reading>", "can be created")]
    [InlineData("a", "", "public sealed record", "IDisposable", "does not implement IClientCall<TResult>")]
    [InlineData("a", "", "public sealed record", "IClientCall<Reading>, IClientCall<int>", "more than once")]
    public void ADeclarationThatCannotBeUsed_IsReported(string name, string more, string type, string contract, string reason) {
        var body = contract == "IDisposable" ? " { public void Dispose() { } }" : ";";
        var result = Run(Preamble + $$"""
                [ClientCall("{{name}}"{{more}})]
                {{type}} Open : {{contract}}{{body}}
            }
            """, expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELCALL001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("ClientCallExtensions.g.cs"));
    }

    [Theory]
    [InlineData("[ClientCall(\"a\")] private sealed record Open : IClientCall<Reading>;", "its class is private")]
    [InlineData("private sealed record Secret; [ClientCall(\"a\")] public sealed record Open : IClientCall<Secret>;", "Secret is private")]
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
                [ClientCall("a")] public sealed record One : IClientCall<Reading>;
                [ClientCall("a")] public sealed record Two : IClientCall<int>;
            }
            """, expectErrors: true);

        result.Diagnostics.Should().HaveCount(2).And.OnlyContain(static diagnostic => diagnostic.Id == "ELCALL001");
        result.Diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Greenhouse.One, Sample.Greenhouse.Two");
    }

    [Fact]
    public void ACallInNoModule_IsReported() {
        var result = Run(Preamble + """
            }
            namespace Elsewhere {
                [ClientCall("a")] public sealed record One : IClientCall<int>;
            }
            """, expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture)
            .Should().Contain("under no [AppModule]");
    }

    [Fact]
    public void AnIrrelevantEdit_ReusesTheOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new ClientCallGenerator(),
            Preamble + "[ClientCall(\"a\", Timeout = \"3s\")] public sealed record Open : IClientCall<Reading>;\n}",
            "ClientCalls", "ClientCallsCombined");
    }

    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ClientCallGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ClientCallGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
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
