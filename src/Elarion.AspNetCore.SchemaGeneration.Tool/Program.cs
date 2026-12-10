using System.Text;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Features;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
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
        await loader.RunAsync(options.ApplicationArguments, async host => {
            var services = host.Services;
            var registry = services.GetService<HandlerDispatcher>()
                           ?? throw new InvalidOperationException(
                               "The application registered no HandlerDispatcher: compose it with builder.AddElarion().");
            var jsonOptions = services.GetService<IElarionJsonSerialization>()?.Options;

            // Capability vocabulary (ADR-0032): each optional, resolved from the app's own registrations. Absent, the
            // schema carries no block for it.
            var exportOptions = new OperationSchemaExportOptions {
                ClientCapabilities = services.GetService<ClientCapabilityManifest>(),
                FeatureFlags = services.GetService<IFeatureFlagCatalog>(),
                PermissionCatalog = services.GetService<IPermissionCatalog>(),
                ClientEventTopics = services.GetService<ClientEventTopicManifest>(),
                // ADR-0100: the enabled modules' [ClientConstants], and each method's handler type, whose
                // [RequestPreset] fields and sort map the export reads.
                ClientConstants = services.GetService<IEnumerable<ModuleClientConstants>>()?.ToList(),
                HandlerTypes = ResolveHandlerTypes(registry, services),
                // ADR-0161: where the host mapped the operations, the generated client's default URL.
                Prefix = OperationPrefix(services),
                // ADR-0162: one module's operations and vocabulary, for the module's own client.
                Module = options.Module
            };

            var schemaJson = OperationSchemaExporter.Generate(registry, jsonOptions, exportOptions);
            count = registry.RoutesFor(Elarion.Abstractions.HandlerTransports.Rpc)
                .Count(route => options.Module is null || route.Client?.Module == options.Module);
            await File.WriteAllTextAsync(outputPath, schemaJson, new UTF8Encoding(false));
        });

        if (fileListPath is not null) {
            var fileListDirectory = Path.GetDirectoryName(fileListPath);
            if (!string.IsNullOrWhiteSpace(fileListDirectory)) Directory.CreateDirectory(fileListDirectory);

            await File.WriteAllTextAsync(fileListPath, outputPath + Environment.NewLine, Encoding.UTF8);
        }

        Console.WriteLine($"Elarion operation schema written to {outputPath} ({count} operations)");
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

    // Each handler registers its HandlerMetadata keyed by its request type; a hand-wired route has none.
    private static Dictionary<Type, Type>? ResolveHandlerTypes(HandlerDispatcher registry, IServiceProvider services) {
        if (services is not IKeyedServiceProvider keyed) return null;

        var handlerTypes = new Dictionary<Type, Type>();
        foreach (var route in registry.AllRoutes)
            if (keyed.GetKeyedService(typeof(HandlerMetadata), route.RequestType) is HandlerMetadata metadata)
                handlerTypes[route.RequestType] = metadata.HandlerType;

        return handlerTypes;
    }
}
