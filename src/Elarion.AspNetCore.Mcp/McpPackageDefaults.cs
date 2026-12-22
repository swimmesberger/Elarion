using System.Reflection;
using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.JsonRpc.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.AspNetCore.Mcp.McpPackageDefaults")]

namespace Elarion.AspNetCore.Mcp;

/// <summary>
/// The default registration of <c>Elarion.AspNetCore.Mcp</c> (ADR-0152): the MCP server over the host's handler
/// dispatcher, registered when a composed module has an operation that may be on MCP, with the options <c>UseMcp</c>
/// set, and its endpoint mapped by <c>app.MapElarion()</c>. The server is named like the application unless the host
/// names it. It serves the operations the host's tool selection chooses; a host that chooses none, or whose selection
/// names what the composition does not declare, fails its start (ADR-0234).
/// </summary>
public sealed class McpPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    /// <remarks>Called by the generated composition of every host that references this package; an application does
    /// not call it.</remarks>
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        var metadata = elarion.Services
            .LastOrDefault(static descriptor => descriptor.ServiceType == typeof(IRpcMcpMetadataSource))
            ?.ImplementationInstance as IRpcMcpMetadataSource;
        if (metadata is null || !ElarionMcpServiceExtensions.McpMethods(metadata).Any())
            return;

        var options = elarion.Options<ElarionMcpOptions>();
        if (string.IsNullOrWhiteSpace(options.ServerName))
            options.ServerName = elarion.Environment.ApplicationName;

        // Refused at start rather than here, so the host builds and the message comes from where every start check's does.
        var refusal = options.Tools.IsEmpty
            ? ElarionMcpServiceExtensions.NoSelection
            : options.Tools.Check(metadata.Declarations, OperationTransports.Mcp, "The MCP tool selection");
        if (refusal is not null) {
            elarion.CheckAtStart(_ => refusal);
            return;
        }

        elarion.Services.AddElarionMcp(metadata, target => Copy(options, target));
        elarion.Services.AddSingleton<IElarionEndpointContributor, McpEndpointContributor>();
    }

    private static void Copy(ElarionMcpOptions source, ElarionMcpOptions target) {
        target.ServerName = source.ServerName;
        target.ServerVersion = source.ServerVersion;
        target.EndpointPath = source.EndpointPath;
        target.ToolNameTransform = source.ToolNameTransform;
        target.IncludeErrorDetails = source.IncludeErrorDetails;
        target.Tools = source.Tools;
    }

    private sealed class McpEndpointContributor : IElarionEndpointContributor {
        public void Map(IEndpointRouteBuilder endpoints) {
            endpoints.MapElarionMcp();
        }
    }
}
