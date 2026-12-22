using AwesomeAssertions;
using Elarion.AspNetCore.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Server;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// Spec 0077 (ADR-0234): the MCP server of a host compiled by the real generators serves the operations its tool
/// selection chooses, and the start fails without a selection or with one that names what the composition does not
/// declare.
/// </summary>
public sealed class McpToolSelectionTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Source =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;

        namespace Shop.Billing {
            [AppModule("Billing")]
            public static class BillingModule { }

            public sealed record Invoices(int Count);

            [Operation("invoices.list")]
            [AllowAnonymous]
            public sealed class ListInvoices : IHandler<ListInvoices.Query, Result<Invoices>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Invoices>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Invoices>>(new Invoices(0));
            }

            [Operation("invoices.purge")]
            [AllowAnonymous]
            public sealed class PurgeInvoices : IHandler<PurgeInvoices.Command, Result<Invoices>> {
                public sealed record Command : ICommand;
                public ValueTask<Result<Invoices>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Invoices>>(new Invoices(0));
            }

            // The module never offers it to MCP.
            [Operation("invoices.export", Transports = OperationTransports.Rpc)]
            [AllowAnonymous]
            public sealed class ExportInvoices : IHandler<ExportInvoices.Query, Result<Invoices>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Invoices>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Invoices>>(new Invoices(0));
            }
        }

        namespace Shop.Notes {
            [AppModule("Notes")]
            public static class NotesModule { }

            public sealed record Notes(int Count);

            [Operation("notes.list")]
            [ClientTag("assistant", "true")]
            [AllowAnonymous]
            public sealed class ListNotes : IHandler<ListNotes.Query, Result<Notes>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Notes>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Notes>>(new Notes(0));
            }
        }

        namespace Shop.Reports {
            [AppModule("Reports")]
            public static class ReportsModule { }

            public sealed record Report(string Title);

            [Operation("reports.weekly")]
            [ClientTag("assistant", "true")]
            [AllowAnonymous]
            public sealed class WeeklyReport : IHandler<WeeklyReport.Query, Result<Report>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Report>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Report>>(new Report("week"));
            }
        }
        """;

    // One host for every test: its UseMcp runs the selection a test puts into the builder's properties.
    private static readonly Lazy<Func<Action<WebApplicationBuilder>, WebApplication>> Host =
        new(static () => CompiledWebApplication.Compile(
            "McpToolSelection", Source,
            """elarion.UseInMemory().UseMcp(mcp => ((System.Action<Elarion.AspNetCore.Mcp.ElarionMcpOptions>)((Microsoft.Extensions.Hosting.IHostApplicationBuilder)builder).Properties["mcp"])(mcp))""",
            """[assembly: Elarion.Abstractions.Modules.SwitchableModules("Reports")]"""));

    [Fact]
    public async Task Spec0077_AHostChoosesAModulesOperations_AndLeavesOneOut() {
        await using var app = await StartAsync(static mcp => mcp.Module("Billing").Except("invoices.purge"));

        Tools(app).Should().Equal("invoices_list");
    }

    [Fact]
    public async Task Spec0077_FR005_AHostThatServesMcpWithoutASelection_FailsItsStart() {
        await using var app = Build(static _ => { });

        var act = () => app.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*chooses none*UseMcp*Module*Tag*Operations*");
    }

    [Theory]
    [InlineData("except", "*'invoices.purg'*")]
    [InlineData("module", "*'Biling'*")]
    public async Task Spec0077_FR007_AMisspelledNameInTheSelection_FailsTheStart(string kind, string message) {
        await using var app = Build(kind == "except"
            ? static mcp => mcp.Module("Billing").Except("invoices.purg")
            : static mcp => mcp.Module("Biling"));

        var act = () => app.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(message);
    }

    [Fact]
    public async Task Spec0077_FR009_AnOperationTheModuleWithholdsFromMcp_IsNoTool_AndNamingItFailsTheStart() {
        await using (var app = await StartAsync(static mcp => mcp.Module("Billing")))
            Tools(app).Should().NotContain("invoices_export");

        await using var named = Build(static mcp => mcp.Operations("invoices.export"));
        var act = () => named.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*'invoices.export'*exclude Mcp*");
    }

    [Fact]
    public async Task Spec0077_FR008_AModuleSwitchedOffByConfiguration_StillCountsAsDeclared() {
        await using var app = await StartAsync(
            static mcp => mcp.Module("Billing").Module("Reports"),
            static builder => builder.Configuration["Modules:Reports:Enabled"] = "false");

        Tools(app).Should().Equal("invoices_list", "invoices_purge");
    }

    [Fact]
    public async Task Spec0077_AHostChoosesOperationsByClientTag() {
        await using var app = await StartAsync(static mcp => mcp.Tag("assistant"));

        Tools(app).Should().Equal("notes_list", "reports_weekly");
    }

    private static WebApplication Build(Action<ElarionMcpOptions> selection, Action<WebApplicationBuilder>? configure = null) {
        return Host.Value(builder => {
            builder.WebHost.UseTestServer();
            ((IHostApplicationBuilder)builder).Properties["mcp"] = selection;
            configure?.Invoke(builder);
        });
    }

    private static async Task<WebApplication> StartAsync(
        Action<ElarionMcpOptions> selection, Action<WebApplicationBuilder>? configure = null) {
        var app = Build(selection, configure);
        await app.StartAsync(Ct);
        return app;
    }

    private static IEnumerable<string> Tools(WebApplication app) {
        return app.Services.GetServices<McpServerTool>().Select(static tool => tool.ProtocolTool.Name)
            .Order(StringComparer.Ordinal).ToList();
    }
}
