using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using Xunit;
using Elarion.Schema;

namespace Elarion.Tests.AspNetCore;

public sealed class OperationSchemaGenerationToolTests {
    [Fact]
    public async Task IsRunning_DetectsSchemaGenerationToolEntryAssemblyName() {
        var root = FindRepositoryRoot();
        var projectDirectory = Path.Combine(Path.GetTempPath(), $"elarion-schema-entry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(projectDirectory);

        var project = $$"""
                        <Project Sdk="Microsoft.NET.Sdk">
                          <PropertyGroup>
                            <OutputType>Exe</OutputType>
                            <AssemblyName>dotnet-elarion-getrpcschema</AssemblyName>
                            <TargetFramework>{{CurrentTargetFramework}}</TargetFramework>
                            <Nullable>enable</Nullable>
                            <ImplicitUsings>enable</ImplicitUsings>
                          </PropertyGroup>
                          <ItemGroup>
                            <ProjectReference Include="{{Path.Combine(root, "src", "Elarion.Schema", "Elarion.Schema.csproj")}}" />
                          </ItemGroup>
                        </Project>
                        """;
        var program = """
                      using Elarion.Schema;

                      Console.WriteLine(OperationSchemaGeneration.IsRunning);
                      """;

        await File.WriteAllTextAsync(
            Path.Combine(projectDirectory, "EntryNameProbe.csproj"),
            project,
            Encoding.UTF8,
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(projectDirectory, "Program.cs"),
            program,
            Encoding.UTF8,
            TestContext.Current.CancellationToken);

        var result = await RunDotnetAsync(projectDirectory, "run", "--configuration", TestConfiguration, "--nologo");

        result.ExitCode.Should().Be(0, result.ToString());
        result.StandardOutput.Trim().Should().Be("True");
    }

    [Fact]
    public async Task Tool_ExportsSchemaFromBuiltApplicationHost() {
        var root = FindRepositoryRoot();
        var projectDirectory = await CreateFixtureApplicationAsync(root, null);
        var build = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());

        var assemblyPath = Path.Combine(projectDirectory, "bin", TestConfiguration, CurrentTargetFramework, "FixtureApp.dll");
        var schemaPath = Path.Combine(projectDirectory, "rpc-schema.json");
        var toolPath = GetToolPath(root);

        var result = await RunDotnetAsync(
            projectDirectory,
            toolPath,
            "--assembly",
            assemblyPath,
            "--output",
            schemaPath);

        result.ExitCode.Should().Be(0, result.ToString());
        var schema = File.ReadAllText(schemaPath);
        schema.Should().Contain("\"sample.ping\"").And.Contain("\"other.ping\"");
        // ADR-0161: the prefix the application mapped the operations at, read once its host started.
        schema.Should().Contain("\"prefix\": \"/api\"");
        // ADR-0214: the HTTP endpoints that are not operations, at the route the application serves them at.
        schema.Should().Contain("\"sample.download\"").And.Contain("\"route\": \"/files/{id}\"");
        result.StandardOutput.Should().Contain("(2 operations, 1 HTTP endpoints)");
    }

    // ADR-0162: one module's operations, for that module's client.
    [Fact]
    public async Task Tool_ExportsOneModule() {
        var root = FindRepositoryRoot();
        var projectDirectory = await CreateFixtureApplicationAsync(root, null);
        var build = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());

        var assemblyPath = Path.Combine(projectDirectory, "bin", TestConfiguration, CurrentTargetFramework, "FixtureApp.dll");
        var schemaPath = Path.Combine(projectDirectory, "other-schema.json");

        var result = await RunDotnetAsync(
            projectDirectory,
            GetToolPath(root),
            "--assembly",
            assemblyPath,
            "--output",
            schemaPath,
            "--module",
            "Other");

