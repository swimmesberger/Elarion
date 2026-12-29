using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Covers <see cref="ClientEventRegistrationGenerator"/> (ADR-0043): per-module topic registration inferred
/// from <c>IClientEvent</c> contracts ({module}.{name}, trailing <c>Event</c> stripped, <c>[ClientEvent]</c>
/// override), subscribe-time requirements read from <c>[RequirePermission]</c>/<c>[RequireRole]</c>, the
/// <c>ConfigureDefaultServices</c> filler wiring, the ELCEV diagnostics, and pipeline cacheability.
/// </summary>
public sealed class ClientEventGeneratorTests {
    private const string Preamble =
        """
        using System;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.ClientEvents;
        using Elarion.Abstractions.Modules;

        """;

    [Fact]
    public void RegistersTopicsPerModuleWithInferredNamesAndRequirements() {
        const string source = Preamble +
                              """

                              namespace Sample.Invoicing {
                                  [AppModule("Invoicing")]
                                  public static partial class InvoicingModule { }

                                  [RequirePermission("invoices", "read")]
                                  public sealed record InvoiceChanged : IClientEvent {
                                      public required Guid InvoiceId { get; init; }
                                  }

                                  // Trailing "Event" suffix strips: importProgress, not importProgressEvent.
                                  public sealed record ImportProgressEvent : IClientEvent {
                                      public required int Processed { get; init; }
                                  }
                              }
                              """;

        var result = Generate(source);
        var extensions = GetGenerated(result, "InvoicingClientEventExtensions.g.cs");

        extensions.Should().Contain("public static IServiceCollection AddInvoicingClientEvents(");
        extensions.Should().Contain(
            "events.AddTopic<global::Sample.Invoicing.ImportProgressEvent>(\"invoicing.importProgress\");");
        extensions.Should().Contain(
            "events.AddTopic<global::Sample.Invoicing.InvoiceChanged>(\"invoicing.invoiceChanged\", static topic => topic");
        extensions.Should().Contain(".RequirePermission(\"invoices\", \"read\"));");
        // The ConfigureDefaultServices filler wires it into the module aggregation.
        result.GeneratedTrees
            .Select(tree => tree.GetText().ToString())
            .Should()
            .Contain(text =>
                text.Contains("static partial void AddClientEvents", StringComparison.Ordinal) &&
                text.Contains("AddInvoicingClientEvents(services)", StringComparison.Ordinal));
    }

    [Fact]
    public void ATopicTakesTheAlternativesOfItsPermission() {
        const string source = Preamble +
                              """

                              namespace Sample.Invoicing {
                                  [AppModule("Invoicing")]
                                  public static partial class InvoicingModule { }

                                  [RequirePermission("invoices", "read", AnyOf = [ClientEventGeneratorTests.ElarionPermissions.Reports.Read, "audit.read"])]
                                  [DeclarePermission("reports", "read")]
                                  public sealed record InvoiceChanged : IClientEvent {
                                      public required Guid InvoiceId { get; init; }
                                  }
                              }
                              """;

        GetGenerated(Generate(source), "InvoicingClientEventExtensions.g.cs").Should().Contain(
            ".RequirePermission(\"invoices\", \"read\", global::ClientEventGeneratorTests.ElarionPermissions.Reports.Read, \"audit.read\"));");
    }

    [Fact]
    public void ATopicWhosePermissionCannotBeRead_IsABuildError() {
        const string source = Preamble +
                              """

                              namespace Sample.Invoicing {
                                  [AppModule("Invoicing")]
                                  public static partial class InvoicingModule { }

                                  [RequirePermission("invoices", "read", AnyOf = [Generated.Unknown])]
                                  public sealed record InvoiceChanged : IClientEvent {
                                      public required Guid InvoiceId { get; init; }
                                  }
                              }
                              """;

        RunForDiagnostics(source).Should().ContainSingle(d => d.Id == "ELAUTH010")
            .Which.GetMessage().Should().Contain("InvoiceChanged").And.Contain("[RequirePermission]");
    }

