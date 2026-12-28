using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using Elarion.Tests.Devices;
using Xunit;

namespace Elarion.Tests.AspNetCore;

public sealed class OperationSchemaGenerationToolTests {
    // Spec 0080 FR-008: one switch for Elarion's export and Microsoft's, told apart from an ordinary run.
    [Theory]
    [InlineData("dotnet-elarion-getrpcschema", "True")]
    [InlineData("GetDocument.Insider", "True")]
    [InlineData("EntryNameProbe", "False")]
    public async Task Spec0080_FR008_BuildTimeExportIsRunning_UnderEitherExporter(string entryAssembly, string expected) {
        var root = FindRepositoryRoot();
        var projectDirectory = Path.Combine(Path.GetTempPath(), $"elarion-schema-entry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(projectDirectory);

        var project = $$"""
                        <Project Sdk="Microsoft.NET.Sdk">
                          <PropertyGroup>
                            <OutputType>Exe</OutputType>
                            <AssemblyName>{{entryAssembly}}</AssemblyName>
                            <TargetFramework>{{CurrentTargetFramework}}</TargetFramework>
                            <Nullable>enable</Nullable>
                            <ImplicitUsings>enable</ImplicitUsings>
                          </PropertyGroup>
                          <ItemGroup>
                            <ProjectReference Include="{{Path.Combine(root, "src", "Elarion", "Elarion.csproj")}}" />
                          </ItemGroup>
                        </Project>
                        """;
        var program = """
                      using Elarion.Hosting;

                      Console.WriteLine(BuildTimeExport.IsRunning);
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
        result.StandardOutput.Trim().Should().Be(expected);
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
        // ADR-0219: the HTTP endpoints that are not operations, at the route the application serves them at.
        schema.Should().Contain("\"sample.download\"").And.Contain("\"route\": \"/files/{id}\"");
        result.StandardOutput.Should().Contain("(2 operations, 1 HTTP endpoints)");
        // Spec 0080 FR-011: a host without the OpenAPI package has no document to write.
        Directory.Exists(Path.Combine(projectDirectory, "openapi")).Should().BeFalse();
        result.StandardOutput.Should().NotContain("openapi");
        // Spec 0161 FR-006: what is stored is described in a file of its own, also when it is nothing.
        File.ReadAllText(Path.Combine(projectDirectory, "stored-schema.json")).Should().Contain("\"Elarion stored contracts\"");
    }

    // Spec 0080 FR-001, FR-003, FR-004, FR-005: the OpenAPI documents come from the same start as the schema, in which
    // the fixture's hosted service, which fails when it starts, never runs.
    [Fact]
    public async Task Spec0080_Tool_WritesTheHostsOpenApiDocumentsFromTheSameStart() {
        var root = FindRepositoryRoot();
        var projectDirectory = await CreateFixtureApplicationAsync(root, null, items: OpenApiReference(root),
            services: OpenApiServices, routes: OpenApiRoutes);
        var build = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());

        var documents = Path.Combine(projectDirectory, "contracts");
        var fileList = Path.Combine(projectDirectory, "files.txt");
        var result = await RunDotnetAsync(projectDirectory, GetToolPath(root),
            "--assembly", Path.Combine(projectDirectory, "bin", TestConfiguration, CurrentTargetFramework, "FixtureApp.dll"),
            "--output", Path.Combine(projectDirectory, "rpc-schema.json"),
            "--documents", documents,
            "--file-list", fileList);

        result.ExitCode.Should().Be(0, result.ToString());
        var v1 = Path.Combine(documents, "openapi", "v1.json");
        var api = Path.Combine(documents, "openapi", "public-v1.json");
        PathsOf(v1).Should().Contain("/status").And.Contain("/files/{id}").And.NotContain("/api/v1/notes");
        PathsOf(api).Should().Equal("/api/v1/notes");
        File.ReadAllLines(fileList).Should().Equal(
            Path.Combine(projectDirectory, "rpc-schema.json"), Path.Combine(documents, "stored-schema.json"), v1, api);
        result.StandardOutput.Should().Contain($"Elarion document written to {v1}");
    }

    // Spec 0080 FR-006: a document that cannot be produced fails the export, named, and nothing is written.
    [Fact]
    public async Task Spec0080_FR006_Tool_FailsForADocumentThatCannotBeProducedAndWritesNothing() {
        var root = FindRepositoryRoot();
        var projectDirectory = await CreateFixtureApplicationAsync(root, null, items: OpenApiReference(root),
            services: """
                      builder.Services.AddElarionOpenApi(static options => options.AddDocumentTransformer(
                          static (_, _, _) => throw new InvalidOperationException("the document is broken")));
                      """);
        var build = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());

        var result = await RunDotnetAsync(projectDirectory, GetToolPath(root),
            "--assembly", Path.Combine(projectDirectory, "bin", TestConfiguration, CurrentTargetFramework, "FixtureApp.dll"),
            "--output", Path.Combine(projectDirectory, "rpc-schema.json"));

        result.ExitCode.Should().Be(1, result.ToString());
        result.StandardError.Should().Contain("Document 'openapi/v1.json': the document is broken");
        File.Exists(Path.Combine(projectDirectory, "rpc-schema.json")).Should().BeFalse();
        Directory.Exists(Path.Combine(projectDirectory, "openapi")).Should().BeFalse();
    }

    // Spec 0080 FR-007: the export brings no OpenAPI package into the application it loads.
    [Fact]
    public void Spec0080_FR007_TheToolReferencesNoOpenApiPackage() {
        var deps = Path.ChangeExtension(GetToolPath(FindRepositoryRoot()), ".deps.json");

        File.ReadAllText(deps).Should().NotContain("Microsoft.AspNetCore.OpenApi").And.NotContain("Microsoft.OpenApi");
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

    // ADR-0214: each UI package's module schema is written from the host's one run.
    [Fact]
    public async Task Tool_ExportsEachUiPackageModuleInOneRun() {
        var root = FindRepositoryRoot();
        var projectDirectory = await CreateFixtureApplicationAsync(root, null);
        var build = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());

        var assemblyPath = Path.Combine(projectDirectory, "bin", TestConfiguration, CurrentTargetFramework, "FixtureApp.dll");
        var schemaPath = Path.Combine(projectDirectory, "rpc-schema.json");
        var fileListPath = Path.Combine(projectDirectory, "obj", "schema-files.txt");
        var sampleFolder = WriteUiPackage(projectDirectory, "sample-web", MarkerFor("Sample"));
        var otherFolder = WriteUiPackage(projectDirectory, "other-web", MarkerFor("Other"));

        var result = await RunDotnetAsync(
            projectDirectory,
            GetToolPath(root),
            "--assembly",
            assemblyPath,
            "--output",
            schemaPath,
            "--file-list",
            fileListPath,
            "--ui-package",
            sampleFolder,
            "--ui-package",
            otherFolder);

        result.ExitCode.Should().Be(0, result.ToString());
        MethodsOf(schemaPath).Should().Equal("other.ping", "sample.ping");
        MethodsOf(Path.Combine(sampleFolder, "rpc-schema.json")).Should().Equal("sample.ping");
        MethodsOf(Path.Combine(otherFolder, "rpc-schema.json")).Should().Equal("other.ping");
        using (var other = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(otherFolder, "rpc-schema.json"))))
            other.RootElement.GetProperty("module").GetString().Should().Be("Other");
        File.ReadAllBytes(Path.Combine(sampleFolder, "rpc-schema.json"))[0].Should().Be((byte)'{', "the schema is UTF-8 without a BOM");
        File.ReadAllLines(fileListPath).Should().Equal(
            schemaPath,
            Path.Combine(sampleFolder, "rpc-schema.json"),
            Path.Combine(otherFolder, "rpc-schema.json"),
            Path.Combine(projectDirectory, "stored-schema.json"));
        // ADR-0219: a UI package's schema carries its module's HTTP endpoints too, and no other module's.
        using (var sample = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(sampleFolder, "rpc-schema.json"))))
            sample.RootElement.TryGetProperty("endpoints", out _).Should().BeTrue();
        using (var other = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(otherFolder, "rpc-schema.json"))))
            other.RootElement.TryGetProperty("endpoints", out _).Should().BeFalse();
        result.StandardOutput.Should().Contain($"{Path.Combine(sampleFolder, "rpc-schema.json")} (1 operations, 1 HTTP endpoints)")
            .And.Contain($"{Path.Combine(otherFolder, "rpc-schema.json")} (1 operations)")
            .And.Contain($"{schemaPath} (2 operations, 1 HTTP endpoints)");
    }

    [Fact]
    public async Task Tool_FailsForUiPackageOfModuleWithoutOperations() {
        var root = FindRepositoryRoot();
        var projectDirectory = await CreateFixtureApplicationAsync(root, null);
        var build = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());

        var assemblyPath = Path.Combine(projectDirectory, "bin", TestConfiguration, CurrentTargetFramework, "FixtureApp.dll");
        var folder = WriteUiPackage(projectDirectory, "missing-web", MarkerFor("Missing"));

        var result = await RunDotnetAsync(
            projectDirectory,
            GetToolPath(root),
            "--assembly",
            assemblyPath,
            "--output",
            Path.Combine(projectDirectory, "rpc-schema.json"),
            "--ui-package",
            folder);

        result.ExitCode.Should().Be(1, result.ToString());
        result.StandardError.Should().Contain("error ELARIONRPCGEN").And.Contain(folder).And.Contain("module 'Missing'");
        File.Exists(Path.Combine(folder, "rpc-schema.json")).Should().BeFalse();
    }

    // The markers are read before the host is loaded, so these runs need no built application.
    [Theory]
    [InlineData(null, "has no package.json")]
    [InlineData("{ \"name\": ", "is not valid JSON")]
    [InlineData("{ \"name\": \"@app/sample\" }", "has no marker naming its module")]
    [InlineData("{ \"elarion\": { \"module\": 3 } }", "has no marker naming its module")]
    public async Task Tool_FailsForUiPackageWithoutMarker(string? packageJson, string reason) {
        var root = FindRepositoryRoot();
        var directory = Path.Combine(Path.GetTempPath(), $"elarion-ui-package-{Guid.NewGuid():N}");
        var folder = WriteUiPackage(directory, "web", packageJson);

        var result = await RunDotnetAsync(
            directory,
            GetToolPath(root),
            "--assembly",
            Path.Combine(directory, "NotBuilt.dll"),
            "--output",
            Path.Combine(directory, "rpc-schema.json"),
            "--ui-package",
            folder);

        result.ExitCode.Should().Be(1, result.ToString());
        result.StandardError.Should().Contain("error ELARIONRPCGEN").And.Contain(folder).And.Contain(reason);
    }

    [Fact]
    public async Task Tool_FailsForTwoUiPackagesOfOneModule() {
        var root = FindRepositoryRoot();
        var directory = Path.Combine(Path.GetTempPath(), $"elarion-ui-package-{Guid.NewGuid():N}");
        var first = WriteUiPackage(directory, "first", MarkerFor("Sample"));
        var second = WriteUiPackage(directory, "second", MarkerFor("Sample"));

        var result = await RunDotnetAsync(
            directory,
            GetToolPath(root),
            "--assembly",
            Path.Combine(directory, "NotBuilt.dll"),
            "--output",
            Path.Combine(directory, "rpc-schema.json"),
            "--ui-package",
            first,
            "--ui-package",
            second);

        result.ExitCode.Should().Be(1, result.ToString());
        result.StandardError.Should().Contain(first).And.Contain(second).And.Contain("module 'Sample'");
    }

    [Fact]
    public async Task Tool_RejectsUiPackageWithoutFolder() {
        var root = FindRepositoryRoot();

        var result = await RunDotnetAsync(
            root,
            GetToolPath(root),
            "--assembly",
            "App.dll",
            "--output",
            "rpc-schema.json",
            "--ui-package");

        result.ExitCode.Should().Be(2, result.ToString());
        result.StandardError.Should().Contain("Missing value for option '--ui-package'");
    }

    [Fact]
    public async Task Tool_HelpDocumentsUiPackage() {
        var root = FindRepositoryRoot();

        var result = await RunDotnetAsync(root, GetToolPath(root), "--help");

        result.ExitCode.Should().Be(0, result.ToString());
        result.StandardOutput.Should().Contain("--ui-package <folder>").And.Contain("--check-ui-package <folder>");
    }

    // ADR-0215, spec 0063 FR-006: a copied UI package's schema is checked against the module the host composes.
    [Fact]
    public async Task Tool_ChecksCopiedUiPackageAgainstItsModuleIgnoringThePrefix() {
        var root = FindRepositoryRoot();
        var projectDirectory = await CreateFixtureApplicationAsync(root, null);
        var build = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());
        var assemblyPath = Path.Combine(projectDirectory, "bin", TestConfiguration, CurrentTargetFramework, "FixtureApp.dll");
        var schemaPath = Path.Combine(projectDirectory, "rpc-schema.json");
        var written = WriteUiPackage(projectDirectory, "written", MarkerFor("Sample"));
        var export = await RunDotnetAsync(projectDirectory, GetToolPath(root), "--assembly", assemblyPath, "--output", schemaPath,
            "--ui-package", written);
        export.ExitCode.Should().Be(0, export.ToString());

        // The copy's client was generated with another prefix: the shell's transport supplies it, so it does not count.
        var copied = WriteUiPackage(projectDirectory, "copied", MarkerFor("Sample"));
        File.WriteAllText(Path.Combine(copied, "rpc-schema.json"),
            File.ReadAllText(Path.Combine(written, "rpc-schema.json")).Replace("\"/api\"", "\"/elsewhere\""));
        File.Delete(schemaPath);

        var result = await RunDotnetAsync(projectDirectory, GetToolPath(root), "--assembly", assemblyPath, "--output", schemaPath,
            "--check-ui-package", copied);

        result.ExitCode.Should().Be(0, result.ToString());
        result.StandardOutput.Should().Contain($"Elarion UI package {copied} matches module Sample");
        File.Exists(schemaPath).Should().BeTrue();
    }

    // The clients of the pages the packages carry are generated from committed schemas: each is its module's.
    [Theory]
    [InlineData("Elarion.Devices")]
    [InlineData("Elarion.Devices.Updates")]
    public async Task TheSchemaOfAPackagesPage_IsTheModules(string package) {
        var root = FindRepositoryRoot();
        var directory = Directory.CreateTempSubdirectory("elarion-package-schema-").FullName;
        var web = Path.Combine(root, "src", package, "web");

        using var build = new DeviceBuild();
        var result = await RunDotnetAsync(directory, ("DeviceUpdates__PublicKey", build.PublicKey), [
            GetToolPath(root), "--assembly",
            Path.Combine(root, "tests", "Elarion.AotHost", "bin", TestConfiguration, CurrentTargetFramework, "Elarion.AotHost.dll"),
            "--output", Path.Combine(directory, "rpc-schema.json"), "--check-ui-package", web
        ]);

        result.ExitCode.Should().Be(0, result.ToString());
        result.StandardOutput.Should().Contain($"Elarion UI package {web} matches module");
    }

    [Theory]
    [InlineData("\"sample.ping\"", "\"sample.pong\"", "operation 'sample.ping' is in the host's schema and not in the UI package's")]
    [InlineData("\"$schema\":", "\"extra\": 1, \"$schema\":", "'extra' is in the UI package's schema and not in the host's")]
    public async Task Tool_FailsForCopiedUiPackageBuiltAgainstAnotherSchemaAndWritesNothing(string from, string to, string difference) {
        var root = FindRepositoryRoot();
        var projectDirectory = await CreateFixtureApplicationAsync(root, null);
        var build = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());
        var assemblyPath = Path.Combine(projectDirectory, "bin", TestConfiguration, CurrentTargetFramework, "FixtureApp.dll");
        var schemaPath = Path.Combine(projectDirectory, "rpc-schema.json");
        var written = WriteUiPackage(projectDirectory, "written", MarkerFor("Sample"));
        var export = await RunDotnetAsync(projectDirectory, GetToolPath(root), "--assembly", assemblyPath, "--output", schemaPath,
            "--ui-package", written);
        export.ExitCode.Should().Be(0, export.ToString());
        var copied = WriteUiPackage(projectDirectory, "copied", MarkerFor("Sample"));
        var shipped = File.ReadAllText(Path.Combine(written, "rpc-schema.json"));
        shipped.Should().Contain(from);
        File.WriteAllText(Path.Combine(copied, "rpc-schema.json"), shipped.Replace(from, to));
        File.Delete(schemaPath);

        var result = await RunDotnetAsync(projectDirectory, GetToolPath(root), "--assembly", assemblyPath, "--output", schemaPath,
            "--check-ui-package", copied);

        result.ExitCode.Should().Be(1, result.ToString());
        result.StandardError.Should().Contain("error ELARIONRPCGEN").And.Contain(copied).And.Contain("module 'Sample'").And.Contain(difference);
        File.Exists(schemaPath).Should().BeFalse("a failed check writes no schema, so the next build checks again");
    }

    [Fact]
    public async Task Tool_FailsForCopiedUiPackageWithoutSchema() {
        var root = FindRepositoryRoot();
        var projectDirectory = await CreateFixtureApplicationAsync(root, null);
        var build = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());
        var assemblyPath = Path.Combine(projectDirectory, "bin", TestConfiguration, CurrentTargetFramework, "FixtureApp.dll");
        var copied = WriteUiPackage(projectDirectory, "copied", MarkerFor("Sample"));

        var result = await RunDotnetAsync(projectDirectory, GetToolPath(root), "--assembly", assemblyPath, "--output",
            Path.Combine(projectDirectory, "rpc-schema.json"), "--check-ui-package", copied);

        result.ExitCode.Should().Be(1, result.ToString());
        result.StandardError.Should().Contain(copied).And.Contain("has no rpc-schema.json");
    }

    [Fact]
    public async Task Tool_FailsForWrittenAndCopiedUiPackageOfOneModule() {
        var root = FindRepositoryRoot();
        var directory = Path.Combine(Path.GetTempPath(), $"elarion-ui-package-{Guid.NewGuid():N}");
        var written = WriteUiPackage(directory, "written", MarkerFor("Sample"));
        var copied = WriteUiPackage(directory, "copied", MarkerFor("Sample"));

        var result = await RunDotnetAsync(directory, GetToolPath(root), "--assembly", Path.Combine(directory, "NotBuilt.dll"),
            "--output", Path.Combine(directory, "rpc-schema.json"), "--ui-package", written, "--check-ui-package", copied);

        result.ExitCode.Should().Be(1, result.ToString());
        result.StandardError.Should().Contain(written).And.Contain(copied).And.Contain("module 'Sample'");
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

    // Spec 0080 FR-003, FR-010: the documents go below ElarionDocumentsOutputDirectory, and Microsoft's exporter turned on
    // beside Elarion's is a warning that names it.
    [Fact]
    public async Task Spec0080_BuildTarget_WritesTheDocumentsWhereTheHostSays_AndWarnsOfASecondExporter() {
        var root = FindRepositoryRoot();
        var package = await PackSchemaGenerationPackageAsync(root);
        var projectDirectory = await CreateFixtureApplicationAsync(root, package, items: OpenApiReference(root),
            properties: """
                        <ElarionDocumentsOutputDirectory>$(MSBuildProjectDirectory)/documents/</ElarionDocumentsOutputDirectory>
                        <OpenApiGenerateDocuments>true</OpenApiGenerateDocuments>
                        """,
            services: OpenApiServices, routes: OpenApiRoutes);

        var result = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");

        result.ExitCode.Should().Be(0, result.ToString());
        PathsOf(Path.Combine(projectDirectory, "documents", "openapi", "v1.json")).Should().Contain("/status");
        File.Exists(Path.Combine(projectDirectory, "documents", "openapi", "public-v1.json")).Should().BeTrue();
        result.StandardOutput.Should().Contain("warning ELARIONRPCGEN001").And.Contain("Remove OpenApiGenerateDocuments");
    }

    // FR-003: an item names a UI package by its package.json or by its folder.
    // Spec 0161, "A break is reported where it is made" and "A break is accepted on purpose", through the targets of the
    // package: one application, built again after each step.
    [Fact]
    public async Task Spec0161_BuildTarget_ComparesWithTheReleasedContracts_AndAcceptsThem() {
        var root = FindRepositoryRoot();
        var package = await PackSchemaGenerationPackageAsync(root);
        var projectDirectory = await CreateFixtureApplicationAsync(root, package);
        var program = Path.Combine(projectDirectory, "Program.cs");
        var released = Path.Combine(projectDirectory, "contracts", "rpc-schema.json");

        // Without released contracts nothing is compared; accepting them turns the check on.
        var first = await Build();
        first.ExitCode.Should().Be(0, first.ToString());
        first.StandardOutput.Should().NotContain("ELCON001");
        File.Exists(released).Should().BeFalse();
        var start = await Build("-t:AcceptElarionContracts");
        start.ExitCode.Should().Be(0, start.ToString());
        File.ReadAllText(released).Should().Be(File.ReadAllText(Path.Combine(projectDirectory, "rpc-schema.json")));

        // Two operations need a member an old page does not send: one warning each, and the build goes on.
        await File.WriteAllTextAsync(program, (await File.ReadAllTextAsync(program, TestContext.Current.CancellationToken))
            .Replace("record PingRequest(string Message)", "record PingRequest(string Message, string Reason)", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        var broken = await Build();
        broken.ExitCode.Should().Be(0, broken.ToString());
        broken.StandardOutput.Should().Contain("FixtureApp.csproj : warning ELCON001: Operation 'sample.ping': 'reason' of the request is new and required.")
            .And.Contain("warning ELCON001: Operation 'other.ping'")
            .And.Contain("dotnet build -t:AcceptElarionContracts -p:Contracts=\"sample.ping\"");
        File.ReadAllText(Path.Combine(projectDirectory, "rpc-schema.json")).Should().Contain("reason");

        // FR-010: a build with nothing to do says so again. FR-011: the standard switch makes it an error.
        (await Build()).StandardOutput.Should().Contain("warning ELCON001: Operation 'sample.ping'");
        var strict = await Build("-warnaserror:ELCON001");
        strict.ExitCode.Should().NotBe(0, strict.ToString());
        strict.StandardOutput.Should().Contain("error ELCON001: Operation 'sample.ping'");

        // FR-012: without a name it fails and changes nothing; with one it takes that one, also where the warning is an error.
        var before = File.ReadAllText(released);
        var refused = await Build("-t:AcceptElarionContracts");
        refused.ExitCode.Should().NotBe(0, refused.ToString());
        refused.StandardOutput.Should().Contain("Nothing was accepted, because a released contract is broken.");
        File.ReadAllText(released).Should().Be(before);
        var one = await Build("-t:AcceptElarionContracts", "-p:Contracts=sample.ping", "-warnaserror:ELCON001");
        one.ExitCode.Should().Be(0, one.ToString());
        var left = await Build();
        left.StandardOutput.Should().Contain("Operation 'other.ping'").And.NotContain("Operation 'sample.ping'");
        var unknown = await Build("-t:AcceptElarionContracts", "-p:Contracts=other.pin");
        unknown.ExitCode.Should().NotBe(0);
        unknown.StandardOutput.Should().Contain("No contract is named 'other.pin'. Did you mean 'other.ping'?");

        var both = await Build("-t:AcceptElarionContracts", "-p:Contracts=other.ping sample.ping");
        both.ExitCode.Should().Be(0, both.ToString());
        (await Build("-warnaserror:ELCON001")).ExitCode.Should().Be(0);

        // Written over the released ones, the current contracts would be compared with themselves.
        var same = await Build("-p:ElarionDocumentsOutputDirectory=contracts/");
        same.ExitCode.Should().NotBe(0, same.ToString());
        same.StandardOutput.Should().Contain("error ELARIONRPCGEN002: The build writes its current contracts into");

        Task<CommandResult> Build(params string[] arguments) {
            return RunDotnetAsync(projectDirectory, ["build", "--configuration", TestConfiguration, "--nologo", .. arguments]);
        }
    }

    // A build of a solution starts in the solution's folder: the relative paths are the project's all the same, or the documents
    // land beside the solution and the released contracts are not found, which looks like an application that has none.
    [Fact]
    public async Task Spec0161_BuildTarget_TakesRelativePathsFromTheProject_WhereverTheBuildWasStarted() {
        var root = FindRepositoryRoot();
        var package = await PackSchemaGenerationPackageAsync(root);
        var solutionDirectory = Directory.CreateTempSubdirectory("elarion-schema-solution-").FullName;
        var projectDirectory = Path.Combine(solutionDirectory, "app");
        Directory.Move(await CreateFixtureApplicationAsync(root, package,
            properties: "<ElarionSchemaOutputPath>exported/rpc-schema.json</ElarionSchemaOutputPath>"), projectDirectory);
        var released = Directory.CreateDirectory(Path.Combine(projectDirectory, "contracts"));
        await File.WriteAllTextAsync(Path.Combine(released.FullName, "rpc-schema.json"), """{ "methods": { "gone.ping": {} } }""",
            TestContext.Current.CancellationToken);

        var result = await RunDotnetAsync(solutionDirectory, "build", "app", "--configuration", TestConfiguration, "--nologo");

        result.ExitCode.Should().Be(0, result.ToString());
        File.Exists(Path.Combine(projectDirectory, "exported", "rpc-schema.json")).Should().BeTrue();
        result.StandardOutput.Should().Contain("warning ELCON001: Operation 'gone.ping': It is gone.");
        Directory.EnumerateFileSystemEntries(solutionDirectory).Should().Equal(projectDirectory);
    }

    // Spec 0161 FR-005: of the OpenAPI documents only those of an HTTP API are contracts.
    [Fact]
    public async Task Spec0161_Tool_ListsWhatIsStoredAndTheDocumentsOfHttpApisAsContracts() {
        var root = FindRepositoryRoot();
        var projectDirectory = await CreateFixtureApplicationAsync(root, null, items: OpenApiReference(root),
            services: "builder.Services.AddElarionOpenApi(); builder.Services.AddSingleton<IBuildTimeDocument>(new Notes()); "
                      + "builder.Services.AddSingleton<Elarion.Abstractions.Contracts.IStoredContracts>(new Drafts());",
            routes: "app.MapGet(\"/status\", () => Results.NoContent());",
            types: """
                   public sealed class Notes : IBuildTimeDocument {
                       public string Path => "openapi/public.json";
                       public bool IsReleasedContract => true;
                       public async Task WriteAsync(IServiceProvider services, Stream destination, CancellationToken cancellationToken) =>
                           await destination.WriteAsync("{}"u8.ToArray(), cancellationToken);
                   }
                   public sealed class Drafts : Elarion.Abstractions.Contracts.IStoredContracts {
                       public IReadOnlyList<Elarion.Abstractions.Contracts.StoredContract> Contracts { get; } =
                           [new() { Kind = "drafts", Name = "invoice" }];
                   }
                   """);
        var build = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());
        var list = Path.Combine(projectDirectory, "contracts.txt");
        var schema = Path.Combine(projectDirectory, "rpc-schema.json");

        var result = await RunDotnetAsync(projectDirectory, GetToolPath(root),
            "--assembly", Path.Combine(projectDirectory, "bin", TestConfiguration, CurrentTargetFramework, "FixtureApp.dll"),
            "--output", schema, "--contract-list", list);

        result.ExitCode.Should().Be(0, result.ToString());
        File.Exists(Path.Combine(projectDirectory, "openapi", "v1.json")).Should().BeTrue();
        File.ReadAllLines(list).Should().Equal(
            $"rpc-schema.json\t{schema}", $"stored-schema.json\t{Path.Combine(projectDirectory, "stored-schema.json")}",
            $"openapi/public.json\t{Path.Combine(projectDirectory, "openapi", "public.json")}");
        // FR-007, FR-029: a store of the application's own is described, and not in the schema the client is made from.
        File.ReadAllText(Path.Combine(projectDirectory, "stored-schema.json")).Should().Contain("\"invoice\": {}");
        File.ReadAllText(schema).Should().NotContain("drafts");
    }

    [Fact]
    public async Task BuildTarget_WritesUiPackageSchemasDuringBuild() {
        var root = FindRepositoryRoot();
        var package = await PackSchemaGenerationPackageAsync(root);
        var projectDirectory = await CreateFixtureApplicationAsync(
            root,
            package,
            """
            <ElarionUiPackage Include="sample-web/package.json" />
            <ElarionUiPackage Include="other-web/" />
            """);
        var sampleFolder = WriteUiPackage(projectDirectory, "sample-web", MarkerFor("Sample"));
        var otherFolder = WriteUiPackage(projectDirectory, "other-web", MarkerFor("Other"));

        var result = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");

        result.ExitCode.Should().Be(0, result.ToString());
        MethodsOf(Path.Combine(projectDirectory, "rpc-schema.json")).Should().Equal("other.ping", "sample.ping");
        MethodsOf(Path.Combine(sampleFolder, "rpc-schema.json")).Should().Equal("sample.ping");
        MethodsOf(Path.Combine(otherFolder, "rpc-schema.json")).Should().Equal("other.ping");
    }

    // ADR-0215, spec 0063: a packaged module's NuGet package carries its built UI package as static web assets; a host
    // that references the package copies it into its web application, does not serve it, and checks its schema.
    [Fact]
    public async Task PackagedModule_CarriesItsUiPackage_AndTheHostCopiesServesNoneAndChecksIt() {
        var root = FindRepositoryRoot();
        var package = await PackSchemaGenerationPackageAsync(root);
        var module = await CreateModuleFixtureAsync(root, withDist: true);
        await WriteModuleSchemaAsync(root, ModuleWeb(module));
        await PackModuleFixtureAsync(module, package, package.Version);

        // FR-001, FR-002: the standard layout, the package's version, the published shape, no content files.
        var nupkg = Path.Combine(package.SourceDirectory, $"Fixture.Sample.{package.Version}.nupkg");
        using (var archive = System.IO.Compression.ZipFile.OpenRead(nupkg)) {
            archive.Entries.Select(static e => e.FullName).Where(static n => n.StartsWith("staticwebassets/", StringComparison.Ordinal))
                .Should().BeEquivalentTo(
                    "staticwebassets/elarion-ui/package.json",
                    "staticwebassets/elarion-ui/rpc-schema.json",
                    "staticwebassets/elarion-ui/dist/index.js",
                    "staticwebassets/elarion-ui/dist/nested/part.js");
            archive.Entries.Should().NotContain(static e => e.FullName.StartsWith("content", StringComparison.Ordinal));
            using var reader = new StreamReader(archive.GetEntry("staticwebassets/elarion-ui/package.json")!.Open());
            using var manifest = System.Text.Json.JsonDocument.Parse(await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
            manifest.RootElement.GetProperty("version").GetString().Should().Be(package.Version);
            manifest.RootElement.GetProperty("description").GetString().Should().Be("Its UI; it's packed; with semicolons");
            manifest.RootElement.TryGetProperty("devDependencies", out _).Should().BeFalse();
            manifest.RootElement.TryGetProperty("scripts", out _).Should().BeFalse();
            manifest.RootElement.GetProperty("elarion").GetProperty("module").GetString().Should().Be("Sample");
        }

        var host = await CreatePackagedModuleHostAsync(root, package, package.Version);
        var build = await RunDotnetAsync(host, "build", "--configuration", TestConfiguration, "--nologo");

        // FR-003: the copy, inside the web application; FR-005: none of it among the host's static web assets;
        // FR-006: the check passed.
        build.ExitCode.Should().Be(0, build.ToString());
        var copy = Path.Combine(host, "web", ".elarion", "ui-packages", "Fixture.Sample");
        File.Exists(Path.Combine(copy, "package.json")).Should().BeTrue(build.ToString());
        File.Exists(Path.Combine(copy, "rpc-schema.json")).Should().BeTrue();
        File.ReadAllText(Path.Combine(copy, "dist", "index.js")).Should().Contain("export const manifest");
        File.Exists(Path.Combine(copy, "dist", "nested", "part.js")).Should().BeTrue();
        File.ReadAllText(Path.Combine(host, "obj", TestConfiguration, CurrentTargetFramework, "staticwebassets.build.json"))
            .Should().NotContain("elarion-ui");
        build.StandardOutput.Should().Contain("matches module Sample");

        // The folder is the build's: a file the package no longer carries goes.
        var stale = Path.Combine(copy, "dist", "stale.js");
        File.WriteAllText(stale, "");
        var rebuild = await RunDotnetAsync(host, "build", "--configuration", TestConfiguration, "--nologo");
        rebuild.ExitCode.Should().Be(0, rebuild.ToString());
        File.Exists(stale).Should().BeFalse();

        // It refuses a folder that holds files it did not copy, and deletes none of them.
        var foreign = Path.Combine(host, "web");
        File.WriteAllText(Path.Combine(foreign, "keep.txt"), "the application's own");
        var refused = await RunDotnetAsync(host, "build", "--configuration", TestConfiguration, "--nologo",
            "-p:ElarionUiPackagesDirectory=web/");
        refused.ExitCode.Should().NotBe(0, refused.ToString());
        refused.StandardOutput.Should().Contain("holds files the build did not copy");
        File.Exists(Path.Combine(foreign, "keep.txt")).Should().BeTrue();

        // FR-006: a package whose UI package was generated from another schema of the module fails the host's build.
        var shippedSchema = Path.Combine(ModuleWeb(module), "rpc-schema.json");
        File.WriteAllText(shippedSchema, File.ReadAllText(shippedSchema).Replace("\"sample.ping\"", "\"sample.pong\""));
        var skewed = package.Version + ".2";
        await PackModuleFixtureAsync(module, package, skewed);
        var skewedHost = await CreatePackagedModuleHostAsync(root, package, skewed);
        var failed = await RunDotnetAsync(skewedHost, "build", "--configuration", TestConfiguration, "--nologo");
        failed.ExitCode.Should().NotBe(0, failed.ToString());
        failed.StandardOutput.Should().Contain("was built against another schema of module 'Sample'")
            .And.Contain("operation 'sample.ping' is in the host's schema and not in the UI package's");
    }

    // FR-002: a package of a module whose UI package was not built would carry no code.
    [Fact]
    public async Task PackagedModule_FailsToPackWhenItsUiPackageHasNotBeenBuilt() {
        var root = FindRepositoryRoot();
        var module = await CreateModuleFixtureAsync(root, withDist: false);

        var build = await RunDotnetAsync(module, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());
        var pack = await RunDotnetAsync(module, "pack", "--configuration", TestConfiguration, "--no-build", "--nologo",
            "--output", Path.Combine(module, "out"));

        pack.ExitCode.Should().NotBe(0, pack.ToString());
        pack.StandardOutput.Should().Contain("had nothing in dist/ when the project was built");
    }

    // A project that is not packable makes no package, so a UI package with no dist/ is no error: `dotnet pack` of a
    // solution reaches such projects (a sample's module, built without its UI package).
    [Fact]
    public async Task PackagedModule_ThatIsNotPackable_PacksWithoutItsUiPackageBuilt() {
        var root = FindRepositoryRoot();
        var module = await CreateModuleFixtureAsync(root, withDist: false);

        var build = await RunDotnetAsync(module, "build", "--configuration", TestConfiguration, "--nologo",
            "-p:IsPackable=false");
        build.ExitCode.Should().Be(0, build.ToString());
        var pack = await RunDotnetAsync(module, "pack", "--configuration", TestConfiguration, "--no-build", "--nologo",
            "-p:IsPackable=false", "--output", Path.Combine(module, "out"));

        pack.ExitCode.Should().Be(0, pack.ToString());
        Directory.Exists(Path.Combine(module, "out")).Should().BeFalse(pack.ToString());
    }

    // A module library that names a UI package to pack without the static web assets SDK is told what to add.
    [Fact]
    public async Task PackagedModule_RequiresTheStaticWebAssetsSdk() {
        var root = FindRepositoryRoot();
        var module = await CreateModuleFixtureAsync(root, withDist: true, staticWebAssetsSdk: false);

        var build = await RunDotnetAsync(module, "build", "--configuration", TestConfiguration, "--nologo");

        build.ExitCode.Should().NotBe(0, build.ToString());
        build.StandardOutput.Should().Contain("add <Sdk Name=\"Microsoft.NET.Sdk.StaticWebAssets\" /> to the project");
    }

    // A module suite: the module's library in src/, its UI package in web/ beside it, with built JavaScript in dist/ or
    // none, and a package.json with what a source tree has (scripts, devDependencies with a path that only resolves
    // there). Returns the library's folder; the UI package is ../../web from it.
    private static async Task<string> CreateModuleFixtureAsync(string root, bool withDist, bool staticWebAssetsSdk = true) {
        var suite = Path.Combine(Path.GetTempPath(), $"elarion-module-fixture-{Guid.NewGuid():N}");
        var directory = Path.Combine(suite, "src", "Fixture.Sample");
        var web = Path.Combine(suite, "web");
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(web);
        var sdk = staticWebAssetsSdk ? """<Sdk Name="Microsoft.NET.Sdk.StaticWebAssets" />""" : "";
        await File.WriteAllTextAsync(Path.Combine(directory, "Fixture.Sample.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              {{sdk}}
              <PropertyGroup>
                <TargetFramework>{{CurrentTargetFramework}}</TargetFramework>
                <PackageId>Fixture.Sample</PackageId>
              </PropertyGroup>
              <ItemGroup>
                <ElarionUiPackage Include="../../web/package.json" />
              </ItemGroup>
              <Import Project="{{Path.Combine(root, "src", "Elarion", "buildTransitive", "Elarion.targets")}}" />
            </Project>
            """, Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(directory, "Module.cs"), "namespace Fixture.Sample; public static class Module { }", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(web, "package.json"), """
            {
              "name": "@fixture/sample",
              "version": "0.0.0",
              "description": "Its UI; it's packed; with semicolons",
              "type": "module",
              "elarion": {
                "module": "Sample"
              },
              "exports": {
                ".": {
                  "import": "./dist/index.js"
                }
              },
              "scripts": {
                "build": "tsc -p tsconfig.json"
              },
              "peerDependencies": {
                "react": ">=19"
              },
              "devDependencies": {
                "@swimmesberger/elarion-contributions": "file:../../../src/elarion-contributions"
              }
            }
            """, Encoding.UTF8);
        if (withDist) {
            Directory.CreateDirectory(Path.Combine(web, "dist", "nested"));
            await File.WriteAllTextAsync(Path.Combine(web, "dist", "index.js"), "export const manifest = { name: \"Sample\" }\n", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(web, "dist", "nested", "part.js"), "export const part = 1\n", Encoding.UTF8);
        }

        return directory;
    }

