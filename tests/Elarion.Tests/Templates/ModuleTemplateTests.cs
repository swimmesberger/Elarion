using System.Diagnostics;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Templates;

/// <summary>
/// The <c>elarion-module</c> template (ADR-0163, spec 0035; its UI package's client, ADR-0202, spec 0051): instantiated
/// from the repository's template folder with
/// <c>dotnet new</c> in a hive of its own, it creates a packaged module named after the last segment of the name. That
/// the module it creates builds against the packed Elarion packages and passes its install test needs those packages
/// and a container runtime: the CI's <c>module-template</c> job packs, instantiates, builds and tests it.
/// </summary>
public sealed class ModuleTemplateTests : IDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _directory = Directory.CreateTempSubdirectory("elarion-template-").FullName;

    // What the template replaces: none of it may remain in what it creates.
    private static readonly string[] Tokens = ["Acme", "TemplateModule", "templateModule", "template_module",
        "template-module", "suite-scope", "0.0.0-elarion", "#if", "#endif"];

    public void Dispose() {
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task TheTemplate_CreatesTheContract_TheModuleWithItsSchema_AndItsReferenceHost() {
        var module = await CreateAsync("Contoso.TimeTracking", "--elarion-version", "9.9.9");

        Files(module).Should().BeEquivalentTo(
            "Contoso.TimeTracking.slnx",
            "README.md",
            "global.json",
            "src/Contoso.TimeTracking.Contract/Contoso.TimeTracking.Contract.csproj",
            "src/Contoso.TimeTracking.Contract/ContractAssembly.cs",
            "src/Contoso.TimeTracking.Contract/Items.cs",
            "src/Contoso.TimeTracking/Contoso.TimeTracking.csproj",
            "src/Contoso.TimeTracking/Migrations/V1__create_items.sql",
            "src/Contoso.TimeTracking/TimeTrackingModule.cs",
            "tests/Contoso.TimeTracking.Tests/Contoso.TimeTracking.Tests.csproj",
            "tests/Contoso.TimeTracking.Tests/InstallTests.cs",
            "tests/Contoso.TimeTracking.Tests/MissingPortTests.cs",
            "tests/Contoso.TimeTracking.Tests/ReferenceHost.cs",
            "tests/Contoso.TimeTracking.Tests/RequirementsTests.cs");

        // The contract assembly: the module's export, on Elarion.Abstractions alone.
        var contract = Read(module, "src/Contoso.TimeTracking.Contract/Contoso.TimeTracking.Contract.csproj");
        contract.Should().Contain("<PackageReference Include=\"Elarion.Abstractions\" Version=\"9.9.9\" />");
        contract.Should().NotContain("ProjectReference").And.NotContain("Include=\"Elarion\"");
        Read(module, "src/Contoso.TimeTracking.Contract/ContractAssembly.cs")
            .Should().Contain("[assembly: ModuleContracts(\"TimeTracking\")]");
        Read(module, "src/Contoso.TimeTracking.Contract/Items.cs")
            .Should().Contain("namespace Contoso.TimeTracking.Contract;")
            .And.Contain("[RequiredPort]").And.Contain("[ExtensionPoint]");

        // The implementation: its schema, its migration stream written for PostgreSQL (ADR-0209), its operations.
        var implementation = Read(module, "src/Contoso.TimeTracking/TimeTrackingModule.cs");
        implementation.Should().Contain("[AppModule(\"TimeTracking\", Schema = \"time_tracking\", Database = ElarionDatabaseKind.PostgreSql)]")
            .And.Contain("public static partial class TimeTrackingModule;")
            .And.Contain("[SqlRecord(\"time_tracking.items\")]")
            .And.Contain("[Operation(\"timeTracking.addItem\")]")
            .And.Contain("[HttpEndpoint(\"time-tracking/items\")]");
        Read(module, "src/Contoso.TimeTracking/Contoso.TimeTracking.csproj")
            .Should().Contain("<EmbeddedResource Include=\"Migrations/**/*.sql\" />")
            .And.Contain("<ProjectReference Include=\"..\\Contoso.TimeTracking.Contract\\Contoso.TimeTracking.Contract.csproj\" />")
            .And.Contain("<PackageReference Include=\"Elarion.Sql\" Version=\"9.9.9\" />");
        Read(module, "src/Contoso.TimeTracking/Migrations/V1__create_items.sql")
            .Should().Contain("CREATE TABLE time_tracking.items");

        // The reference host: the module alone, with the bootstrapper, and the two tests of the install test.
        Read(module, "tests/Contoso.TimeTracking.Tests/Contoso.TimeTracking.Tests.csproj")
            .Should().Contain("<ElarionBootstrapper>true</ElarionBootstrapper>")
            .And.Contain("<PackageReference Include=\"Elarion.Testing.PostgreSql\" Version=\"9.9.9\" />");
        Read(module, "tests/Contoso.TimeTracking.Tests/MissingPortTests.cs")
            .Should().Contain("Module TimeTracking requires IOwnerDirectory, and no implementation is registered.");

        // The reference host is a web host served in memory; the install test calls the module's routes (spec 0055).
        Read(module, "tests/Contoso.TimeTracking.Tests/Contoso.TimeTracking.Tests.csproj")
            .Should().Contain("<PackageReference Include=\"Elarion.Testing.AspNetCore\" Version=\"9.9.9\" />")
            .And.NotContain("Microsoft.Extensions.Hosting");
        Read(module, "tests/Contoso.TimeTracking.Tests/ReferenceHost.cs")
            .Should().Contain(": ElarionWebTestFixture(PostgreSqlTestServer.Default)")
            .And.Contain("WebApplication.CreateEmptyBuilder(").And.Contain("builder.WebHost.UseTestServer();")
            .And.Contain(".UseModuleRoles(roles => roles.RunAs = \"TimeTracking\")",
                "the module's tests run under its own role, which the template names after the module (spec 0089, FR-025)");
        Read(module, "tests/Contoso.TimeTracking.Tests/InstallTests.cs")
            .Should().Contain("host.CreateClient(ReferenceHost.Admin)")
            .And.Contain("PostAsJsonAsync(\"/time-tracking/items\"")
            .And.Contain("GetFromJsonAsync<ItemList>(\"/time-tracking/items/ada\"")
            .And.Contain("HttpStatusCode.Unauthorized");

        // The README lists what a host gives the module, in the block the requirements test writes (spec 0055).
        Read(module, "tests/Contoso.TimeTracking.Tests/RequirementsTests.cs")
            .Should().Contain("ElarionHostRequirements.Of(ReferenceHost.Compose(\"Host=unused\").Services, \"TimeTracking\")");
        Read(module, "README.md").Should().Contain(
            "<!-- elarion:host-requirements -->\n- **IOwnerDirectory** (required port): register exactly one implementation.\n"
            + "- **ElarionDatabase** (written for PostgreSQL): compose it into a host on PostgreSQL.\n<!-- /elarion:host-requirements -->");

        foreach (var file in Files(module))
            Read(module, file).Should().NotContainAny(Tokens, "the template replaces its tokens in {0}", file);
    }

    [Fact]
    public async Task WithUi_TheTemplate_AddsTheModulesUiPackage() {
        var module = await CreateAsync("Contoso.TimeTracking", "--ui", "--elarion-version", "9.9.9");

        Files(module).Should().Contain(["web/package.json", "web/tsconfig.json", "web/src/index.ts", "web/src/routes.tsx",
            "tests/Contoso.TimeTracking.Tests/SchemaTests.cs"]);
        // Nothing generated ships: the schema test writes the schema, the UI package's build the client (spec 0051).
        Files(module).Should().NotContain(static file => file == "web/rpc-schema.json" || file.StartsWith("web/src/generated/", StringComparison.Ordinal));
        // The marker by which an application's Vite plugin finds the package (ADR-0165).
        Read(module, "web/package.json").Should().Contain("\"name\": \"@contoso/time-tracking\"")
            .And.Contain("\"elarion\": {").And.Contain("\"module\": \"TimeTracking\"")
            // The client is generated from the module's schema before every build and type check (spec 0051).
            .And.Contain("\"gen:rpc\": \"elarion-client-generator --schema rpc-schema.json --out src/generated")
            .And.Contain("\"build\": \"npm run gen:rpc && tsc -p tsconfig.json\"")
            .And.Contain("\"typecheck\": \"npm run gen:rpc && tsc --noEmit -p tsconfig.json\"")
            .And.Contain("\"@swimmesberger/elarion-client-generator\": \"^9.9.9\"")
            .And.Contain("\"zod\": \">=4\"");
        // The kit is bound to the generated vocabulary; no capability name is written by hand.
        Read(module, "web/src/index.ts").Should().Contain("createContributionKit<ModuleVocabulary>()")
            .And.Contain("from \"./generated/vocabulary.js\"")
            .And.Contain("when: { module: Modules.TimeTracking }")
            .And.NotContain("\"timeTracking.addItem\"").And.NotContain("name: \"TimeTracking\"")
            .And.Contain("export const manifest")
            .And.Contain("export { routes } from \"./routes.js\"")
            // The whole vocabulary, so a UI package that depends on this one merges it (spec 0062, FR-014).
            .And.Contain("export * from \"./generated/vocabulary.js\"")
            .And.Contain("navigation to \"~/\"");
        Read(module, "tests/Contoso.TimeTracking.Tests/Contoso.TimeTracking.Tests.csproj")
            .Should().Contain("<PackageReference Include=\"Elarion.Schema\" Version=\"9.9.9\" />");
        Read(module, "tests/Contoso.TimeTracking.Tests/SchemaTests.cs")
            .Should().Contain("Module = \"TimeTracking\"")
            .And.Contain("HttpEndpoints = HttpEndpointContracts.Read(host)")
            .And.MatchRegex(@"host\.UseElarion\(\);\s+host\.MapElarion\(\);", "mapping refuses a host without the middleware")
            .And.Contain("\"rpc-schema.json\"");
        Read(module, "web/src/routes.tsx")
            .Should().Contain("export function routes<TParent extends AnyRoute, const TPath extends string = \"time-tracking\">")
            .And.Contain("routes satisfies RouteFactory")
            // The top route carries the module's name, so the application's navigation follows the mount (spec 0050,
            // FR-012); named through the generated vocabulary (spec 0051, FR-006).
            .And.Contain("staticData: { elarion: { module: Modules.TimeTracking } }")
            .And.Contain("from \"./generated/vocabulary.js\"");
        Read(module, "README.md").Should().Contain("| `web` |").And.Contain("## The UI package's client").And.Contain("## Packing");
        // The module's package carries its UI package (spec 0063, FR-001).
        Read(module, "src/Contoso.TimeTracking/Contoso.TimeTracking.csproj")
            .Should().Contain("<Sdk Name=\"Microsoft.NET.Sdk.StaticWebAssets\" />")
            .And.Contain("<ElarionUiPackage Include=\"../../web/package.json\" />");
        foreach (var file in Files(module))
            Read(module, file).Should().NotContainAny(Tokens, "the template replaces its tokens in {0}", file);
    }

    [Fact]
    public async Task WithoutUi_TheTemplate_AddsNoUiPackage() {
        var module = await CreateAsync("Inventory");

        Files(module).Should().NotContain(static file => file.StartsWith("web/", StringComparison.Ordinal))
            .And.NotContain("tests/Inventory.Tests/SchemaTests.cs");
        Read(module, "README.md").Should().NotContain("| `web` |").And.NotContain("rpc-schema.json");
        Read(module, "tests/Inventory.Tests/Inventory.Tests.csproj").Should().NotContain("Elarion.Schema");
        Read(module, "src/Inventory/Inventory.csproj").Should().NotContain("StaticWebAssets").And.NotContain("ElarionUiPackage");
        Read(module, "src/Inventory/InventoryModule.cs")
            .Should().Contain("[AppModule(\"Inventory\", Schema = \"inventory\", Database = ElarionDatabaseKind.PostgreSql)]");
    }

    private async Task<string> CreateAsync(string name, params string[] options) {
        var hive = Path.Combine(_directory, "hive");
        var output = Path.Combine(_directory, name);
        await DotnetAsync("new", "install", TemplatePath(), "--debug:custom-hive", hive);
        await DotnetAsync(["new", "elarion-module", "--name", name, "--output", output, "--debug:custom-hive", hive, .. options]);
        return output;
    }

    private async Task DotnetAsync(params string[] arguments) {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } hostPath ? hostPath : "dotnet";
        var startInfo = new ProcessStartInfo(dotnet) {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = _directory
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";

        using var process = Process.Start(startInfo)!;
        var standardOutput = process.StandardOutput.ReadToEndAsync(Ct);
        var standardError = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        process.ExitCode.Should().Be(0, "dotnet {0} wrote:\n{1}{2}", string.Join(' ', arguments),
            await standardOutput, await standardError);
    }

    private static List<string> Files(string module) {
        return Directory.EnumerateFiles(module, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(module, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static string Read(string module, string file) {
        return File.ReadAllText(Path.Combine(module, file));
    }

    private static string TemplatePath() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Elarion.slnx")))
                return Path.Combine(directory.FullName, "src", "Elarion.Templates", "content", "elarion-module");
        }

        throw new InvalidOperationException("Could not find the repository root.");
    }
}
