using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.Templates;

/// <summary>
/// The <c>elarion-ui-package</c> template (ADR-0214, spec 0062, FR-013): instantiated from the repository's template
/// folder with <c>dotnet new</c> in a hive of its own, inside a module's folder, it creates that application module's UI
/// package. That the package it creates type-checks needs its client generated from a module schema and the npm
/// packages installed, which this test does not have.
/// </summary>
public sealed class UiPackageTemplateTests : IDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _directory = Directory.CreateTempSubdirectory("elarion-ui-template-").FullName;

    // What the template replaces: none of it may remain in what it creates.
    private static readonly string[] Tokens = ["TemplateModule", "templateModule", "template-module", "suite-scope",
        "0.0.0-elarion"];

    public void Dispose() {
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task TheTemplate_CreatesTheModulesUiPackage() {
        var package = await CreateAsync("TimeSheets", "Modules/TimeSheets/web", "--scope", "acme", "--elarion-version", "9.9.9");

        Files(package).Should().BeEquivalentTo(
            ".gitignore",
            "package.json",
            "tsconfig.json",
            "src/TimeSheetsPage.tsx",
            "src/client.ts",
            "src/index.ts",
            "src/kit.ts",
            "src/labels.ts",
            "src/routes.tsx");

        // The marker names the module, so the host's schema export writes its schema into the folder (FR-001) and the
        // application's Vite plugin finds it; the entry is the sources, which the application's bundler compiles.
        using (var manifest = JsonDocument.Parse(Read(package, "package.json"))) {
            var root = manifest.RootElement;
            root.GetProperty("name").GetString().Should().Be("@acme/time-sheets");
            root.GetProperty("private").GetBoolean().Should().BeTrue();
            root.GetProperty("type").GetString().Should().Be("module");
            root.GetProperty("elarion").GetProperty("module").GetString().Should().Be("TimeSheets");
            root.GetProperty("exports").GetProperty(".").GetString().Should().Be("./src/index.ts");
            var scripts = root.GetProperty("scripts");
            scripts.GetProperty("gen:rpc").GetString().Should().Be(
                "elarion-client-generator --schema rpc-schema.json --out src/generated --source-label \"TimeSheets module (rpc-schema.json)\"");
            scripts.GetProperty("build").GetString().Should().Be("npm run gen:rpc && tsc -b");
            scripts.GetProperty("typecheck").GetString().Should().Be("tsc -b");
            root.GetProperty("peerDependencies").EnumerateObject().Select(static d => d.Name).Should().BeEquivalentTo(
                "@swimmesberger/elarion-contributions", "@swimmesberger/elarion-ui", "@swimmesberger/elarion-ui-headless",
                "@tanstack/react-query", "@tanstack/react-router", "react", "zod");
            root.GetProperty("peerDependencies").GetProperty("@swimmesberger/elarion-ui-headless").GetString().Should().Be("^9.9.9");
            root.GetProperty("devDependencies").GetProperty("@swimmesberger/elarion-client-generator").GetString().Should().Be("^9.9.9");
        }

        // A referenced project of the application: composite, declarations only, and bundler resolution, never NodeNext
        // (ADR-0214, decision 3).
        var tsconfig = Read(package, "tsconfig.json");
        tsconfig.Should().Contain("\"moduleResolution\": \"bundler\"").And.Contain("\"module\": \"preserve\"")
            .And.Contain("\"composite\": true").And.Contain("\"emitDeclarationOnly\": true")
            .And.Contain("\"verbatimModuleSyntax\": true").And.Contain("\"include\": [\"src\"]")
            .And.NotContain("\"moduleResolution\": \"NodeNext\"");
        Read(package, ".gitignore").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Should().BeEquivalentTo("node_modules", "src/generated", ".tsbuild");

        // Its own client, over the shell's transport.
        Read(package, "src/client.ts").Should().Contain("export function useTimeSheetsClient(): ElarionClient<RpcMethods>")
            .And.Contain("const {transport} = useShell()")
            .And.Contain("createRpcClient({url: transport.rpcUrl, headers: transport.headers, fetch: transport.fetch})")
            .And.Contain("}, [transport])")
            // A new module's schema declares no limit, so the generator writes no rpcLimits to import.
            .And.NotContain("import {rpcLimits");
        Read(package, "src/kit.ts").Should()
            .Contain("export const {defineModule, defineExtensionPoint, contribute} = createContributionKit<ModuleVocabulary>()")
            .And.Contain("export const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()")
            .And.Contain("MergeVocabularies<[ModuleVocabulary, OtherVocabulary]>");
        Read(package, "src/labels.ts").Should().Contain("\"timeSheets.nav\": \"TimeSheets\"");
        // The route factory guards its top route with the factory guard (FR-007) and carries the module's name.
        Read(package, "src/routes.tsx").Should()
            .Contain("export function routes<TParent extends AnyRoute, const TPath extends string = \"time-sheets\">")
            .And.Contain("staticData: {elarion: {module: Modules.TimeSheets}}")
            .And.Contain("beforeLoad: redirectUnless({module: Modules.TimeSheets}, \"/\")")
            .And.Contain("import(\"./TimeSheetsPage.js\")")
            .And.Contain("routes satisfies RouteFactory");
        Read(package, "src/TimeSheetsPage.tsx").Should().Contain("export function TimeSheetsPage()");
        // The entry exports the manifest, routes, labels and vocabulary, never the client.
        Read(package, "src/index.ts").Should()
            .Contain("export {routes} from \"./routes.js\"")
            .And.Contain("export {labels} from \"./labels.js\"")
            .And.Contain("export * from \"./generated/vocabulary.js\"")
            .And.Contain("name: Modules.TimeSheets,")
            .And.Contain("when: {module: Modules.TimeSheets}")
            .And.Contain("contribute(shellNavigation, [")
            .And.Contain("{id: \"time-sheets\", label: \"timeSheets.nav\", to: \"~/\", order: 100}")
            .And.NotContain("./client.js");

        foreach (var file in Files(package))
            Read(package, file).Should().NotContainAny(Tokens, "the template replaces its tokens in {0}", file);
    }

    [Fact]
    public async Task TheTemplate_ScopesThePackageUnderAppByDefault() {
        var package = await CreateAsync("Invoicing", "web");

        Read(package, "package.json").Should().Contain("\"name\": \"@app/invoicing\"")
            .And.Contain("\"module\": \"Invoicing\"");
    }

    private async Task<string> CreateAsync(string name, string output, params string[] options) {
        var hive = Path.Combine(_directory, "hive");
        var path = Path.Combine(_directory, output);
        await DotnetAsync("new", "install", TemplatePath(), "--debug:custom-hive", hive);
        await DotnetAsync(["new", "elarion-ui-package", "--name", name, "--output", path, "--debug:custom-hive", hive, .. options]);
        return path;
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

    private static List<string> Files(string package) {
        return Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(package, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static string Read(string package, string file) {
        return File.ReadAllText(Path.Combine(package, file));
    }

    private static string TemplatePath() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Elarion.slnx")))
                return Path.Combine(directory.FullName, "src", "Elarion.Templates", "content", "elarion-ui-package");
        }

        throw new InvalidOperationException("Could not find the repository root.");
    }
}