    private static string ModuleWeb(string module) => Path.GetFullPath(Path.Combine(module, "..", "..", "web"));

    // The schema the module's UI package was generated from: the export of module Sample by a host that composes it.
    private static async Task WriteModuleSchemaAsync(string root, string uiPackageFolder) {
        var projectDirectory = await CreateFixtureApplicationAsync(root, null);
        var build = await RunDotnetAsync(projectDirectory, "build", "--configuration", TestConfiguration, "--nologo");
        build.ExitCode.Should().Be(0, build.ToString());
        var export = await RunDotnetAsync(projectDirectory, GetToolPath(root),
            "--assembly", Path.Combine(projectDirectory, "bin", TestConfiguration, CurrentTargetFramework, "FixtureApp.dll"),
            "--output", Path.Combine(projectDirectory, "rpc-schema.json"),
            "--ui-package", uiPackageFolder);
        export.ExitCode.Should().Be(0, export.ToString());
    }

    private static async Task PackModuleFixtureAsync(string module, PackedPackage package, string version) {
        var build = await RunDotnetAsync(module, "build", "--configuration", TestConfiguration, "--nologo", $"-p:Version={version}");
        build.ExitCode.Should().Be(0, build.ToString());
        var pack = await RunDotnetAsync(module, "pack", "--configuration", TestConfiguration, "--no-build", "--nologo",
            $"-p:Version={version}", "--output", package.SourceDirectory);
        pack.ExitCode.Should().Be(0, pack.ToString());
    }

