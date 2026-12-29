using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The module model of ADR-0140 as the generators build it: membership by namespace inside an assembly or by
/// <c>[assembly: ModulePart]</c> / <c>[assembly: ModuleContracts]</c> across assemblies, dependencies derived from
/// injected types, the order and start check the host bootstrapper emits from them, and the switchable modules the
/// host names. Each referenced assembly is compiled to an image with the generators its own build runs.
/// </summary>
public sealed partial class ModuleModelGeneratorTests {
    private const string PricingContract =
        """
        [assembly: Elarion.Abstractions.Modules.ModuleContracts("Pricing")]

        namespace Acme.Pricing.Contract {
            public interface IPriceList { decimal PriceOf(string sku); }
        }
        """;

    private const string PricingModule =
        """

        namespace Acme.Pricing {
            [Elarion.Abstractions.Modules.AppModule("Pricing")]
            public static partial class PricingModule {
                public static void ConfigureServices(
                    Microsoft.Extensions.DependencyInjection.IServiceCollection services,
                    Microsoft.Extensions.Configuration.IConfiguration configuration) { }
            }

            [Elarion.Abstractions.Service(typeof(Acme.Pricing.Contract.IPriceList))]
            internal sealed class PriceList : Acme.Pricing.Contract.IPriceList {
                public decimal PriceOf(string sku) => 1m;
            }
        }
        """;

    // A module whose name sorts before Pricing but which injects Pricing's contract, so it must start after Pricing.
    private const string InvoicingModule =
        """

        namespace Acme.Invoicing {
            [Elarion.Abstractions.Modules.AppModule("Invoicing")]
            public static partial class InvoicingModule { }

            [Elarion.Abstractions.Service]
            internal sealed class InvoiceTotals(Acme.Pricing.Contract.IPriceList prices) {
                public decimal Total(string sku) => prices.PriceOf(sku);
            }
        }
        """;

    private const string PricingExcelPart =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;

        [assembly: Elarion.Abstractions.Modules.ModulePart("Pricing")]

        namespace Acme.Pricing.Excel {
            [Service]
            internal sealed class PriceSheet(Acme.Tax.Contract.ITaxRates rates) {
                public decimal Rate => rates.Standard;
            }