    [Fact]
    public void ClientEventAttributeOverridesTheFullTopicName() {
        const string source = Preamble +
                              """

                              namespace Sample.Invoicing {
                                  [AppModule("Invoicing")]
                                  public static partial class InvoicingModule { }

                                  [ClientEvent("invoicing.legacyName")]
                                  [RequireRole("admin")]
                                  public sealed record RenamedContract : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }

                                  [ClientEvent("billing.invoiceChanged")]
                                  public sealed record PinnedOutsideItsModule : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }
                              }
                              """;

        var extensions = GetGenerated(Generate(source), "InvoicingClientEventExtensions.g.cs");

        extensions.Should().Contain(
            "events.AddTopic<global::Sample.Invoicing.RenamedContract>(\"invoicing.legacyName\", static topic => topic");
        extensions.Should().Contain(".RequireRole(\"admin\"));");
        // The owning module travels with its topics, also with one whose pinned name starts with another module's.
        extensions.Should().Contain("events.ForModule(\"Invoicing\");");
        extensions.Should().Contain("events.AddTopic<global::Sample.Invoicing.PinnedOutsideItsModule>(\"billing.invoiceChanged\");");
    }

    [Fact]
    public void RequirePolicyAttribute_EmitsTheOptionsCall_AloneAndWithAPermission() {
        const string source = Preamble +
                              """

                              namespace Sample.Plant {
                                  [AppModule("Plant")]
                                  public static partial class PlantModule { }

                                  [RequirePolicy("plant.people")]
                                  public sealed record ValveChanged : IClientEvent {
                                      public required string Id { get; init; }
                                  }

                                  [RequirePermission("pumps", "read")]
                                  [RequirePolicy("plant.people")]
                                  public sealed record PumpChanged : IClientEvent {
                                      public required string Id { get; init; }
                                  }
                              }
                              """;

        var extensions = GetGenerated(Generate(source), "PlantClientEventExtensions.g.cs");

        extensions.Split(".RequirePolicy(\"plant.people\"));").Should().HaveCount(3);
        extensions.Should().Contain(".RequirePermission(\"pumps\", \"read\")");
    }

    [Fact]
    public void AllowAnyResourceAttributeEmitsTheOptionsCall() {
        const string source = Preamble +
                              """

                              namespace Sample.Market {
                                  [AppModule("Market")]
                                  public static partial class MarketModule { }

                                  // Resource segment declared a routing key — alone and combined with a requirement.
                                  [AllowAnyResource]
                                  public sealed record QuoteChanged : IClientEvent {
                                      public required string Symbol { get; init; }
                                  }

                                  [AllowAnyResource]
                                  [RequireRole("trader")]
                                  public sealed record OrderBookChanged : IClientEvent {
                                      public required string Symbol { get; init; }
                                  }
                              }
                              """;

        var extensions = GetGenerated(Generate(source), "MarketClientEventExtensions.g.cs");

        extensions.Should().Contain(
            "events.AddTopic<global::Sample.Market.QuoteChanged>(\"market.quoteChanged\", static topic => topic");
        extensions.Should().Contain(".AllowAnyResource());");
        extensions.Should().Contain(
            "events.AddTopic<global::Sample.Market.OrderBookChanged>(\"market.orderBookChanged\", static topic => topic");
        extensions.Should().Contain(".RequireRole(\"trader\")");
    }

    [Fact]
    public void PublishedOnEveryNodeAttributeEmitsTheOptionsCall() {
        const string source = Preamble +
                              """

                              namespace Sample.Market {
                                  [AppModule("Market")]
                                  public static partial class MarketModule { }

                                  [PublishedOnEveryNode]
                                  public sealed record QuoteChanged : IClientEvent {
                                      public required string Symbol { get; init; }
                                  }

                                  public sealed record OrderPlaced : IClientEvent {
                                      public required string Symbol { get; init; }
                                  }
                              }
                              """;

        var extensions = GetGenerated(Generate(source), "MarketClientEventExtensions.g.cs");

        extensions.Should().Contain(
            "events.AddTopic<global::Sample.Market.QuoteChanged>(\"market.quoteChanged\", static topic => topic");
        extensions.Should().Contain(".PublishedOnEveryNode());");
        extensions.Should().Contain("events.AddTopic<global::Sample.Market.OrderPlaced>(\"market.orderPlaced\");");
    }