    // A host that references the module's package and copies UI packages into web/.elarion/ui-packages/.
    private static Task<string> CreatePackagedModuleHostAsync(string root, PackedPackage package, string moduleVersion) {
        return CreateFixtureApplicationAsync(
            root,
            package,
            $"""<PackageReference Include="Fixture.Sample" Version="{moduleVersion}" />""",
            "<ElarionUiPackagesDirectory>web/.elarion/ui-packages/</ElarionUiPackagesDirectory>",
            $"""<Import Project="{Path.Combine(root, "src", "Elarion.AspNetCore", "buildTransitive", "Elarion.AspNetCore.targets")}" />""");
    }

    private static string MarkerFor(string module) {
        return $$"""{ "name": "@app/{{module.ToLowerInvariant()}}", "private": true, "elarion": { "module": "{{module}}" } }""";
    }

    // A UI package folder, with the given package.json or none.
    private static string WriteUiPackage(string directory, string name, string? packageJson) {
        var folder = Path.Combine(directory, name);
        Directory.CreateDirectory(folder);
        if (packageJson is not null) File.WriteAllText(Path.Combine(folder, "package.json"), packageJson);

        return folder;
    }

    private static IReadOnlyList<string> MethodsOf(string schemaPath) {
        using var schema = System.Text.Json.JsonDocument.Parse(File.ReadAllText(schemaPath));
        return schema.RootElement.GetProperty("methods").EnumerateObject().Select(static m => m.Name).ToList();
    }