            [Operation("pricing.export")]
            public sealed class ExportPrices : IHandler<ExportPrices.Query, Result<ExportPrices.Response>> {
                public sealed record Query;
                public sealed record Response(string Url);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response("u"));
            }
        }
        """;

    private const string TaxContract =
        """
        [assembly: Elarion.Abstractions.Modules.ModuleContracts("Tax")]

        namespace Acme.Tax.Contract {
            public interface ITaxRates { decimal Standard { get; } }
        }
        """;

    private const string TaxModule =
        """
        namespace Acme.Tax {
            [Elarion.Abstractions.Modules.AppModule("Tax")]
            public static partial class TaxModule { }
        }
        """;

    private static string Host(params string[] switchable) {
        var attribute = switchable.Length == 0
            ? string.Empty
            : "[assembly: Elarion.Abstractions.Modules.SwitchableModules("
              + string.Join(", ", switchable.Select(static name => "\"" + name + "\"")) + ")]";
        return $$"""
                 using Elarion.AspNetCore;

                 {{attribute}}
                 """;
    }

    [Fact]
    public void ADependencyThroughAContractAssembly_OrdersTheModulesAndReachesTheStartCheck() {
        var contract = Image(PricingContract, "Acme.Pricing.Contract");
        var pricing = Image(PricingModule, "Acme.Pricing", contract);
        var invoicing = Image(InvoicingModule, "Acme.Invoicing", contract);

        var run = RunBootstrapper(Host("Invoicing", "Pricing"), contract, pricing, invoicing);

        run.Diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        run.Source.Should().Contain("return new string[] { \"Pricing\", \"Invoicing\" };");
        run.Source.Should().Contain(
            "new global::Elarion.Modules.ModuleSwitch { Name = \"Invoicing\", IsSwitchable = true, DependsOn = new string[] { \"Pricing\" } },");
        run.Source.Should().Contain("new global::Elarion.Modules.ModuleSwitch { Name = \"Pricing\", IsSwitchable = true },");
        run.Source.IndexOf("global::Acme.Pricing.PricingModule.ConfigureServices", StringComparison.Ordinal)
            .Should().BeLessThan(run.Source.IndexOf(
                "global::Acme.Invoicing.InvoicingModuleElarionModuleServices.ConfigureDefaultServices",
                StringComparison.Ordinal));
        run.AssertCompiles();
    }

    // An event nobody consumes is stored too, so the module describes the events of its contract assembly, and only its own.
    [Fact]
    public void Spec0127_FR014_TheEventsOfItsContractAssembly_AreInTheModulesJsonMetadata() {
        var contract = Image(
            PricingContract + """

                              namespace Acme.Pricing.Contract {
                                  public sealed record PriceChanged(string Sku) : Elarion.Abstractions.Messaging.IIntegrationEvent;
                              }
                              """, "Acme.Pricing.Contract");

        GeneratedSources(PricingModule, "Acme.Pricing", contract)
            .Should().Contain(source => source.Contains("PricingModuleElarionJsonMetadata", StringComparison.Ordinal)
                                        && source.Contains("global::Acme.Pricing.Contract.PriceChanged", StringComparison.Ordinal));
        GeneratedSources(InvoicingModule, "Acme.Invoicing", contract)
            .Should().NotContain(source => source.Contains("PriceChanged", StringComparison.Ordinal));
    }

    // ADR-0143: a module that declares its schema gets a migration stream, which the bootstrapper registers outside the
    // module's switch, scoped to the module's assembly under its namespace and to each of its parts.
    [Fact]
    public void AModuleThatDeclaresItsSchema_GetsAMigrationStream_RegisteredWhetherOrNotItIsSwitchedOff() {
        var contract = Image(PricingContract, "Acme.Pricing.Contract");
        var taxContract = Image(TaxContract, "Acme.Tax.Contract");
        var tax = Image(TaxModule, "Acme.Tax", taxContract);
        var pricing = Image(
            PricingModule.Replace("[Elarion.Abstractions.Modules.AppModule(\"Pricing\")]",
                "[Elarion.Abstractions.Modules.AppModule(\"Pricing\", Schema = \"pricing\")]", StringComparison.Ordinal),
            "Acme.Pricing", contract);
        var excel = Image(PricingExcelPart, "Acme.Pricing.Excel", taxContract);
        var invoicing = Image(
            InvoicingModule.Replace("[Elarion.Abstractions.Modules.AppModule(\"Invoicing\")]",
                "[Elarion.Abstractions.Modules.AppModule(\"Invoicing\", Schema = \"invoicing\")]",
                StringComparison.Ordinal),
            "Acme.Invoicing", contract);

        var run = RunBootstrapper(Host("Invoicing", "Pricing"), contract, taxContract, tax, pricing, excel, invoicing);

        run.Diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        var addElarion = Slice(run.Source, "internal static void Compose(");
        addElarion.Should().Contain(
            """
                    global::Microsoft.Extensions.DependencyInjection.MigrationServiceCollectionExtensions.AddElarionMigrationStream(services, new global::Elarion.Migrations.MigrationStream
                        {
                            Name = "Pricing",
                            Schema = "pricing",
                            Scopes = new global::Elarion.Migrations.MigrationStreamScope[]
                            {
                                new global::Elarion.Migrations.MigrationStreamScope(typeof(global::Acme.Pricing.PricingModule).Assembly, "Acme.Pricing"),
                                new global::Elarion.Migrations.MigrationStreamScope(typeof(global::Acme.Pricing.Excel.PricingModulePartElarionModuleServices).Assembly, null),
                            },
                        });
            """.ReplaceLineEndings("\n"));
        var streams = StreamRegistrations(addElarion);
        streams.Keys.Should().Equal("Pricing", "Invoicing");
        streams["Invoicing"].Should().Contain("Schema = \"invoicing\",")
            .And.Contain("DependsOn = new string[] { \"Pricing\" },")
            .And.Contain("typeof(global::Acme.Invoicing.InvoicingModule).Assembly, \"Acme.Invoicing\"");
        // Tax declares no schema: its migrations stay in the application's stream.
        // Outside every switch: the registrations come before the first gated module call.
        addElarion.IndexOf("AddElarionMigrationStream", StringComparison.Ordinal)
            .Should().BeLessThan(addElarion.IndexOf("if (IsModuleEnabled", StringComparison.Ordinal));
        run.AssertCompiles();
    }

    [Fact]
    public void AStreamDependsOnTheStreamsItReachesThroughModulesWithout() {
        var taxContract = Image(TaxContract, "Acme.Tax.Contract");
        var tax = Image(
            TaxModule.Replace("[Elarion.Abstractions.Modules.AppModule(\"Tax\")]",
                "[Elarion.Abstractions.Modules.AppModule(\"Tax\", Schema = \"tax\")]", StringComparison.Ordinal),
            "Acme.Tax", taxContract);
        var contract = Image(PricingContract, "Acme.Pricing.Contract");
        var pricing = Image(PricingModule, "Acme.Pricing", contract);
        var excel = Image(PricingExcelPart, "Acme.Pricing.Excel", taxContract);
        var invoicing = Image(
            InvoicingModule.Replace("[Elarion.Abstractions.Modules.AppModule(\"Invoicing\")]",
                "[Elarion.Abstractions.Modules.AppModule(\"Invoicing\", Schema = \"invoicing\")]",
                StringComparison.Ordinal),
            "Acme.Invoicing", contract);

        var run = RunBootstrapper(Host(), contract, taxContract, tax, pricing, excel, invoicing);

        // Invoicing depends on Pricing, which has no stream, through whose part it reaches Tax.
        var streams = StreamRegistrations(run.Source);
        streams.Keys.Should().Equal("Tax", "Invoicing");
        streams["Invoicing"].Should().Contain("DependsOn = new string[] { \"Tax\" },");
        streams["Tax"].Should().NotContain("DependsOn");
        run.AssertCompiles();
    }

    // ADR-0163: the bootstrapper describes what the build knows of the composition, for the composition document: every
    // composed module with its assemblies and versions, dependencies, switch, schema and ports, outside every switch.
    [Fact]
    public void TheBootstrapper_DescribesTheComposition_WithEveryModulesAssembliesAndPorts() {
        var contract = Image(
            PricingContract + """

                              namespace Acme.Pricing.Contract {
                                  [Elarion.Abstractions.Modules.RequiredPort] public interface ICurrencies;
                                  [Elarion.Abstractions.Modules.ExtensionPoint] public interface IPriceRule;
                              }
                              """,
            "Acme.Pricing.Contract");
        var taxContract = Image(TaxContract, "Acme.Tax.Contract");
        var tax = Image(TaxModule, "Acme.Tax", taxContract);
        var pricing = Image(
            "[assembly: System.Reflection.AssemblyInformationalVersion(\"1.2.3+abc\")]\n" +
            PricingModule.Replace("[Elarion.Abstractions.Modules.AppModule(\"Pricing\")]",
                "[Elarion.Abstractions.Modules.AppModule(\"Pricing\", Schema = \"pricing\")]", StringComparison.Ordinal),
            "Acme.Pricing", contract);
        var excel = Image(PricingExcelPart, "Acme.Pricing.Excel", taxContract);
        var invoicing = Image(InvoicingModule, "Acme.Invoicing", contract);

        var run = RunBootstrapper(Host("Pricing"), contract, taxContract, tax, pricing, excel, invoicing);

        var compose = Slice(run.Source, "internal static void Compose(");
        var describe = compose[compose.IndexOf("ElarionComposition.Describe(", StringComparison.Ordinal)..];
        describe.Should().Contain(
            "Application = new global::Elarion.Hosting.ElarionComposedAssembly { Name = \"Host\", Version = \"0.0.0.0\" },");
        describe.Should().Contain(
            """
                            new global::Elarion.Hosting.ElarionComposedModule
                            {
                                Name = "Pricing",
                                Assembly = new global::Elarion.Hosting.ElarionComposedAssembly { Name = "Acme.Pricing", Version = "1.2.3+abc" },
                                Contracts = new global::Elarion.Hosting.ElarionComposedAssembly { Name = "Acme.Pricing.Contract", Version = "0.0.0.0" },
                                Parts = new global::Elarion.Hosting.ElarionComposedAssembly[] { new global::Elarion.Hosting.ElarionComposedAssembly { Name = "Acme.Pricing.Excel", Version = "0.0.0.0" } },
                                DependsOn = new string[] { "Tax" },
                                IsSwitchable = true,
                                Schema = "pricing",
                                RequiredPorts = new global::System.Type[] { typeof(global::Acme.Pricing.Contract.ICurrencies) },
                                ExtensionPoints = new global::System.Type[] { typeof(global::Acme.Pricing.Contract.IPriceRule) },
                                Operations = new string[] { "pricing.export" },
                            },
            """.ReplaceLineEndings("\n"), "the operation of the module's part is the module's (ADR-0162)");
        describe.Should().Contain(
            """
                                Name = "Invoicing",
                                Assembly = new global::Elarion.Hosting.ElarionComposedAssembly { Name = "Acme.Invoicing", Version = "0.0.0.0" },
                                DependsOn = new string[] { "Pricing" },
                            },
            """.ReplaceLineEndings("\n"), "Invoicing has no contract assembly, part, switch, schema or port of its own");
        // In initialization order, and outside every switch: a switched-off module is described too.
        describe.IndexOf("Name = \"Tax\"", StringComparison.Ordinal)
            .Should().BeLessThan(describe.IndexOf("Name = \"Pricing\"", StringComparison.Ordinal));
        describe.IndexOf("Name = \"Pricing\"", StringComparison.Ordinal)
            .Should().BeLessThan(describe.IndexOf("Name = \"Invoicing\"", StringComparison.Ordinal));
        compose[..compose.IndexOf("global::Elarion.Hosting.ElarionComposition.Describe(", StringComparison.Ordinal)]
            .TrimEnd().Should().EndWith("// What the build knows of the composition, for the composition document (ADR-0163), switched off or not.");
        run.AssertCompiles();
    }

    // ADR-0209: the database a module and a part name reaches the description, which the start check reads; a module
    // reaches its store through an internal port, which the part for the database implements through InternalsVisibleTo.
    [Fact]
    public void TheModulesPartsPerDatabase_AreDescribed_AndAPartImplementsTheModulesInternalPort_WithoutAFriendList() {
        var contract = Image(PricingContract, "Acme.Pricing.Contract");
        var pricingSource = PricingModule.Replace("[Elarion.Abstractions.Modules.AppModule(\"Pricing\")]",
                "[Elarion.Abstractions.Modules.AppModule(\"Pricing\", Schema = \"pricing\")]\n"
                + "[Elarion.Abstractions.Modules.ModuleDatabasePart(Elarion.Abstractions.Hosting.ElarionDatabaseKind.Sqlite, \"Acme.Pricing.Sqlite\")]\n"
                + "[Elarion.Abstractions.Modules.ModuleDatabasePart(Elarion.Abstractions.Hosting.ElarionDatabaseKind.PostgreSql, \"Acme.Pricing.PostgreSql\")]",
                StringComparison.Ordinal) + """

                namespace Acme.Pricing {
                    [Elarion.Abstractions.Modules.RequiredPort]
                    internal interface IPriceStore { decimal Load(string sku); }
                }
                """;
        var pricing = Image(pricingSource, "Acme.Pricing", contract);
        // Compiles only because the module's generated manifest grants the part its internals.
        var store = Image(
            """
            [assembly: Elarion.Abstractions.Modules.ModulePart("Pricing")]

            namespace Acme.Pricing.Sqlite {
                [Elarion.Abstractions.Service(typeof(Acme.Pricing.IPriceStore))]
                internal sealed class SqlitePriceStore : Acme.Pricing.IPriceStore {
                    public decimal Load(string sku) => 1m;
                }
            }
            """,
            "Acme.Pricing.Sqlite", contract, pricing);

        var run = RunBootstrapper(Host(), contract, pricing, store);

        var compose = Slice(run.Source, "internal static void Compose(");
        compose.Should().Contain(
            "Parts = new global::Elarion.Hosting.ElarionComposedAssembly[] { new global::Elarion.Hosting.ElarionComposedAssembly "
            + "{ Name = \"Acme.Pricing.Sqlite\", Version = \"0.0.0.0\", Database = global::Elarion.Abstractions.Hosting.ElarionDatabaseKind.Sqlite } },");
        compose.Should().Contain(
            "DatabaseParts = new global::Elarion.Hosting.ElarionModuleDatabasePart[] { "
            + "new global::Elarion.Hosting.ElarionModuleDatabasePart { Database = global::Elarion.Abstractions.Hosting.ElarionDatabaseKind.Sqlite, Assembly = \"Acme.Pricing.Sqlite\" }, "
            + "new global::Elarion.Hosting.ElarionModuleDatabasePart { Database = global::Elarion.Abstractions.Hosting.ElarionDatabaseKind.PostgreSql, Assembly = \"Acme.Pricing.PostgreSql\" } },");
        compose.Should().NotContain("IPriceStore", "the host cannot name a module-internal port; the module declares it");
        var moduleSources = GeneratedSources(pricingSource, "Acme.Pricing", contract);
        moduleSources.Should().Contain(static source => source.Contains(
            "Module = \"Pricing\", Type = typeof(global::Acme.Pricing.IPriceStore), IsRequired = true", StringComparison.Ordinal));
        moduleSources.Should().Contain(static source => source.Contains(
            "[assembly: global::System.Runtime.CompilerServices.InternalsVisibleToAttribute(\"Acme.Pricing.Sqlite\")]", StringComparison.Ordinal));
        run.AssertCompiles();
    }

    [Fact]
    public void AStrongNamedModule_GrantsItsDatabasePartsByPublicKey() {
        var contract = Image(PricingContract, "Acme.Pricing.Contract");
        var pricingSource = PricingModule.Replace("[Elarion.Abstractions.Modules.AppModule(\"Pricing\")]",
            "[Elarion.Abstractions.Modules.AppModule(\"Pricing\")]\n"
            + "[Elarion.Abstractions.Modules.ModuleDatabasePart(Elarion.Abstractions.Hosting.ElarionDatabaseKind.Sqlite, \"Acme.Pricing.Sqlite\", PublicKey = \"0024ab\")]",
            StringComparison.Ordinal);

        GeneratedSources(pricingSource, "Acme.Pricing", contract).Should().Contain(static source => source.Contains(
            "InternalsVisibleToAttribute(\"Acme.Pricing.Sqlite, PublicKey=0024ab\")]", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[Elarion.Abstractions.Modules.AppModule(\"Pricing\", Database = Elarion.Abstractions.Hosting.ElarionDatabaseKind.PostgreSql)]\n"
                + "[Elarion.Abstractions.Modules.ModuleDatabasePart(Elarion.Abstractions.Hosting.ElarionDatabaseKind.Sqlite, \"Acme.Pricing.Sqlite\")]",
        "names the database PostgreSql and declares parts for databases")]
    [InlineData("[Elarion.Abstractions.Modules.AppModule(\"Pricing\")]\n"
                + "[Elarion.Abstractions.Modules.ModuleDatabasePart(Elarion.Abstractions.Hosting.ElarionDatabaseKind.Sqlite, \"Acme.Pricing.Sqlite\")]\n"
                + "[Elarion.Abstractions.Modules.ModuleDatabasePart(Elarion.Abstractions.Hosting.ElarionDatabaseKind.Sqlite, \"Acme.Pricing.Lite\")]",
        "declares 2 parts for Sqlite")]
    [InlineData("[Elarion.Abstractions.Modules.AppModule(\"Pricing\")]\n"
                + "[Elarion.Abstractions.Modules.ModuleDatabasePart(Elarion.Abstractions.Hosting.ElarionDatabaseKind.InMemory, \"Acme.Pricing.Memory\")]",
        "declares a part for InMemory, which runs no migrations")]
    [InlineData("[Elarion.Abstractions.Modules.AppModule(\"Pricing\")]\n"
                + "[Elarion.Abstractions.Modules.ModuleDatabasePart(Elarion.Abstractions.Hosting.ElarionDatabaseKind.Sqlite, \"Acme.Pricing.Store\")]\n"
                + "[Elarion.Abstractions.Modules.ModuleDatabasePart(Elarion.Abstractions.Hosting.ElarionDatabaseKind.PostgreSql, \"Acme.Pricing.Store\")]",
        "declares 'Acme.Pricing.Store' as its part for more than one database")]
    public void DatabasePartsThatAreNotOnePerSqlDatabase_AreABuildError(string attributes, string problem) {
        var diagnostics = ManifestDiagnostics(
            "namespace Acme.Pricing {\n" + attributes + "\npublic static class PricingModule { }\n}", "Acme.Pricing");

        var error = diagnostics.Should().ContainSingle(d => d.Id == "ELMOD031").Subject;
        error.Severity.Should().Be(DiagnosticSeverity.Error);
        error.GetMessage(CultureInfo.InvariantCulture).Should().Contain($"Module 'Pricing' {problem};");
    }

    [Fact]
    public void AModuleThatNamesNoDatabase_PublishesTheManifestEntryItPublishedBefore() {
        var contract = Image(PricingContract, "Acme.Pricing.Contract");
        var withSchema = PricingModule.Replace("[Elarion.Abstractions.Modules.AppModule(\"Pricing\")]",
            "[Elarion.Abstractions.Modules.AppModule(\"Pricing\", Schema = \"pricing\")]", StringComparison.Ordinal);
        var withDatabase = PricingModule.Replace("[Elarion.Abstractions.Modules.AppModule(\"Pricing\")]",
            "[Elarion.Abstractions.Modules.AppModule(\"Pricing\", Schema = \"pricing\", Database = Elarion.Abstractions.Hosting.ElarionDatabaseKind.Sqlite)]",
            StringComparison.Ordinal);

        var before = ModuleManifestEntry(GeneratedSources(withSchema, "Acme.Pricing", contract));
        var after = ModuleManifestEntry(GeneratedSources(withDatabase, "Acme.Pricing", contract));

        before.Should().EndWith("7:pricing\")]", "the schema stays the entry's last field without a database");
        after.Should().Be(before[..^3] + "6:Sqlite\")]", "the database is a field appended after the schema");
    }

    private static string ModuleManifestEntry(IReadOnlyList<string> sources) {
        return sources.SelectMany(static s => s.Split('\n'))
            .Single(static line => line.Contains("Elarion.Manifest.Module.v3", StringComparison.Ordinal))
            .Trim();
    }

    [Fact]
    public void WithoutASchema_NoModuleGetsAMigrationStream() {
        var contract = Image(PricingContract, "Acme.Pricing.Contract");
        var pricing = Image(PricingModule, "Acme.Pricing", contract);

        var run = RunBootstrapper(Host(), contract, pricing);

        run.Source.Should().NotContain("AddElarionMigrationStream");
        run.AssertCompiles();
    }

    // The emitted stream registrations by name, in emission order.
    private static OrderedDictionary<string, string> StreamRegistrations(string source) {
        const string marker = "AddElarionMigrationStream(services, ";
        var result = new OrderedDictionary<string, string>(StringComparer.Ordinal);
        var at = source.IndexOf(marker, StringComparison.Ordinal);
        while (at >= 0) {
            var end = source.IndexOf("});", at, StringComparison.Ordinal);
            var block = source[at..end];
            var nameStart = block.IndexOf("Name = \"", StringComparison.Ordinal) + "Name = \"".Length;
            result.Add(block[nameStart..block.IndexOf('"', nameStart)], block);
            at = source.IndexOf(marker, end, StringComparison.Ordinal);
        }

        return result;
    }

    [Fact]
    public void ADependencyOnAModuleTheApplicationDoesNotCompose_IsABuildError() {
        var contract = Image(PricingContract, "Acme.Pricing.Contract");
        var invoicing = Image(InvoicingModule, "Acme.Invoicing", contract);

        var run = RunBootstrapper(Host(), contract, invoicing);

        var missing = run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD012").Subject;
        missing.Severity.Should().Be(DiagnosticSeverity.Error);
        missing.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Module 'Invoicing'")
            .And.Contain("module 'Pricing'");
    }

    [Fact]
    public void ADependencyInsideOneAssembly_IsDerivedFromTheInjectedType() {
        const string modules =
            """
            namespace Sample.Users {
                [Elarion.Abstractions.Modules.AppModule("Users")]
                public static class UsersModule { }

                [Elarion.Abstractions.Modules.ModuleContract]
                public interface IUserDirectory;
            }

            namespace Sample.Documents {
                [Elarion.Abstractions.Modules.AppModule("Documents")]
                public static class DocumentsModule { }

                [Elarion.Abstractions.Modules.ModuleContract]
                public interface IDocumentStore;

                internal sealed class Renderer(Sample.Emails.IMailer mailer, Sample.Users.IUserDirectory[] users) {
                    public object State => (mailer, users);
                }
            }

            namespace Sample.Emails {
                [Elarion.Abstractions.Modules.AppModule("Emails")]
                public static class EmailsModule { }

                [Elarion.Abstractions.Modules.ModuleContract]
                public interface IMailer;

                internal sealed class Attachments(System.Lazy<Sample.Documents.IDocumentStore> store) {
                    public object State => store;
                }
            }

            namespace Sample.Archive {
                [Elarion.Abstractions.Modules.AppModule("Archive")]
                public static class ArchiveModule { }

                internal sealed class Archiver {
                    public Archiver(Sample.Emails.IMailer mailer) => Mailer = mailer;
                    public Sample.Emails.IMailer Mailer { get; }
                }
            }

            namespace Sample.Zeta {
                [Elarion.Abstractions.Modules.AppModule("Zeta")]
                public static class ZetaModule { }
            }
            """;

        var run = RunBootstrapper(Host(), Image(modules, "Sample.Modules"));

        // The cycle comes after what it depends on (Users) and before what depends on it (Archive); its members are
        // ordered by name, as is everything no dependency orders.
        run.Source.Should().Contain(
            "return new string[] { \"Users\", \"Documents\", \"Emails\", \"Archive\", \"Zeta\" };");
        var cycle = run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD009").Subject;
        cycle.Severity.Should().Be(DiagnosticSeverity.Info);
        cycle.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Documents', 'Emails'")
            .And.Contain("Documents, Emails.");
        run.Source.Should().Contain(
            "new global::Elarion.Modules.ModuleSwitch { Name = \"Documents\", DependsOn = new string[] { \"Emails\", \"Users\" } },");
        run.Diagnostics.Should().NotContain(d => d.Id == "ELMOD012");
    }

    [Fact]
    public void AModulePart_RegistersInsideItsModulesGate_AfterTheModulesDefaults() {
        var taxContract = Image(TaxContract, "Acme.Tax.Contract");
        var tax = Image(TaxModule, "Acme.Tax", taxContract);
        var contract = Image(PricingContract, "Acme.Pricing.Contract");
        var pricing = Image(PricingModule, "Acme.Pricing", contract);
        var part = Image(PricingExcelPart, "Acme.Pricing.Excel", taxContract);

        var run = RunBootstrapper(Host("Pricing"), taxContract, tax, contract, pricing, part);

        run.Diagnostics.Should().NotContain(d => d.Severity >= DiagnosticSeverity.Warning);
        var addElarion = Slice(run.Source, "internal static void Compose(");
        const string partCall =
            "global::Acme.Pricing.Excel.PricingModulePartElarionModuleServices.ConfigureDefaultServices(services);";
        addElarion.Should().Contain(
            "        if (IsModuleEnabled(configuration, \"Pricing\"))\n            " + partCall);
        var moduleDefaults = addElarion.IndexOf(
            "global::Acme.Pricing.PricingModuleElarionModuleServices.ConfigureDefaultServices", StringComparison.Ordinal);
        var partDefaults = addElarion.IndexOf(partCall, StringComparison.Ordinal);
        var configureServices = addElarion.IndexOf(
            "global::Acme.Pricing.PricingModule.ConfigureServices", StringComparison.Ordinal);
        moduleDefaults.Should().BeGreaterThan(0).And.BeLessThan(partDefaults);
        partDefaults.Should().BeLessThan(configureServices);

        // The part's handler belongs to the part's module (its namespace is not the module's), and the part's
        // injection makes the module depend on Tax.
        Slice(run.Source, "OperationDispatcher AddPricingHandlers(").Should().Contain("\"pricing.export\"");
        run.Source.Should().Contain(
            "new global::Elarion.Modules.ModuleSwitch { Name = \"Pricing\", IsSwitchable = true, DependsOn = new string[] { \"Tax\" } },");
        run.Source.Should().Contain("return new string[] { \"Tax\", \"Pricing\" };");
        run.AssertCompiles();
    }

    [Fact]
    public void AModulePart_RegistersItsServicesThroughItsOwnRegistrar() {
        var taxContract = Image(TaxContract, "Acme.Tax.Contract");
        var sources = GeneratedSources(PricingExcelPart, "Acme.Pricing.Excel", taxContract);

        // The skeleton is named after the module and published in the manifest with the part's dependencies.
        sources.Should().Contain(s => s.Contains(
            "public static partial class PricingModulePartElarionModuleServices", StringComparison.Ordinal));
        // The category generators fill the part's skeleton: its [Service] registers through the part's AddServices.
        sources.Should().Contain(s =>
            s.Contains("public static partial class PricingModulePartElarionModuleServices", StringComparison.Ordinal)
            && s.Contains("static partial void AddServices(", StringComparison.Ordinal));
        sources.Should().Contain(s =>
            s.Contains("global::Acme.Pricing.Excel.PriceSheetServiceRegistration.AddPriceSheetService(services);",
                StringComparison.Ordinal));
        sources.Should().Contain(s => s.Contains("Elarion.Manifest.ModulePart.v1", StringComparison.Ordinal));
    }

    [Fact]
    public void AModulePartOfAModuleTheApplicationDoesNotCompose_IsABuildError() {
        var taxContract = Image(TaxContract, "Acme.Tax.Contract");
        var tax = Image(TaxModule, "Acme.Tax", taxContract);
        var part = Image(PricingExcelPart, "Acme.Pricing.Excel", taxContract);

        var run = RunBootstrapper(Host(), taxContract, tax, part);

        var orphan = run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD013").Subject;
        orphan.Severity.Should().Be(DiagnosticSeverity.Error);
        orphan.GetMessage(CultureInfo.InvariantCulture).Should().Contain("module 'Pricing'");
        run.Source.Should().NotContain("PricingModulePartElarionModuleServices");
    }

    [Fact]
    public void OnlyTheModulesTheHostNames_AreSwitchable() {
        var contract = Image(PricingContract, "Acme.Pricing.Contract");
        var pricing = Image(PricingModule, "Acme.Pricing", contract);
        var invoicing = Image(InvoicingModule, "Acme.Invoicing", contract);

        var run = RunBootstrapper(Host("Invoicing", "Shipping"), contract, pricing, invoicing);

        run.Source.Should().Contain(
            "\"Invoicing\" => global::Elarion.Modules.ModuleSwitches.IsEnabled(configuration, \"Invoicing\"),");
        run.Source.Should().Contain("\"Pricing\" => true,");
        run.Source.Should().Contain("_ => false,");
        run.Source.Should().Contain("if (IsModuleEnabled(configuration, \"Invoicing\"))");
        run.Source.Should().NotContain("if (IsModuleEnabled(configuration, \"Pricing\"))");
        var unknown = run.Diagnostics.Should().ContainSingle(d => d.Id == "ELMOD014").Subject;
        unknown.Severity.Should().Be(DiagnosticSeverity.Warning);
        unknown.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Shipping'");
        run.AssertCompiles();
    }

    [Theory]
    [InlineData(
        "[assembly: Elarion.Abstractions.Modules.ModulePart(\"Pricing\")]\n[assembly: Elarion.Abstractions.Modules.ModuleContracts(\"Pricing\")]",
        "")]
    [InlineData(
        "[assembly: Elarion.Abstractions.Modules.ModulePart(\"Pricing\")]",
        "namespace Acme.Pricing { [Elarion.Abstractions.Modules.AppModule(\"Pricing\")] public static class PricingModule { } }")]
    [InlineData(
        "[assembly: Elarion.Abstractions.Modules.ModuleContracts(\"Pricing\")]",
        "namespace Acme.Pricing { [Elarion.Abstractions.Modules.AppModule(\"Pricing\")] public static class PricingModule { } }")]
    public void AnAssemblyWithMoreThanOneModuleRole_IsABuildError(string attributes, string module) {
        var diagnostics = ManifestDiagnostics(attributes + "\n" + module, "Acme.Pricing");

        diagnostics.Should().ContainSingle(d => d.Id == "ELMOD015")
            .Which.Severity.Should().Be(DiagnosticSeverity.Error);
    }

    [Fact]
    public void TheModuleModelPipelines_AreCachedAcrossAnIrrelevantEdit() {
        const string source =
            """
            [assembly: Elarion.Abstractions.Modules.SwitchableModules("Orders")]

            namespace Sample.Billing {
                [Elarion.Abstractions.Modules.AppModule("Billing")]
                public static class BillingModule { }

                [Elarion.Abstractions.Modules.ModuleContract]
                public interface IBillingApi;
            }

            namespace Sample.Orders {
                [Elarion.Abstractions.Modules.AppModule("Orders")]
                public static class OrdersModule { }

                internal sealed class Checkout(Sample.Billing.IBillingApi billing) {
                    public object Billing => billing;
                }
            }
            """;

        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new AppModuleDiscoveryGenerator(), source, "ModuleDependencies", "BootstrapperModuleModel");
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ElarionManifestGenerator(), source, "ModuleDependencies", "ManifestModuleModel");
    }

    // --- helpers ---

    private sealed record BootstrapperRun(
        string Source,
        IReadOnlyList<Diagnostic> Diagnostics,
        Compilation Output) {
        public void AssertCompiles() {
            Output.GetDiagnostics(TestContext.Current.CancellationToken)
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Should().BeEmpty();
        }
    }

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    // The generators an Elarion assembly's own build runs: the manifest, the module-services skeleton and the
    // category generators that fill it.
    private static IIncrementalGenerator[] AssemblyGenerators() {
        return [
            new ElarionManifestGenerator(),
            new PortManifestGenerator(),
            new ModuleDefaultServicesGenerator(),
            new ModuleServiceRegistrationGenerator(),
            new HandlerRegistrationGenerator()
        ];
    }

    private static Compilation BuildAssembly(string source, string assemblyName, MetadataReference[] references,
        out IReadOnlyList<Diagnostic> diagnostics) {
        Compilation compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, ParseOptions)],
            CreateMetadataReferences().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            AssemblyGenerators().Select(static generator => generator.AsSourceGenerator()),
            parseOptions: ParseOptions);
        driver.RunGeneratorsAndUpdateCompilation(
            compilation, out compilation, out var generatorDiagnostics, TestContext.Current.CancellationToken);
        diagnostics = generatorDiagnostics;
        return compilation;
    }

    private static MetadataReference Image(string source, string assemblyName, params MetadataReference[] references) {
        var compilation = BuildAssembly(source, assemblyName, references, out var diagnostics);
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        using var stream = new MemoryStream();
        compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success.Should().BeTrue();
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static IReadOnlyList<string> GeneratedSources(
        string source, string assemblyName, params MetadataReference[] references) {
        var compilation = BuildAssembly(source, assemblyName, references, out _);
        return compilation.SyntaxTrees.Skip(1)
            .Select(tree => tree.GetText(TestContext.Current.CancellationToken).ToString())
            .ToArray();
    }

    private static IReadOnlyList<Diagnostic> ManifestDiagnostics(string source, string assemblyName) {
        BuildAssembly(source, assemblyName, [], out var diagnostics);
        return diagnostics;
    }

    private static BootstrapperRun RunBootstrapper(string hostSource, params MetadataReference[] references) {
        var hostCompilation = CSharpCompilation.Create(
            "Host",
            [CSharpSyntaxTree.ParseText(hostSource, ParseOptions)],
            CreateMetadataReferences().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new AppModuleDiscoveryGenerator().AsSourceGenerator(),
                new ModuleServiceRegistrationGenerator().AsSourceGenerator(),
                new ModuleDefaultServicesGenerator().AsSourceGenerator()
            ],
            parseOptions: ParseOptions,
            optionsProvider: RootNamespaceOptions.Host);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            hostCompilation, out var output, out _, TestContext.Current.CancellationToken);

        var result = driver.GetRunResult();
        var source = result.GeneratedTrees
            .Single(tree => tree.FilePath.EndsWith("ElarionBootstrapper.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
        return new BootstrapperRun(source, result.Diagnostics, output);
    }

    private static string Slice(string source, string signatureMarker) {
        var start = source.IndexOf(signatureMarker, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, "the emitted source should contain {0}", signatureMarker);
        var braceStart = source.IndexOf('{', start);
        var depth = 0;
        for (var i = braceStart; i < source.Length; i++)
            if (source[i] == '{') {
                depth++;
            }
            else if (source[i] == '}' && --depth == 0) {
                return source.Substring(braceStart, i - braceStart + 1);
            }

        return source[braceStart..];
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();

        // The hosts these tests compose see only the modules they declare (ADR-0207).
        return SharedMetadataReferences.WithoutPackagedModules(trustedPlatformAssemblies!.Split(Path.PathSeparator))
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