    [Fact]
    public void SubscriptionObserverAttributeEmitsTheOptionsCalls() {
        const string source = Preamble +
                              """

                              namespace Sample.Market {
                                  [AppModule("Market")]
                                  public static partial class MarketModule { }

                                  internal sealed class QuoteObserver : IClientEventSubscriptionObserver;

                                  [AllowAnyResource]
                                  [SubscriptionObserver<QuoteObserver>(InterestLingerSeconds = 30)]
                                  public sealed record QuoteChanged : IClientEvent {
                                      public required string Symbol { get; init; }
                                  }
                              }
                              """;

        var extensions = GetGenerated(Generate(source), "MarketClientEventExtensions.g.cs");

        extensions.Should().Contain(
            "events.AddTopic<global::Sample.Market.QuoteChanged>(\"market.quoteChanged\", static topic => topic");
        extensions.Should().Contain(".AllowAnyResource()");
        extensions.Should().Contain(".ObserveSubscriptions<global::Sample.Market.QuoteObserver>()");
        extensions.Should().Contain(".WithInterestLinger(global::System.TimeSpan.FromSeconds(30)));");
    }

    [Fact]
    public void Spec0085_FR001_PerTenantAttributeEmitsTheOptionsCall() {
        const string source = Preamble +
                              """

                              namespace Sample.Invoicing {
                                  [AppModule("Invoicing")]
                                  public static partial class InvoicingModule { }

                                  // Per tenant alone, and combined with a requirement.
                                  [PerTenant]
                                  public sealed record InvoiceChanged : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }

                                  [PerTenant]
                                  [RequirePermission("payments", "read")]
                                  public sealed record PaymentChanged : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }
                              }
                              """;

        var extensions = GetGenerated(Generate(source), "InvoicingClientEventExtensions.g.cs");

        var lines = extensions.Split('\n').Select(static line => line.TrimEnd('\r').Trim()).ToList();
        var invoice = lines.IndexOf(
            "events.AddTopic<global::Sample.Invoicing.InvoiceChanged>(\"invoicing.invoiceChanged\", static topic => topic");
        var payment = lines.IndexOf(
            "events.AddTopic<global::Sample.Invoicing.PaymentChanged>(\"invoicing.paymentChanged\", static topic => topic");
        invoice.Should().BeGreaterThanOrEqualTo(0);
        payment.Should().BeGreaterThanOrEqualTo(0);
        lines[invoice + 1].Should().Be(".PerTenant());");
        lines[payment + 1].Should().Be(".RequirePermission(\"payments\", \"read\")");
        lines[payment + 2].Should().Be(".PerTenant());");
    }

    [Fact]
    public void Spec0085_FR014_APermissionForAllTenants_IsEmitted_FromALiteralAndFromAConstant() {
        const string source = Preamble +
                              """

                              namespace Sample.Invoicing {
                                  [AppModule("Invoicing")]
                                  public static partial class InvoicingModule {
                                      public const string AllTenants = "invoicing.allTenants";
                                  }

                                  [PerTenant(AllTenantsPermission = InvoicingModule.AllTenants)]
                                  public sealed record InvoiceChanged : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }

                                  [PerTenant(AllTenantsPermission = "payments.allTenants")]
                                  public sealed record PaymentChanged : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }
                              }
                              """;

        var extensions = GetGenerated(Generate(source), "InvoicingClientEventExtensions.g.cs");

        extensions.Should().Contain(".PerTenant(\"invoicing.allTenants\"));").And.Contain(".PerTenant(\"payments.allTenants\"));")
            .And.NotContain(".PerTenant()");
    }

