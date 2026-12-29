using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary><c>[WebhookEvent]</c> (spec 0159, FR-001 and FR-002): an event is registered with its module, or the build says why not.</summary>
public sealed class WebhookEventGeneratorTests {
    private const string Preamble =
        """
        using System;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.ClientEvents;
        using Elarion.Abstractions.Messaging;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Webhooks;

        #nullable enable
        namespace Sample.Billing {
            [AppModule("Billing")]
            public static class BillingModule { }

        """;

    [Fact]
    public void Spec0159_FR001_AnEvent_IsRegisteredWithItsModule_AndWithWhoMayChooseIt() {
        var result = Run(Preamble + """
                [WebhookEvent("invoice.paid", Description = "An \"invoice\" was paid.")]
                [RequirePermission("invoices", Verbs.Read, AnyOf = ["books.read"])]
                [RequireRole("accountant")]
                [RequireClaim("plan", "gold", "silver")]
                [RequirePolicy("office-hours")]
                [RequireAuthenticated]
                public sealed record InvoicePaidWebhook(Guid InvoiceId) : IWebhookEvent;

                [WebhookEvent("Client_2.renamed")]
                internal sealed record ClientRenamed : IWebhookEvent;
            }
            """);

        var registration = File(result, "BillingWebhookEventExtensions.g.cs");
        registration.Should()
            .Contain("Name = \"invoice.paid\",")
            .And.Contain("Description = \"An \\\"invoice\\\" was paid.\",")
            .And.Contain("Module = \"Billing\",")
            .And.Contain("Type = typeof(global::Sample.Billing.InvoicePaidWebhook),")
            .And.Contain("RequirePermissionAttribute.Separator + \"read\") { AnyOf = [\"books.read\"] }],")
            .And.Contain("[\"accountant\"],")
            .And.Contain("RequireClaimAttribute(\"plan\", \"gold\", \"silver\")],")
            .And.Contain("[\"office-hours\"],")
            .And.Contain("Type = typeof(global::Sample.Billing.ClientRenamed),");
        Generated(result).Should()
            .Contain("global::Sample.Billing.BillingWebhookEventExtensions.AddBillingWebhookEvents(services);")
            .And.Contain("        AddWebhookEvents(services);")
            .And.Contain("JsonTypeInfo<global::Sample.Billing.InvoicePaidWebhook>")
            .And.Contain("JsonTypeInfo<global::Sample.Billing.ClientRenamed>");
    }

    [Fact]
    public void Spec0159_FR009_TheRequirementsOfABaseRecord_HoldForTheEvent() {
        var result = Run(Preamble + """
                [RequirePermission("invoices", "read")]
                public abstract record InvoiceWebhook : IWebhookEvent;

                [WebhookEvent("invoice.paid")]
                public sealed record InvoicePaidWebhook : InvoiceWebhook;
            }
            """);

        File(result, "BillingWebhookEventExtensions.g.cs").Should().Contain("PermissionRequirement(\"invoices\"");
    }

    [Theory]
    [InlineData("[WebhookEvent(\"\")] public sealed record E : IWebhookEvent;", "separated by dots")]
    [InlineData("[WebhookEvent(\"invoice.\")] public sealed record E : IWebhookEvent;", "separated by dots")]
    [InlineData("[WebhookEvent(\"invoice paid\")] public sealed record E : IWebhookEvent;", "separated by dots")]
    [InlineData("[WebhookEvent(\"invoice-paid\")] public sealed record E : IWebhookEvent;", "separated by dots")]
    [InlineData("[WebhookEvent(\"rechnung.bezahlt\u00fc\")] public sealed record E : IWebhookEvent;", "separated by dots")]
    [InlineData("[WebhookEvent(\"webhook.test\")] public sealed record E : IWebhookEvent;", "the event of a test")]
    [InlineData("public sealed record E : IWebhookEvent;", "it has no name")]
    [InlineData("[WebhookEvent(\"a\")] public sealed record E<T> : IWebhookEvent;", "without type parameters")]
    [InlineData("public static class Outer { [WebhookEvent(\"a\")] private sealed record E : IWebhookEvent; }", "private, protected or file-local")]
    [InlineData("[WebhookEvent(\"a\")] file sealed record E : IWebhookEvent;", "file-local")]
    [InlineData("[WebhookEvent(\"a\"), RequireResource(typeof(Guid))] public sealed record E(Guid Id) : IWebhookEvent;", "[RequireResource] cannot be asked")]
    [InlineData("[WebhookEvent(\"a\"), AllowAnonymous] public sealed record E : IWebhookEvent;", "[AllowAnonymous] cannot be asked")]
    public void Spec0159_FR002_ADeclarationThatCannotBeUsed_IsReported(string declaration, string reason) {
        var result = Run($"{Preamble}{declaration}\n}}", expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWHK001");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("WebhookEventExtensions.g.cs"));
    }

    [Fact]
    public void Spec0159_FR002_TwoEventsWithOneName_AreBothReported() {
        var result = Run(Preamble + """
                [WebhookEvent("a")] public sealed record One : IWebhookEvent;
                [WebhookEvent("a")] public sealed record Two : IWebhookEvent;
            }
            """, expectErrors: true);

        result.Diagnostics.Should().HaveCount(2).And.OnlyContain(static diagnostic => diagnostic.Id == "ELWHK002");
    }

    [Fact]
    public void Spec0159_FR002_AnEventInNoModule_IsAWarning() {
        var result = Run(Preamble + """
            }
            namespace Elsewhere {
                [WebhookEvent("a")] public sealed record One : IWebhookEvent;
            }
            """, expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        (diagnostic.Id, diagnostic.Severity).Should().Be(("ELWHK003", DiagnosticSeverity.Warning));
    }

    [Theory]
    [InlineData("IDomainEvent", "a domain event")]
    [InlineData("IIntegrationEvent", "an integration event")]
    [InlineData("IClientEvent", "a client event")]
    public void Spec0159_FR002_AnEventOfTheInside_IsNoEventForTheOutside(string contract, string reason) {
        var result = Run($"{Preamble}[WebhookEvent(\"a\")] public sealed record One : IWebhookEvent, {contract};\n}}", expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELWHK004");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
    }

    [Fact]
    public void AnIrrelevantEdit_ReusesTheOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new WebhookEventRegistrationGenerator(),
            Preamble + "[WebhookEvent(\"a\"), RequireClaim(\"plan\", \"gold\")] public sealed record One : IWebhookEvent;\n}",
            "WebhookEvents", "WebhookEventsCombined");
    }

    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "WebhookEventGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new WebhookEventRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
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
