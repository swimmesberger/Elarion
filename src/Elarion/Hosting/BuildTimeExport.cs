using System.Reflection;

namespace Elarion.Hosting;

/// <summary>
/// Tells startup code that the application runs under a build-time export rather than on its own (ADR-0236). Both
/// exporters run the application's entry point until its host has started: Elarion's (<c>ElarionGenerateSchema</c>),
/// which writes the schema and the OpenAPI documents from a host that runs no hosted service, and Microsoft's
/// <c>GetDocument.Insider</c> (<c>OpenApiGenerateDocuments</c>), which runs all of them.
/// </summary>
/// <example>
/// Work between <c>builder.Build()</c> and <c>app.Run()</c> that needs infrastructure runs only outside an export:
/// <code>
/// var app = builder.Build();
///
/// if (!BuildTimeExport.IsRunning)
///     await app.Services.GetRequiredService&lt;IStartupTask&gt;().RunAsync();
/// </code>
/// </example>
public static class BuildTimeExport {
    /// <summary>The environment variable Elarion's export sets to <c>true</c> while it runs the application.</summary>
    public const string EnvironmentVariable = "ELARION_BUILD_EXPORT";

    /// <summary>The entry assembly of Elarion's export.</summary>
    public const string ElarionEntryAssemblyName = "dotnet-elarion-getrpcschema";

    /// <summary>The entry assembly of Microsoft's build-time OpenAPI export.</summary>
    public const string MicrosoftEntryAssemblyName = "GetDocument.Insider";

    /// <summary>
    /// Whether the process runs the application only to export its contracts, under Elarion's export or under
    /// Microsoft's.
    /// </summary>
    public static bool IsRunning =>
        string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "true", StringComparison.OrdinalIgnoreCase)
        || Assembly.GetEntryAssembly()?.GetName().Name is ElarionEntryAssemblyName or MicrosoftEntryAssemblyName;
}
