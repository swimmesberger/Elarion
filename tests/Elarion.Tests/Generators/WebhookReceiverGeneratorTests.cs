using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary><c>[WebhookReceiver]</c> (spec 0160, FR-001, FR-002 and FR-009): a receiver and its queue are registered with their module, or the build says why not.</summary>
public sealed class WebhookReceiverGeneratorTests {
    private const string Preamble =
        """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Queues;
        using Elarion.Abstractions.Webhooks;

        #nullable enable
        namespace Sample.Billing {
            [AppModule("Billing")]
            public static partial class BillingModule { }

            public sealed class Scheme : IWebhookScheme {
                public VerifiedWebhook? Verify(WebhookRequest request, IReadOnlyList<string> secrets) => null;
            }

        """;

    private const string Handler =
        """
            public sealed class BookPayment : IHandler<PaymentWebhook> {
                public ValueTask<Result> HandleAsync(PaymentWebhook webhook, CancellationToken ct) => new(Result.Success());
            }
        """;

    [Fact]
    public void Spec0160_FR001_AReceiver_IsRegisteredWithItsModule_AndWithTheQueueOfItsHandler() {
        var result = Run(Preamble + Handler + """

                [WebhookReceiver("payments", Aliases = ["old-payments"], Scheme = typeof(Scheme))]
                public sealed record PaymentWebhook : ReceivedWebhook;
            }
            """);

        var registration = File(result, "BillingWebhookReceiverExtensions.g.cs");
        registration.Should()
            .Contain("Name = \"payments\",")
            .And.Contain("Aliases = new[] { \"old-payments\" },")
            .And.Contain("Module = \"Billing\",")
            .And.Contain("Type = typeof(global::Sample.Billing.PaymentWebhook),")
            .And.Contain("Scheme = new global::Sample.Billing.Scheme(),")
            .And.Contain("Body = received.Body,");
        Generated(result).Should()
            .Contain("global::Sample.Billing.BillingWebhookReceiverExtensions.AddBillingWebhookReceivers(services);")
            .And.Contain("        AddWebhookReceivers(services);")
            .And.Contain("ElarionCapability.WebhookReceivers, Module = \"Billing\", Handler = \"PaymentWebhook\", IsModuleSwitchedOff = isSwitchedOff")
            .And.Contain("\"webhooks.payments\"")
            .And.Contain("\"webhooks.old-payments\"")
            .And.Contain("JsonTypeInfo<global::Sample.Billing.PaymentWebhook>");
    }

    [Theory]
    [InlineData("\"\"", "a part of the URL")]
    [InlineData("\"Payments\"", "a part of the URL")]
    [InlineData("\"pay/ments\"", "a part of the URL")]
    [InlineData("\"pay.ments\"", "a part of the URL")]
    [InlineData("\"-payments\"", "a part of the URL")]
    [InlineData("\"payments\", Aliases = [\"Old\"]", "a part of the URL")]
    [InlineData("\"deliver\"", "taken by the framework")]
    [InlineData("\"maxbodybytes\"", "taken by the framework")]
    public void Spec0160_FR002_ANameThatIsNoPartOfAUrl_IsReported(string arguments, string reason) {
        Expect($"{Preamble}{Handler}\n[WebhookReceiver({arguments})] public sealed record PaymentWebhook : ReceivedWebhook;\n}}", "ELWHK010", reason);
    }

    [Theory]
    [InlineData("[WebhookReceiver(\"a\")] public sealed record E;", "does not derive from ReceivedWebhook")]
    [InlineData("[WebhookReceiver(\"a\")] public abstract record E : ReceivedWebhook;", "abstract or generic")]
    [InlineData("[WebhookReceiver(\"a\")] public sealed record E<T> : ReceivedWebhook;", "abstract or generic")]
    [InlineData("[WebhookReceiver(\"a\")] public sealed record E(string Name) : ReceivedWebhook;", "no constructor without parameters")]
    [InlineData("[WebhookReceiver(\"a\")] public sealed record E : ReceivedWebhook { public required string Name { get; init; } }", "Name is required")]
    [InlineData("[WebhookReceiver(\"a\"), Queue(\"b\")] public sealed record E : ReceivedWebhook;", "[Queue] too")]
    [InlineData("public static class Outer { [WebhookReceiver(\"a\")] private sealed record E : ReceivedWebhook; }", "private, protected or file-local")]
    [InlineData("[WebhookReceiver(\"a\")] file sealed record E : ReceivedWebhook;", "private, protected or file-local")]
    public void Spec0160_FR002_ARecordTheEndpointCannotMake_IsReported(string declaration, string reason) {
        Expect($"{Preamble}{declaration}\n}}", "ELWHK011", reason);
    }