        result.ExitCode.Should().Be(0, result.ToString());
        result.StandardOutput.Should().Contain("(1 operations)");
        using var schema = System.Text.Json.JsonDocument.Parse(File.ReadAllText(schemaPath));
        schema.RootElement.GetProperty("module").GetString().Should().Be("Other");
        schema.RootElement.GetProperty("methods").EnumerateObject().Select(static m => m.Name)
            .Should().Equal("other.ping");
    }

    [Fact]
    public async Task BuildTarget_GeneratesSchemaDuringBuild() {
        var root = FindRepositoryRoot();
        var package = await PackSchemaGenerationPackageAsync(root);
        var projectDirectory = await CreateFixtureApplicationAsync(root, package);

        var result = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");

        result.ExitCode.Should().Be(0, result.ToString());
        File.ReadAllText(Path.Combine(projectDirectory, "rpc-schema.json")).Should().Contain("\"sample.ping\"");
    }

    private static async Task<string> CreateFixtureApplicationAsync(string root, PackedPackage? package) {
        var projectDirectory = Path.Combine(Path.GetTempPath(), $"elarion-schema-fixture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(projectDirectory);

        var generationProperties = package is not null
            ? $$"""
                <RestoreAdditionalProjectSources>{{package.SourceDirectory}}</RestoreAdditionalProjectSources>
                <ElarionGenerateSchema>true</ElarionGenerateSchema>
                <ElarionSchemaOutputPath>$(MSBuildProjectDirectory)/rpc-schema.json</ElarionSchemaOutputPath>
                """
            : "";
        var packageReference = package is not null
            ? $"""<PackageReference Include="Elarion.AspNetCore.SchemaGeneration" Version="{package.Version}" PrivateAssets="all" />"""
            : "";

        var project = $$"""
                        <Project Sdk="Microsoft.NET.Sdk.Web">
                          <PropertyGroup>
                            <TargetFramework>{{CurrentTargetFramework}}</TargetFramework>
                            <Nullable>enable</Nullable>
                            <ImplicitUsings>enable</ImplicitUsings>
                            {{generationProperties}}
                          </PropertyGroup>
                          <ItemGroup>
                            <ProjectReference Include="{{Path.Combine(root, "src", "Elarion.AspNetCore", "Elarion.AspNetCore.csproj")}}" />
                            {{packageReference}}
                          </ItemGroup>
                        </Project>
                        """;

        var program = """
                      using Elarion.Abstractions;
                      using Elarion.Abstractions.Dispatch;
                      using Elarion.Abstractions.Serialization;
                      using Elarion.AspNetCore;

                      var builder = WebApplication.CreateSlimBuilder(args);
                      builder.Services.ConfigureElarionJson(static o => o.EnableReflectionFallback = true);
                      builder.Services.AddSingleton(new HandlerDispatcher()
                          .MapDelegate<PingRequest, PingResponse>(
                              "sample.ping",
                              (request, _, _) => ValueTask.FromResult<Result<PingResponse>>(new PingResponse(request.Message)),
                              HandlerTransports.Rpc,
                              client: new HandlerClientMetadata { Module = "Sample" })
                          .MapDelegate<PingRequest, PingResponse>(
                              "other.ping",
                              (request, _, _) => ValueTask.FromResult<Result<PingResponse>>(new PingResponse(request.Message)),
                              HandlerTransports.Rpc,
                              client: new HandlerClientMetadata { Module = "Other" })
                          .Freeze());
                      builder.Services.AddElarionOperations();
                      // Work that needs infrastructure belongs in a hosted service: the export starts none.
                      builder.Services.AddHostedService<NeedsInfrastructure>();

                      var app = builder.Build();

                      // Code between Build and Run runs under the export: the prefix it maps is what the schema says.
                      app.MapElarionOperations("/api");
                      // What the generated mapping of an [HttpEndpoint] that is not an operation attaches (ADR-0214).
                      app.MapGroup("/files").MapGet("/{id:int}", () => "file").WithMetadata(new HttpEndpointContract {
                          Name = "sample.download", Verb = HttpVerb.Get, Route = "/{id:int}", RequestType = typeof(DownloadRequest),
                          AnswersFile = true, Client = new HandlerClientMetadata { Module = "Sample" },
                          Members = [new HttpEndpointMember { Member = "Id", Source = HttpMemberSource.Route, Name = "id" }]
                      });
                      await app.RunAsync();

                      public sealed record DownloadRequest(int Id);
                      public sealed record PingRequest(string Message);
                      public sealed record PingResponse(string Message);

                      public sealed class NeedsInfrastructure : IHostedService {
                          public Task StartAsync(CancellationToken cancellationToken) =>
                              throw new InvalidOperationException("A hosted service must not run during schema generation.");

                          public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
                      }
                      """;

        await File.WriteAllTextAsync(Path.Combine(projectDirectory, "FixtureApp.csproj"), project, Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(projectDirectory, "Program.cs"), program, Encoding.UTF8);

        return projectDirectory;
    }

    private static string GetToolPath(string root) {
        return Path.Combine(
            root,
            "src",
            "Elarion.AspNetCore.SchemaGeneration.Tool",
            "bin",
            TestConfiguration,
            CurrentTargetFramework,
            "dotnet-elarion-getrpcschema.dll");
    }

    private static async Task<PackedPackage> PackSchemaGenerationPackageAsync(string root) {
        var packageSource = Path.Combine(Path.GetTempPath(), $"elarion-schema-packages-{Guid.NewGuid():N}");
        var version = $"0.1.0-schema-test.{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        Directory.CreateDirectory(packageSource);

        var result = await RunDotnetAsync(
            root,
            "pack",
            Path.Combine(root, "src", "Elarion.AspNetCore.SchemaGeneration",
                "Elarion.AspNetCore.SchemaGeneration.csproj"),
            "--configuration",
            TestConfiguration,
            "--no-build",
            "--output",
            packageSource,
            $"-p:PackageVersion={version}",
            "--nologo");

        result.ExitCode.Should().Be(0, result.ToString());
        Directory.GetFiles(packageSource, $"Elarion.AspNetCore.SchemaGeneration.{version}.nupkg")
            .Should().ContainSingle(result.ToString());

        return new PackedPackage(packageSource, version);
    }

    private static async Task<CommandResult> RunDotnetAsync(string workingDirectory, params string[] arguments) {
        var startInfo = new ProcessStartInfo("dotnet") {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Could not start dotnet process.");

        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return new CommandResult(process.ExitCode, stdout, stderr);
    }

    /// <summary>
    /// The framework this test run targets: fixture applications and the schema tool are built for it, so each
    /// target framework of the suite exercises its own tool build (the tool loads the application in-process, and
    /// a net10 tool cannot load a net11 application).
    /// </summary>
    private static string CurrentTargetFramework => $"net{Environment.Version.Major}.0";

    private static string FindRepositoryRoot() {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null) {
            if (File.Exists(Path.Combine(directory.FullName, "Elarion.slnx"))) return directory.FullName;

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not find repository root.");
    }

    private static string TestConfiguration {
        get {
            var baseDirectory = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
            return baseDirectory.Parent?.Name ?? "Debug";
        }
    }

    private sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError) {
        public override string ToString() {
            return $"""
                    Exit code: {ExitCode}
                    Standard output:
                    {StandardOutput}
                    Standard error:
                    {StandardError}
                    """;
        }
    }

    private sealed record PackedPackage(string SourceDirectory, string Version);
}
