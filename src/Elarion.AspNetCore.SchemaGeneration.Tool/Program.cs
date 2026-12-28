using System.Text;
using Elarion.Abstractions.Dispatch;
using Elarion.AspNetCore;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Elarion.Schema;
using Elarion.Schema.Contracts;

namespace Elarion.AspNetCore.SchemaGeneration.Tool;

internal static class Program {
    public static async Task<int> Main(string[] args) {
        try {
            if (args is [ContractCommand.Compare or ContractCommand.Accept, ..]) return ContractCommand.Run(args);

            var options = CommandLineOptions.Parse(args);
            if (options.ShowHelp) {
                Console.WriteLine(CommandLineOptions.HelpText);
                return 0;
            }

            await GenerateAsync(options);
            return 0;
        }
        catch (CommandLineException ex) {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(CommandLineOptions.HelpText);
            return 2;
        }
        catch (Exception ex) {
            Console.Error.WriteLine($"error ELARIONRPCGEN: {ex.Message}");
            return 1;
        }
    }

    private static async Task GenerateAsync(CommandLineOptions options) {
        var assemblyPath = Path.GetFullPath(options.AssemblyPath);
        var outputPath = Path.GetFullPath(options.OutputPath);
        var fileListPath = options.FileListPath is null ? null : Path.GetFullPath(options.FileListPath);
        // Read before the host is loaded: a folder without its marker fails without starting the application. A module
        // has one UI package, whether the application writes its schema or checks a copy's.
        var allUiPackages = UiPackage.ReadAll([.. options.UiPackages, .. options.CheckedUiPackages]);
        var uiPackages = allUiPackages.Take(options.UiPackages.Count).ToList();
        var checkedUiPackages = allUiPackages.Skip(options.UiPackages.Count).ToList();

        if (!File.Exists(assemblyPath))
            throw new FileNotFoundException($"Application assembly '{assemblyPath}' does not exist.", assemblyPath);

        var outputDirectory = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new InvalidOperationException($"Schema output path '{outputPath}' does not include a directory.");

        Directory.CreateDirectory(outputDirectory);
        var documentsDirectory = options.DocumentsPath is null ? outputDirectory : Path.GetFullPath(options.DocumentsPath);

        using var environment = SchemaGenerationEnvironment.Apply(options.EnvironmentName);
        using var loader = new ApplicationHostLoader(assemblyPath);
        var written = new List<(string Path, string Json, int Count, int EndpointCount)>(1 + uiPackages.Count);
        var documents = new List<(string Path, byte[] Content)>();
        var contracts = new List<ContractFile> { new(ReleasedContracts.OperationsFile, outputPath) };
        await loader.RunAsync(options.ApplicationArguments, async host => {
            var services = host.Services;
            var httpEndpoints = services.GetService<EndpointDataSource>() is { } mapped ? HttpEndpointContracts.Read(mapped) : [];
            // The vocabulary and the handler types are the host's (OperationSchemaExporter reads them from its
            // services); the prefix and the HTTP endpoints are read here, where the ASP.NET endpoints are known
            // (ADR-0161, ADR-0219), and the module filter is the caller's (ADR-0162).
            var prefix = OperationPrefix(services);
            var schemaJson = OperationSchemaExporter.Generate(services, new OperationSchemaExportOptions {
                Prefix = prefix,
                HttpEndpoints = httpEndpoints,
                Module = options.Module,
                ModulePackages = PackagedModules.Read(services, assemblyPath)
            });
            written.Add((outputPath, schemaJson, CountOperations(services, options.Module),
                CountEndpoints(httpEndpoints, options.Module)));

            // Each UI package's module schema comes from the same host, so the application starts once (ADR-0214).
            foreach (var package in uiPackages)
                written.Add((package.SchemaPath, ModuleSchema(services, prefix, httpEndpoints, package),
                    CountOperations(services, package.Module), CountEndpoints(httpEndpoints, package.Module)));

            // A copied UI package was built against its module's schema; the host composes the module as the package
            // carries it, so the two must agree (ADR-0215). Checked before anything is written: a failed check leaves the
            // outputs as they were, and the next build checks again.
            foreach (var package in checkedUiPackages)
                UiPackageSchemaCheck.Check(package, ModuleSchema(services, prefix, httpEndpoints, package));

            // What the application stores, for the comparison with the last release only: no client reads it (ADR-0315).
            var storedPath = DocumentPath(documentsDirectory, ReleasedContracts.StoredFile);
            documents.Add((storedPath, Encoding.UTF8.GetBytes(StoredContractSchemaExporter.Generate(services, PackagedModules.ByAssembly(services)))));
            contracts.Add(new ContractFile(ReleasedContracts.StoredFile, storedPath));

            // The documents the host registers, OpenAPI's among them, come from the same inert start (ADR-0236). Those of
            // the HTTP APIs are compared with the last release.
            foreach (var document in services.GetServices<IBuildTimeDocument>()) {
                var path = DocumentPath(documentsDirectory, document.Path);
                if (documents.Any(written => string.Equals(written.Path, path, StringComparison.Ordinal)))
                    throw new InvalidOperationException($"Two documents of the host are written to '{document.Path}'.");

                documents.Add((path, await WriteDocumentAsync(services, document)));
                if (document.IsHttpApi) contracts.Add(new ContractFile(document.Path, path));
            }
        });

        foreach (var (path, json, _, _) in written)
            await File.WriteAllTextAsync(path, json, new UTF8Encoding(false));
        foreach (var (path, content) in documents) {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, content);
        }

