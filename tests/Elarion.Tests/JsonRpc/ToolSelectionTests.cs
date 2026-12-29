using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.JsonRpc.Mcp;
using Xunit;

namespace Elarion.Tests.JsonRpc;

/// <summary>The tool selection agents and MCP share (spec 0077, ADR-0234): its rule and the names it is checked for.</summary>
public sealed class ToolSelectionTests {
    private static readonly ToolDeclarations Declared = new() {
        Modules = ["Billing", "Notes", "Reports"],
        Operations = [
            new DeclaredOperation { Name = "invoices.list", Module = "Billing" },
            new DeclaredOperation { Name = "invoices.purge", Module = "Billing" },
            new DeclaredOperation {
                Name = "invoices.export", Module = "Billing", Transports = OperationTransports.Rpc
            },
            new DeclaredOperation { Name = "notes.list", Module = "Notes", Tags = ["assistant"] }
        ]
    };

    [Fact]
    public void Spec0077_FR002_ASelectionChoosesByModuleTagAndName_AndAnExclusionWins() {
        var selection = new ToolSelection {
            Modules = ["Billing"], Tags = ["assistant"], Operations = ["reports.weekly"], Excluded = ["invoices.purge"]
        };

        selection.Chooses("invoices.list", "Billing", []).Should().BeTrue();
        selection.Chooses("notes.list", "Notes", ["assistant"]).Should().BeTrue();
        selection.Chooses("reports.weekly", "Reports", null).Should().BeTrue();
        selection.Chooses("invoices.purge", "Billing", []).Should().BeFalse();
        selection.Chooses("notes.create", "Notes", ["other"]).Should().BeFalse();
        selection.Chooses("health.check", null, null).Should().BeFalse();
    }

    [Fact]
    public void Spec0077_AnEmptySelection_ChoosesNothing() {
        ToolSelection.None.IsEmpty.Should().BeTrue();
        ToolSelection.None.Chooses("invoices.list", "Billing", ["assistant"]).Should().BeFalse();
        new ToolSelection { Excluded = ["invoices.purge"] }.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void Spec0077_ASelectionOfDeclaredNames_PassesTheCheck() {
        var selection = new ToolSelection {
            Modules = ["Billing", "Reports"], Tags = ["assistant"], Operations = ["notes.list"],
            Excluded = ["invoices.purge", "invoices.export"]
        };

        selection.Check(Declared, OperationTransports.Mcp, "The MCP tool selection").Should().BeNull();
    }

    [Theory]
    [InlineData("module", "The MCP tool selection names the module 'Biling', which the application does not compose. An opt-in module of a "
        + "package is composed when the host names it: [assembly: OptInModules(\"Biling\")].")]
    [InlineData("tag", "The MCP tool selection names the client tag 'asistant', which no operation carries.")]
    [InlineData("operation", "The MCP tool selection names the operation 'notes.lst', which no composed module declares.")]
    [InlineData("excluded", "The MCP tool selection leaves out the operation 'invoices.purg', which no composed module declares.")]
    public void Spec0077_FR007_ANameTheCompositionDoesNotDeclare_IsReported(string kind, string message) {
        var selection = kind switch {
            "module" => new ToolSelection { Modules = ["Biling"] },
            "tag" => new ToolSelection { Tags = ["asistant"] },
            "operation" => new ToolSelection { Operations = ["notes.lst"] },
            _ => new ToolSelection { Modules = ["Billing"], Excluded = ["invoices.purg"] }
        };

        selection.Check(Declared, OperationTransports.Mcp, "The MCP tool selection").Should().Be(message);
    }

    [Fact]
    public void Spec0077_FR009_AnOperationChosenByNameThatWithholdsTheSurface_IsReported() {
        var selection = new ToolSelection { Operations = ["invoices.export"] };

        selection.Check(Declared, OperationTransports.Mcp, "The MCP tool selection").Should()
            .Be("The MCP tool selection chooses the operation 'invoices.export', whose transports exclude Mcp.");
    }

    [Fact]
    public void Spec0077_HandComposedMetadata_DeclaresItsOwnMethodsAndModules() {
        var source = new RpcMcpMetadataSource([
            new RpcMcpMethodMetadata {
                MethodName = "invoices.list", RequestType = typeof(object), Module = "Billing", Tags = ["assistant"]
            }
        ]);

        source.Declarations.Modules.Should().Equal("Billing");
        source.Declarations.Find("invoices.list")!.Tags.Should().Equal("assistant");
    }
}