    [Fact]
    public void Spec0085_FR008_ReportsElcev004ForPerTenantWithAllowAnyResource_AndWithholdsTheTopic() {
        const string source = Preamble +
                              """

                              namespace Sample.Invoicing {
                                  [AppModule("Invoicing")]
                                  public static partial class InvoicingModule { }

                                  [PerTenant]
                                  [AllowAnyResource]
                                  public sealed record LeakyChanged : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }

                                  [PerTenant]
                                  public sealed record InvoiceChanged : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }
                              }
                              """;

        var diagnostics = RunForDiagnostics(source);
        var extensions = GetGenerated(Generate(source), "InvoicingClientEventExtensions.g.cs");

        diagnostics.Should().ContainSingle(d => d.Id == "ELCEV004" && d.Severity == DiagnosticSeverity.Error)
            .Which.GetMessage().Should().Contain("Sample.Invoicing.LeakyChanged");
        extensions.Should().NotContain("LeakyChanged");
        extensions.Should().Contain("events.AddTopic<global::Sample.Invoicing.InvoiceChanged>");
    }

    [Fact]
    public void ReportsElcev001WhenEventNotInAnyModule() {
        const string source = Preamble +
                              """

                              namespace Sample.Invoicing {
                                  [AppModule("Invoicing")]
                                  public static partial class InvoicingModule { }
                              }

                              namespace Sample.Outside {
                                  public sealed record OrphanChanged : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }
                              }
                              """;

        var diagnostics = RunForDiagnostics(source);

        diagnostics.Any(d => d.Id == "ELCEV001" && d.Severity == DiagnosticSeverity.Warning).Should().BeTrue();
    }

    [Fact]
    public void ReportsElcev002OnDuplicateTopicNames() {
        const string source = Preamble +
                              """

                              namespace Sample.Invoicing {
                                  [AppModule("Invoicing")]
                                  public static partial class InvoicingModule { }

                                  public sealed record InvoiceChanged : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }

                                  [ClientEvent("invoicing.invoiceChanged")]
                                  public sealed record CollidingContract : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }
                              }
                              """;

        var diagnostics = RunForDiagnostics(source);

        diagnostics.Count(d => d.Id == "ELCEV002" && d.Severity == DiagnosticSeverity.Error).Should().Be(2);
    }

    [Fact]
    public void ReportsElcev003WhenClientEventsPackageIsNotReferenced() {
        const string source = Preamble +
                              """

                              namespace Sample.Invoicing {
                                  [AppModule("Invoicing")]
                                  public static partial class InvoicingModule { }

                                  public sealed record InvoiceChanged : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }
                              }
                              """;

        var diagnostics = RunForDiagnostics(source, true);

        diagnostics.Any(d => d.Id == "ELCEV003" && d.Severity == DiagnosticSeverity.Warning).Should().BeTrue();
    }

    [Fact]
    public void IrrelevantEditReusesClientEvents() {
        const string source = Preamble +
                              """

                              namespace Sample.Invoicing {
                                  [AppModule("Invoicing")]
                                  public static partial class InvoicingModule { }

                                  public sealed record InvoiceChanged : IClientEvent {
                                      public required Guid Id { get; init; }
                                  }
                              }
                              """;

        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ClientEventRegistrationGenerator(), source, "ClientEventContracts", "ClientEventContractsCombined");
    }

    private static GeneratorDriverRunResult Generate(string source) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ClientEventGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            CreateMetadataReferences(false),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // The ConfigureDefaultServices skeleton (ModuleDefaultServicesGenerator) declares the partial hooks this
        // generator's filler implements, so both run together.
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new[] {
                new ClientEventRegistrationGenerator().AsSourceGenerator(),
                new ModuleDefaultServicesGenerator().AsSourceGenerator(),
                new PermissionCatalogGenerator().AsSourceGenerator()
            },
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);

        output.GetDiagnostics(ct)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        return driver.GetRunResult();
    }

    private static IReadOnlyList<Diagnostic> RunForDiagnostics(string source, bool excludeClientEventsPackage = false) {
        var ct = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "ClientEventGeneratorDiagnostics",
            [
                CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview),
                    cancellationToken: ct)
            ],
            CreateMetadataReferences(excludeClientEventsPackage),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new ClientEventRegistrationGenerator());
        return driver.RunGenerators(compilation, ct).GetRunResult().Diagnostics;
    }

    private static string GetGenerated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences(bool excludeClientEventsPackage) {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();
        return trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Where(path => !excludeClientEventsPackage ||
                           !Path.GetFileName(path).StartsWith("Elarion.ClientEvents", StringComparison.Ordinal))
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