    [Theory]
    [InlineData("typeof(string)", "does not implement IWebhookScheme")]
    [InlineData("typeof(IWebhookScheme)", "no class that can be created")]
    [InlineData("typeof(Other)", "no constructor without parameters")]
    [InlineData("typeof(Unset)", "Header is required, and nobody sets it")]
    public void Spec0160_FR009_ASchemeThatCannotCheck_IsReported(string scheme, string reason) {
        Expect($$"""
            {{Preamble}}{{Handler}}
                public sealed class Other(string key) : IWebhookScheme {
                    public VerifiedWebhook? Verify(WebhookRequest request, IReadOnlyList<string> secrets) => null;
                }
                public sealed class Unset : IWebhookScheme {
                    public required string Header { get; init; }
                    public VerifiedWebhook? Verify(WebhookRequest request, IReadOnlyList<string> secrets) => null;
                }
                [WebhookReceiver("payments", Scheme = {{scheme}})] public sealed record PaymentWebhook : ReceivedWebhook;
            }
            """, "ELWHK012", reason);
    }

    [Fact]
    public void Spec0160_FR002_ANameUsedTwice_IsReported() {
        Expect(Preamble + Handler + """

                [WebhookReceiver("payments")] public sealed record PaymentWebhook : ReceivedWebhook;
                [WebhookReceiver("other", Aliases = ["payments"])] public sealed record SecondWebhook : ReceivedWebhook;
                public sealed class BookSecond : IHandler<SecondWebhook> {
                    public ValueTask<Result> HandleAsync(SecondWebhook webhook, CancellationToken ct) => new(Result.Success());
                }
            }
            """, "ELWHK010", "a webhook goes to one receiver");
    }

    [Fact]
    public void Spec0160_FR002_AReceiverWithoutAHandler_IsAWarning_AndOneOfTheDeadIsNone() {
        Expect(Preamble + """
                [WebhookReceiver("payments")] public sealed record PaymentWebhook : ReceivedWebhook;
                public sealed class Lost : IHandler<DeadMessage<PaymentWebhook>> {
                    public ValueTask<Result> HandleAsync(DeadMessage<PaymentWebhook> webhook, CancellationToken ct) => new(Result.Success());
                }
            }
            """, "ELWHK013", "no handler takes it; write a class with IHandler<", DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Spec0160_FR002_AReceiverInNoModule_IsAWarning() {
        Expect(Preamble + """
            }
            namespace Elsewhere {
                [WebhookReceiver("payments")] public sealed record PaymentWebhook : ReceivedWebhook;
            }
            """, "ELWHK013", "under no [AppModule] namespace", DiagnosticSeverity.Warning);
    }

    [Fact]
    public void AnIrrelevantEdit_ReusesTheOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new WebhookReceiverGenerator(),
            Preamble + Handler + "\n[WebhookReceiver(\"payments\")] public sealed record PaymentWebhook : ReceivedWebhook;\n}",
            "WebhookReceivers", "WebhookReceiversHandled", "WebhookReceiversCombined");
    }

    private static void Expect(string source, string id, string reason, DiagnosticSeverity severity = DiagnosticSeverity.Error) {
        var result = Run(source, expectErrors: true);
        var diagnostic = result.Diagnostics.Should().ContainSingle(static one => one.Id.StartsWith("ELWHK")).Which;
        (diagnostic.Id, diagnostic.Severity).Should().Be((id, severity));
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
    }

    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "WebhookReceiverGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new WebhookReceiverGenerator().AsSourceGenerator(), new HandlerRegistrationGenerator().AsSourceGenerator(),
                new ModuleDefaultServicesGenerator().AsSourceGenerator()
            ],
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