        if (fileListPath is not null) {
            var fileListDirectory = Path.GetDirectoryName(fileListPath);
            if (!string.IsNullOrWhiteSpace(fileListDirectory)) Directory.CreateDirectory(fileListDirectory);

            await File.WriteAllLinesAsync(fileListPath,
                written.Select(static file => file.Path).Concat(documents.Select(static document => document.Path)), Encoding.UTF8);
        }

        if (options.ContractListPath is not null) ContractCommand.WriteList(Path.GetFullPath(options.ContractListPath), contracts);

        foreach (var (path, _, count, endpointCount) in written)
            Console.WriteLine($"Elarion operation schema written to {path} ({count} operations"
                              + (endpointCount > 0 ? $", {endpointCount} HTTP endpoints)" : ")"));
        foreach (var (path, _) in documents)
            Console.WriteLine($"Elarion document written to {path}");
        foreach (var package in checkedUiPackages)
            Console.WriteLine($"Elarion UI package {package.Folder} matches module {package.Module}");
    }

    // A document's path is relative and stays below the documents directory, whichever package named it.
    private static string DocumentPath(string documentsDirectory, string path) {
        var full = Path.GetFullPath(Path.Combine(documentsDirectory, path));
        if (Path.IsPathRooted(path) || !full.StartsWith(Path.TrimEndingDirectorySeparator(documentsDirectory) + Path.DirectorySeparatorChar,
                StringComparison.Ordinal))
            throw new InvalidOperationException($"Document '{path}': the path must be relative and stay below the documents folder.");

        return full;
    }

    // Held in memory: nothing is written unless the schema and every document were produced.
    private static async Task<byte[]> WriteDocumentAsync(IServiceProvider services, IBuildTimeDocument document) {
        using var content = new MemoryStream();
        try {
            // The export runs to its end: the process has no cancellation of its own, and stopping halfway writes nothing.
            await document.WriteAsync(services, content, CancellationToken.None);
        }
        catch (Exception ex) {
            throw new InvalidOperationException($"Document '{document.Path}': {ex.Message}", ex);
        }

        return content.ToArray();
    }

    private static string ModuleSchema(IServiceProvider services, string? prefix,
        IReadOnlyList<HttpEndpointContract> httpEndpoints, UiPackage package) {
        try {
            return OperationSchemaExporter.Generate(services, new OperationSchemaExportOptions {
                Prefix = prefix,
                HttpEndpoints = httpEndpoints,
                Module = package.Module
            });
        }
        catch (InvalidOperationException ex) {
            throw new InvalidOperationException($"UI package '{package.Folder}': {ex.Message}", ex);
        }
    }

    // Generate resolved the dispatcher already; it is a singleton, so this is the same instance.
    private static int CountOperations(IServiceProvider services, string? module) {
        return services.GetRequiredService<OperationDispatcher>().RoutesFor(Elarion.Abstractions.OperationTransports.Rpc)
            .Count(route => module is null || route.Client?.Module == module);
    }

    private static int CountEndpoints(IReadOnlyList<HttpEndpointContract> httpEndpoints, string? module) {
        return httpEndpoints.Where(endpoint => module is null || endpoint.Client?.Module == module)
            .DistinctBy(static endpoint => endpoint.Name).Count();
    }

    /// <summary>
    /// The path the operations are mapped at, read from the routes of their endpoints, so a group the host mapped them
    /// under counts: the route of an operation's endpoint is the prefix, a slash and the operation name.
    /// </summary>
    private static string? OperationPrefix(IServiceProvider services) {
        if (services.GetService<EndpointDataSource>() is not { } endpoints) return null;

        foreach (var endpoint in endpoints.Endpoints.OfType<RouteEndpoint>()) {
            if (endpoint.Metadata.GetMetadata<ElarionOperationEndpointMetadata>() is not { } operation) continue;

            var route = endpoint.RoutePattern.RawText ?? string.Empty;
            var suffix = "/" + operation.Operation;
            if (route.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return route[..^suffix.Length];
        }

        return null;
    }
}
