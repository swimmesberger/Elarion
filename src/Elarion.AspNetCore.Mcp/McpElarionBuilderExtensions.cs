using Elarion.Abstractions.Hosting;
using Elarion.AspNetCore.Mcp;

// The composition entry's options live beside IHostApplicationBuilder, so they are in scope wherever the host composes.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>The MCP option of the composition entry (ADR-0152).</summary>
public static class McpElarionBuilderExtensions {
    /// <summary>
    /// Configures the MCP server, for example <c>mcp =&gt; mcp.ServerName = "Billing"</c>. Without it the server is named
    /// like the application; the server exists whenever a composed module has an MCP operation.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="configure">The server's options.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UseMcp(this IElarionBuilder elarion, Action<ElarionMcpOptions> configure) {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentNullException.ThrowIfNull(configure);
        configure(elarion.Options<ElarionMcpOptions>());
        return elarion;
    }
}
