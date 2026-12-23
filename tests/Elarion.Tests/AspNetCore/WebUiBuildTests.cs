using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// What a project gets from <c>ElarionWebUiDirectory</c> (spec 0098): a host is built, run and published by the SDK, with
/// the package's build file. The host asks itself for a few paths, prints the answers and ends.
/// </summary>
public sealed class WebUiBuildTests : IDisposable {
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    private readonly string _root = Directory.CreateTempSubdirectory("elarion-web-ui-build-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string HostFolder => Path.Combine(_root, "Host");

    private string Dist => Path.Combine(_root, "web", "dist");

    private string PackFile => Path.Combine(HostFolder, "obj", Configuration, "net11.0", "elarion-web-ui.pack");

    [Fact]
    public async Task WithoutABuiltWebUi_TheBuildGoesOn_TheHostSaysSo_AndAPublishFails() {
        await CreateHostAsync();

        var build = await DotnetAsync("build", "--nologo", "-c", Configuration, "-warnaserror");
        build.ExitCode.Should().Be(0, build.Output);
        build.Output.Should().Contain("Host is built without its web UI").And.Contain(Dist);

        var run = await RunHostAsync();
        run.Should().Contain("/ 404 This application was built without its web UI.").And.Contain("/healthz 200 ok");

        var publish = await DotnetAsync("publish", "--nologo", "-c", Configuration, "-p:PublishAot=false");
        publish.ExitCode.Should().NotBe(0);
        publish.Output.Should().Contain("ELWEBUI001").And.Contain(Dist);
    }

    [Fact]
    public async Task ABuiltWebUi_IsInTheAssembly_AndIsPackedAgainOnlyWhenItChanged() {
        await CreateHostAsync();
        await WriteAsync(Path.Combine(Dist, "index.html"), "<title>One</title>");
        await WriteAsync(Path.Combine(Dist, "old.txt"), "old");
        // A module's UI package among the static web assets of the host is input of the frontend build (ADR-0215).
        await WriteAsync(Path.Combine(HostFolder, "wwwroot", "elarion-ui", "package.json"), "{}");

        var build = await DotnetAsync("build", "--nologo", "-c", Configuration, "-warnaserror");
        build.ExitCode.Should().Be(0, build.Output);
        build.Output.Should().Contain("ElarionWebUi: 2 files");
        (await RunHostAsync()).Should().Contain("/ 200 <title>One</title>").And.Contain("/old.txt 200 old");

        var packed = File.GetLastWriteTimeUtc(PackFile);
        var again = await DotnetAsync("build", "--nologo", "-c", Configuration);
        again.ExitCode.Should().Be(0, again.Output);
        again.Output.Should().NotContain("ElarionWebUi:");
        File.GetLastWriteTimeUtc(PackFile).Should().Be(packed);

        // A removed file has no newer time to notice; the list of files does.
        File.Delete(Path.Combine(Dist, "old.txt"));
        var removed = await DotnetAsync("build", "--nologo", "-c", Configuration);
        removed.Output.Should().Contain("ElarionWebUi: 1 files");
        (await RunHostAsync()).Should().Contain("/ 200 <title>One</title>").And.Contain("/old.txt 404");

        // The web UI that went away does not stay in the next build.
        Directory.Delete(Dist, true);
        var gone = await DotnetAsync("build", "--nologo", "-c", Configuration);
        gone.ExitCode.Should().Be(0, gone.Output);
        (await RunHostAsync()).Should().Contain("/ 404 This application was built without its web UI.");
    }

    // "dotnet run" expands the items of a group whose condition is false as well: a pattern below an unset folder names every
    // file on the drive, which MSBuild refuses (MSB5029). A build does not notice.
    [Theory]
    [InlineData(null, "/ 404 This application was built without its web UI.")]
    [InlineData("../web/dist/", "/ 200 <title>One</title>")]
    public async Task DotnetRun_StartsTheHost_WithAndWithoutAWebUiDirectory(string? webUiDirectory, string answer) {
        await CreateHostAsync(webUiDirectory: webUiDirectory);
        await WriteAsync(Path.Combine(Dist, "index.html"), "<title>One</title>");
        await WriteAsync(Path.Combine(Dist, "assets", "app.js"), "shell();");

        var build = await DotnetAsync("build", "--nologo", "-c", Configuration, "-warnaserror");
        build.ExitCode.Should().Be(0, build.Output);

        var run = await DotnetAsync("run", "-c", Configuration, "--no-build");
        run.ExitCode.Should().Be(0, run.Output);
        run.Output.Should().Contain(answer).And.NotContain("MSB5029");

        // What Visual Studio compares before it builds at all.
        var inputs = await DotnetAsync("msbuild", "-nologo", $"-p:Configuration={Configuration}", "-getItem:UpToDateCheckInput");
        inputs.ExitCode.Should().Be(0, inputs.Output);
        using var items = JsonDocument.Parse(inputs.Output);
        items.RootElement.GetProperty("Items").GetProperty("UpToDateCheckInput").EnumerateArray()
            .Select(item => Path.GetFileName(item.GetProperty("Identity").GetString()))
            .Should().BeEquivalentTo(webUiDirectory is null ? [] : new[] { "index.html", "app.js" });
    }

    // The host supplies the UI package a module carries in its NuGet package (ADR-0215), and takes the web application
    // that bundles it back in: copy, build the web application, publish.
    [Fact]
    public async Task APackagedModulesUi_ReachesTheHostInTheWebApplicationsOutput_WhenItIsCopiedFirst() {
        await PackModuleAsync();
        await CreateHostAsync(
            """
            <ElarionUiPackagesDirectory>../web/.elarion/ui-packages/</ElarionUiPackagesDirectory>
            <RestoreSources>$(MSBuildProjectDirectory)/../feed</RestoreSources>
            <RestorePackagesPath>$(MSBuildProjectDirectory)/../packages</RestorePackagesPath>
            """,
            """<PackageReference Include="Fixture.Sample" Version="1.4.0"/>""",
            $"""<Import Project="{Path.Combine(RepositoryRoot(), "src", "Elarion.AspNetCore", "buildTransitive", "Elarion.AspNetCore.targets")}"/>""");

        // Before the web application was ever built: the copy asks for no web UI and packs none.
        var copy = await DotnetAsync("msbuild", "-nologo", "-restore", "-t:ElarionUiPackages", $"-p:Configuration={Configuration}");
        copy.ExitCode.Should().Be(0, copy.Output);
        copy.Output.Should().NotContain("ElarionWebUi:");
        File.Exists(PackFile).Should().BeFalse();

        // What the web application's bundler does: the module's code becomes part of a file of the application's own.
        var module = Path.Combine(_root, "web", ".elarion", "ui-packages", "Fixture.Sample", "dist", "index.js");
        await WriteAsync(Path.Combine(Dist, "index.html"), "<title>Shell</title>");
        await WriteAsync(Path.Combine(Dist, "assets", "app.js"), "shell();" + await File.ReadAllTextAsync(module, Ct));

        var published = Path.Combine(_root, "published");
        var publish = await DotnetAsync("publish", "--nologo", "-c", Configuration, "-p:PublishAot=false", "-warnaserror", "-o", published);
        publish.ExitCode.Should().Be(0, publish.Output);
        publish.Output.Should().Contain("ElarionWebUi: 2 files");
        Directory.EnumerateFiles(published, "*.js", SearchOption.AllDirectories).Should().BeEmpty();

        var run = await DotnetAsync(Path.Combine(published, "Host.dll"));
        run.ExitCode.Should().Be(0, run.Output);
        run.Output.Should().Contain("/ 200 <title>Shell</title>")
            .And.Contain("/assets/app.js 200 shell();export const manifest = 'Sample'")
            .And.Contain("/_content/Fixture.Sample/elarion-ui/dist/index.js 404");
    }

    public void Dispose() {
        Directory.Delete(_root, true);
    }

    // A module's library and its built UI package, packed into the feed the host restores from.
    private async Task PackModuleAsync() {
        var library = Path.Combine(_root, "module", "Fixture.Sample");
        await WriteAsync(Path.Combine(library, "Fixture.Sample.csproj"),
            $"""
             <Project Sdk="Microsoft.NET.Sdk">
               <Sdk Name="Microsoft.NET.Sdk.StaticWebAssets"/>
               <PropertyGroup>
                 <TargetFramework>net11.0</TargetFramework>
                 <Version>1.4.0</Version>
               </PropertyGroup>
               <ItemGroup>
                 <ElarionUiPackage Include="../web/package.json"/>
               </ItemGroup>
               <Import Project="{Path.Combine(RepositoryRoot(), "src", "Elarion", "buildTransitive", "Elarion.targets")}"/>
             </Project>
             """);
        await WriteAsync(Path.Combine(library, "Module.cs"), "namespace Fixture.Sample; public static class Module { }");
        await WriteAsync(Path.Combine(_root, "module", "web", "package.json"),
            """{ "name": "@fixture/sample", "type": "module", "elarion": { "module": "Sample" }, "exports": "./dist/index.js" }""");
        await WriteAsync(Path.Combine(_root, "module", "web", "rpc-schema.json"), "{}");
        await WriteAsync(Path.Combine(_root, "module", "web", "dist", "index.js"), "export const manifest = 'Sample'");

        var pack = await DotnetAsync("pack", library, "--nologo", "-c", Configuration, "-o", Path.Combine(_root, "feed"));
        pack.ExitCode.Should().Be(0, pack.Output);
    }

    private async Task CreateHostAsync(string properties = "", string items = "", string imports = "",
        string? webUiDirectory = "../web/dist/") {
        var repository = RepositoryRoot();
        var package = Path.Combine(repository, "src", "Elarion.AspNetCore.WebUi");
        await WriteAsync(Path.Combine(HostFolder, "Host.csproj"),
            $"""
             <Project Sdk="Microsoft.NET.Sdk.Web">
               <PropertyGroup>
                 <TargetFramework>net11.0</TargetFramework>
                 <ImplicitUsings>enable</ImplicitUsings>
                 {(webUiDirectory is null ? "" : $"<ElarionWebUiDirectory>{webUiDirectory}</ElarionWebUiDirectory>")}
                 <ElarionWebUiToolPath>{Path.Combine(repository, "src", "Elarion.AspNetCore.WebUi.Tool", "bin", Configuration, "net11.0", "dotnet-elarion-webui.dll")}</ElarionWebUiToolPath>
                 {properties}
               </PropertyGroup>
               <ItemGroup>
                 <Reference Include="{Path.Combine(package, "bin", Configuration, "net11.0", "Elarion.AspNetCore.WebUi.dll")}"/>
                 <Reference Include="{Path.Combine(package, "bin", Configuration, "net11.0", "Elarion.AspNetCore.dll")}"/>
                 <Reference Include="{Path.Combine(package, "bin", Configuration, "net11.0", "Elarion.Abstractions.dll")}"/>
                 {items}
               </ItemGroup>
               {imports}
               <Import Project="{Path.Combine(package, "buildTransitive", "Elarion.AspNetCore.WebUi.targets")}"/>
             </Project>
             """);
        await WriteAsync(Path.Combine(HostFolder, "Program.cs"),
            """
            using System.Net.Http.Headers;

            var builder = WebApplication.CreateSlimBuilder(args);
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            app.MapGet("/healthz", () => "ok");
            app.MapElarionWebUi();
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            foreach (var path in new[] {
                "/", "/old.txt", "/healthz", "/assets/app.js", "/_content/Fixture.Sample/elarion-ui/dist/index.js"
            }) {
                var response = await client.GetAsync(path);
                Console.WriteLine($"{path} {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            }
            """);
    }

    private async Task<string> RunHostAsync() {
        var run = await DotnetAsync(Path.Combine(HostFolder, "bin", Configuration, "net11.0", "Host.dll"));
        run.ExitCode.Should().Be(0, run.Output);
        return run.Output;
    }

    private static async Task WriteAsync(string path, string content) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, Ct);
    }

    private async Task<(int ExitCode, string Output)> DotnetAsync(params string[] arguments) {
        Directory.CreateDirectory(HostFolder);
        var start = new ProcessStartInfo("dotnet", arguments) {
            WorkingDirectory = HostFolder, RedirectStandardOutput = true, RedirectStandardError = true
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        return (process.ExitCode, await output + await error);
    }

    private static string RepositoryRoot() {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Elarion.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
