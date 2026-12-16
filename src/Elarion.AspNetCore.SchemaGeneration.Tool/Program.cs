using System.Text;
using Elarion.Abstractions.Dispatch;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Elarion.Schema;

namespace Elarion.AspNetCore.SchemaGeneration.Tool;

internal static class Program {
    public static async Task<int> Main(string[] args) {
        try {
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

        if (!File.Exists(assemblyPath))
            throw new FileNotFoundException($"Application assembly '{assemblyPath}' does not exist.", assemblyPath);

        var outputDirectory = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new InvalidOperationException($"Schema output path '{outputPath}' does not include a directory.");

        Directory.CreateDirectory(outputDirectory);

        using var environment = SchemaGenerationEnvironment.Apply(options.EnvironmentName, outputPath);
        using var loader = new ApplicationHostLoader(assemblyPath);
        var count = 0;
        var endpointCount = 0;
        await loader.RunAsync(options.ApplicationArguments, async host => {
            var services = host.Services;
            var httpEndpoints = services.GetService<EndpointDataSource>() is { } mapped ? HttpEndpointContracts.Read(mapped) : [];
            // The vocabulary and the handler types are the host's (OperationSchemaExporter reads them from its
            // services); the prefix and the HTTP endpoints are read here, where the ASP.NET endpoints are known
            // (ADR-0161, ADR-0214), and the module filter is the caller's (ADR-0162).
            var exportOptions = new OperationSchemaExportOptions {
                Prefix = OperationPrefix(services),
                HttpEndpoints = httpEndpoints,
                Module = options.Module
            };

            var schemaJson = OperationSchemaExporter.Generate(services, exportOptions);
            // Generate resolved the dispatcher already; it is a singleton, so this is the same instance.
            count = services.GetRequiredService<HandlerDispatcher>().RoutesFor(Elarion.Abstractions.HandlerTransports.Rpc)
                .Count(route => options.Module is null || route.Client?.Module == options.Module);
            endpointCount = httpEndpoints.Where(endpoint => options.Module is null || endpoint.Client?.Module == options.Module)
                .DistinctBy(static endpoint => endpoint.Name).Count();
            await File.WriteAllTextAsync(outputPath, schemaJson, new UTF8Encoding(false));
        });

        if (fileListPath is not null) {
            var fileListDirectory = Path.GetDirectoryName(fileListPath);
            if (!string.IsNullOrWhiteSpace(fileListDirectory)) Directory.CreateDirectory(fileListDirectory);

            await File.WriteAllTextAsync(fileListPath, outputPath + Environment.NewLine, Encoding.UTF8);
        }

        Console.WriteLine($"Elarion operation schema written to {outputPath} ({count} operations"
                          + (endpointCount > 0 ? $", {endpointCount} HTTP endpoints)" : ")"));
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