    private static async Task<string> CreateFixtureApplicationAsync(
        string root,
        PackedPackage? package,
        string? items = null,
        string? properties = null,
        string? imports = null,
        string? services = null,
        string? routes = null,
        string? types = null) {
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
                            {{properties}}
                          </PropertyGroup>
                          <ItemGroup>
                            <ProjectReference Include="{{Path.Combine(root, "src", "Elarion.AspNetCore", "Elarion.AspNetCore.csproj")}}" />
                            {{packageReference}}
                            {{items}}
                          </ItemGroup>
                          {{imports}}
                        </Project>
                        """;

        var program = """
                      using Elarion.Abstractions;
                      using Elarion.Abstractions.Dispatch;
                      using Elarion.Abstractions.Serialization;
                      using Elarion.AspNetCore;

                      var builder = WebApplication.CreateSlimBuilder(args);
                      builder.Services.ConfigureElarionJson(static o => o.EnableReflectionFallback = true);
                      builder.Services.AddSingleton(new OperationDispatcher()
                          .MapDelegate<PingRequest, PingResponse>(
                              "sample.ping",
                              (request, _, _) => ValueTask.FromResult<Result<PingResponse>>(new PingResponse(request.Message)),
                              OperationTransports.Rpc,
                              client: new OperationClientMetadata { Module = "Sample" })
                          .MapDelegate<PingRequest, PingResponse>(
                              "other.ping",
                              (request, _, _) => ValueTask.FromResult<Result<PingResponse>>(new PingResponse(request.Message)),
                              OperationTransports.Rpc,
                              client: new OperationClientMetadata { Module = "Other" })
                          .Freeze());
                      builder.Services.AddElarionOperations();
                      // Work that needs infrastructure belongs in a hosted service: the export starts none.
                      builder.Services.AddHostedService<NeedsInfrastructure>();
                      // SERVICES

                      var app = builder.Build();
                      // ROUTES

                      // Code between Build and Run runs under the export: the prefix it maps is what the schema says.
                      app.MapElarionOperations("/api");
                      // What the generated mapping of an [HttpEndpoint] that is not an operation attaches (ADR-0219).
                      app.MapGroup("/files").MapGet("/{id:int}", () => "file").WithMetadata(new HttpEndpointContract {
                          Name = "sample.download", Verb = HttpVerb.Get, Route = "/{id:int}", RequestType = typeof(DownloadRequest),
                          AnswersFile = true, Client = new OperationClientMetadata { Module = "Sample" },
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

        program = program.Replace("// SERVICES", services ?? "", StringComparison.Ordinal)
            .Replace("// ROUTES", routes ?? "", StringComparison.Ordinal) + Environment.NewLine + types;
        await File.WriteAllTextAsync(Path.Combine(projectDirectory, "FixtureApp.csproj"), project, Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(projectDirectory, "Program.cs"), program, Encoding.UTF8);

        return projectDirectory;
    }

    // The default document and an HTTP API's, as the package's defaults add them (ADR-0233).
    private const string OpenApiServices = """
                                           builder.Services.AddElarionOpenApi();
                                           builder.Services.AddElarionOpenApi("public-v1",
                                               static options => options.ShouldInclude = static d => d.GroupName == "public-v1");
                                           """;

    private const string OpenApiRoutes = """
                                         app.MapGet("/status", () => Results.NoContent());
                                         app.MapGet("/api/v1/notes", () => Results.NoContent()).WithGroupName("public-v1");
                                         """;

    private static string OpenApiReference(string root) {
        return $"""<ProjectReference Include="{Path.Combine(root, "src", "Elarion.AspNetCore.OpenApi", "Elarion.AspNetCore.OpenApi.csproj")}" />""";
    }

    private static IReadOnlyList<string> PathsOf(string documentPath) {
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(documentPath));
        return document.RootElement.GetProperty("paths").EnumerateObject().Select(static path => path.Name).ToList();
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

    private static Task<CommandResult> RunDotnetAsync(string workingDirectory, params string[] arguments) {
        return RunDotnetAsync(workingDirectory, null, arguments);
    }

    private static async Task<CommandResult> RunDotnetAsync(string workingDirectory, (string Name, string Value)? setting,
        string[] arguments) {
        var startInfo = new ProcessStartInfo("dotnet") {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        if (setting is { } set) startInfo.Environment[set.Name] = set.Value;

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
