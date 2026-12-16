using System.Text;
using Elarion.AspNetCore;
using Elarion.Schema;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace Acme.Module.Tests;

/// <summary>
/// The schema test: the module's schema, its operations, its HTTP endpoints and its capability vocabulary as the
/// reference host composes them, is <c>web/rpc-schema.json</c>, the input of the UI package's client (<c>npm run
/// gen:rpc</c>, which its build runs first). It needs no database: the host is built and mapped, not started.
/// </summary>
public sealed class SchemaTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheUiPackagesSchema_IsTheModulesSchema() {
        await using var host = ReferenceHost.Compose("Host=unused").Build();
        // Mapped, not started: an [HttpEndpoint] that is not an operation is exported from its route.
        host.UseElarion();
        host.MapElarion();
        // LF and a final line feed on every operating system, so two runs write the same bytes.
        var schema = OperationSchemaExporter.Generate(host.Services, new OperationSchemaExportOptions {
                Module = "TemplateModule",
                HttpEndpoints = HttpEndpointContracts.Read(host)
            })
            .ReplaceLineEndings("\n") + "\n";
        var path = SchemaPath();

        // A new module has nothing to compare with yet: the file is written and the test passes.
        var existing = File.Exists(path) ? await File.ReadAllTextAsync(path, Ct) : null;
        if (existing == schema) return;

        await File.WriteAllTextAsync(path, schema, new UTF8Encoding(false), Ct);
        if (existing is not null)
            Assert.Fail($"{path} did not match the module's operations and is rewritten: commit it, and build the UI " +
                        "package (or run npm run gen:rpc in web/) to regenerate its client.");
    }

    // The test runs from the build output below the module's folder; the UI package is the web/ folder beside tests/.
    private static string SchemaPath() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "web", "package.json")))
                return Path.Combine(directory.FullName, "web", "rpc-schema.json");
        }

        throw new InvalidOperationException($"No web/package.json above {AppContext.BaseDirectory}: the schema test runs from the module's folder.");
    }
}
