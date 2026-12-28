using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Schema.Contracts;
using Xunit;

namespace Elarion.Tests.Schema;

/// <summary>
/// The folder with the released contracts (spec 0161, "A break is accepted on purpose"): comparing, accepting all or some,
/// and what a build prints.
/// </summary>
public sealed class ReleasedContractsTests : IDisposable {
    private readonly string _root = Directory.CreateTempSubdirectory("elarion-contracts-").FullName;

    private string Folder => Path.Combine(_root, "contracts");

    public void Dispose() {
        Directory.Delete(_root, true);
    }

    [Fact]
    public void Spec0161_AnApplicationWithoutReleasedContracts_IsNotCompared() {
        var contracts = Build("""{ "methods": { "a.list": {} } }""");

        contracts.Exist.Should().BeFalse();
        contracts.Compare().Should().BeEmpty();
        Directory.Exists(Folder).Should().BeFalse();
    }

    [Fact]
    public void Spec0161_AcceptingEverythingForTheFirstTime_TurnsTheCheckOn() {
        Build("""{ "methods": { "a.list": {} } }""").Accept([]).Changed.Should().Equal("rpc-schema.json");

        Lines(Build("""{ "methods": {} }""")).Should().ContainSingle()
            .Which.Should().StartWith("App.csproj : warning ELCON001: Operation 'a.list': It is gone.");
    }

    [Fact]
    public void Spec0161_AcceptingARelease_ComparesWithExactlyWhatWasReleased_AndChangesNothingTheSecondTime() {
        Build(Operations(("a.list", "Plain")), Api("Plain")).Accept([]);
        var next = Build(Operations(("a.list", "Plain"), ("a.new", "Plain")), Api("Plain"));

        next.Accept([]).Changed.Should().Equal("rpc-schema.json");
        next.Accept([]).Changed.Should().BeEmpty();

        File.ReadAllText(Path.Combine(Folder, "rpc-schema.json")).Should().Be(File.ReadAllText(Path.Combine(_root, "rpc-schema.json")));
    }

    [Fact]
    public void Spec0161_AnOpenBreak_KeepsAcceptingWithoutANameFromChangingAnything() {
        Build(Operations(("a.list", "WithDue"), ("b.list", "Plain")), Api("Plain")).Accept([]);
        var before = Snapshot();

        var accepted = Build(Operations(("a.list", "Plain"), ("b.list", "Plain")), Api("Plain", "Plain")).Accept([]);

        accepted.Refused.Should().ContainSingle().Which.Contract.Name.Should().Be("a.list");
        accepted.Changed.Should().BeEmpty();
        Snapshot().Should().BeEquivalentTo(before);
    }

    [Fact]
    public void Spec0161_ANamedContract_IsAccepted_AndTheOthersAreReportedStill() {
        Build(Operations(("a.list", "WithDue"), ("b.list", "WithDue"))).Accept([]);
        var next = Build(Operations(("a.list", "Plain"), ("b.list", "Plain"), ("c.list", "Plain")));

        next.Accept(["a.list"]).Changed.Should().Equal("rpc-schema.json");

        next.Compare().Should().ContainSingle().Which.Contract.Name.Should().Be("b.list");
        // The promise of every other contract is as it was: a new one is not promised by the way.
        var methods = Released()["methods"]!.AsObject();
        methods.Select(static entry => entry.Key).Should().Equal("a.list", "b.list");
        methods["b.list"]!.ToJsonString().Should().Contain("due");
    }

    [Fact]
    public void Spec0161_AcceptingEachContractByName_GivesTheFileOfTheBuild() {
        const string released = """
            { "$schema": "s", "title": "t", "prefix": "/rpc", "methods": { "a.list": { "result": { "type": "string" } }, "a.old": {} },
              "endpoints": { "a.file": { "verb": "GET", "route": "/a" } },
              "capabilities": { "roles": ["a"], "sections": { "plan": { "type": "string" } } }, "events": { "a.changed": { "payload": {} } } }
            """;
        const string current = """
            { "$schema": "s", "title": "t", "prefix": "/api", "packages": { "Jobs": "Elarion.Jobs" },
              "methods": { "a.list": { "result": { "type": "integer" } }, "a.new": { "module": "Jobs" } },
              "capabilities": { "roles": ["b"], "sections": { "plan": { "type": "integer" }, "seats": {} } },
              "events": { "a.renamed": { "payload": {} } }, "constants": { "Billing": { "Max": 1 } } }
            """;
        Build(released).Accept([]);

        Build(current).Accept(["a.list", "a.old", "a.file", "plan", "seats", "a.changed", "a.renamed", "Jobs", "prefix", "vocabulary"]);

        File.ReadAllText(Path.Combine(Folder, "rpc-schema.json")).Should().Be(File.ReadAllText(Path.Combine(_root, "rpc-schema.json")));
    }

    [Theory]
    [InlineData("a.list")]
    [InlineData("a.search")]
    public void Spec0161_ARenamedContract_IsAcceptedByEitherName(string name) {
        Build("""{ "methods": { "a.list": { "result": { "type": "string" } } } }""").Accept([]);
        var next = Build("""{ "methods": { "a.search": { "aliases": ["a.list"], "result": { "type": "integer" } } } }""");
        next.Compare().Should().ContainSingle().Which.Contract.Name.Should().Be("a.list");

        next.Accept([name]);

        Released()["methods"]!.AsObject().Select(static entry => entry.Key).Should().Equal("a.search");
        next.Compare().Should().BeEmpty();
    }

    // The stored contracts are a file of their own, with kinds an application may add (FR-006, FR-029).
    [Fact]
    public void Spec0161_FR012_AStoredContract_IsAcceptedByItsName() {
        Build("{}", stored: """{ "title": "t", "jobs": { "a": {}, "b": {} }, "drafts": { "x": {} }, "idempotencyKeys": { "A+Command": {} } }""").Accept([]);
        var next = Build("{}", stored: """{ "title": "t", "jobs": { "c": {} }, "idempotencyKeys": { "B+Command": {} } }""");
        next.Compare().Select(static change => $"{change.Contract.Kind} {change.Contract.Name}").Should()
            .Equal("Job a", "Job b", "Idempotent command A+Command", "Stored contract of 'drafts' x");

        next.Accept(["a", "x", "A+Command", "B+Command"]).Changed.Should().Equal("stored-schema.json");

        next.Compare().Should().ContainSingle().Which.Contract.Name.Should().Be("b");
        next.Accept(["b", "c"]);
        File.ReadAllText(Path.Combine(Folder, "stored-schema.json")).Should().Be(File.ReadAllText(Path.Combine(_root, "stored-schema.json")))
            .And.Contain("B+Command");
    }

    [Fact]
    public void Spec0161_AStarAcceptsEverything() {
        Build(Operations(("a.list", "WithDue")), Api("WithDue")).Accept([]);
        var next = Build(Operations(("a.list", "Plain")), Api("Plain"));

        next.Accept(["*"]).Changed.Should().Equal("rpc-schema.json", "openapi/public.json");

        next.Compare().Should().BeEmpty();
    }

    [Fact]
    public void Spec0161_AnHttpApi_IsOneContract() {
        Build(Operations(("a.list", "Plain")), Api("WithDue")).Accept([]);
        var next = Build(Operations(("a.list", "Plain")), Api("Plain"));

        Lines(next).Should().ContainSingle().Which.Should()
            .StartWith("App.csproj : warning ELCON001: HTTP API 'public': 'due' of the answer 200 of GET /a is gone. An outsider reads it")
            .And.EndWith("""To accept: dotnet build -t:AcceptElarionContracts -p:Contracts="public" """.TrimEnd());

        next.Accept(["public"]).Changed.Should().Equal("openapi/public.json");
        next.Compare().Should().BeEmpty();
    }

    [Fact]
    public void Spec0161_AnHttpApiThatIsGone_IsABreak_AndItsFileGoesWhenThatIsAccepted() {
        Build(Operations(("a.list", "Plain")), Api("Plain")).Accept([]);
        var next = Build(Operations(("a.list", "Plain")));

        next.Compare().Should().ContainSingle().Which.Level.Should().Be(ContractLevel.Break);
        next.Accept([]).Refused.Should().ContainSingle();

        next.Accept(["public"]).Changed.Should().Equal("openapi/public.json");
        File.Exists(Path.Combine(Folder, "openapi", "public.json")).Should().BeFalse();
    }

    [Fact]
    public void Spec0161_FR013_AnUnknownName_FailsWithTheCloseOnes_AndChangesNothing() {
        Build(Operations(("invoices.list", "WithDue"), ("clients.get", "Plain"))).Accept([]);
        var before = Snapshot();
        var next = Build(Operations(("invoices.list", "Plain"), ("clients.get", "Plain")));

        var act = () => next.Accept(["invoices.list", "invoice.lst"]);

        act.Should().Throw<ContractsException>().WithMessage("No contract is named 'invoice.lst'. Did you mean 'invoices.list'?");
        Snapshot().Should().BeEquivalentTo(before);
    }

    // FR-012: an operation and a job may have one name, and only the one the developer looked at is accepted.
    [Fact]
    public void Spec0161_FR012_ANameOfTwoBrokenContracts_IsRefused_AndTheKindBeforeItNamesOne() {
        Build("""{ "methods": { "a.send": { "readOnly": true } } }""", stored: """{ "title": "t", "jobs": { "a.send": {} } }""").Accept([]);
        var next = Build("""{ "methods": { "a.send": {} } }""", stored: """{ "title": "t" }""");
        Lines(next).Select(static line => line[(line.LastIndexOf("-p:", StringComparison.Ordinal) + 3)..]).Should()
            .Equal("Contracts=\"operation:a.send\"", "Contracts=\"job:a.send\"");

        var act = () => next.Accept(["a.send"]);
        act.Should().Throw<ContractsException>().WithMessage(
            "More than one broken contract is named 'a.send'. Name the one you mean: 'operation:a.send' or 'job:a.send'.");

        next.Accept(["operation:a.send"]).Changed.Should().Equal("rpc-schema.json");
        next.Compare().Should().ContainSingle().Which.Contract.Kind.Should().Be("Job");
        next.Accept(["a.send"]).Changed.Should().Equal("stored-schema.json");
    }

    [Fact]
    public void Spec0161_ANameBeforeAnythingWasReleased_Fails() {
        var act = () => Build(Operations(("a.list", "Plain"))).Accept(["a.list"]);

        act.Should().Throw<ContractsException>().WithMessage("There are no released contracts in *Accept all of them first*");
        Directory.Exists(Folder).Should().BeFalse();
    }

    // FR-015: what a package changes is one warning, whatever it changed, and is accepted under the name of the module.
    [Fact]
    public void Spec0161_AnUpdatedPackage_IsOneWarningThatNamesIt() {
        const string released = """
            { "packages": { "Jobs": "Elarion.Jobs" }, "methods": {
              "jobs.a": { "module": "Jobs" }, "jobs.b": { "module": "Jobs" }, "jobs.c": { "module": "Jobs", "readOnly": true },
              "own.a": { "module": "Own" } } }
            """;
        const string current = """
            { "packages": { "Jobs": "Elarion.Jobs" }, "methods": { "jobs.c": { "module": "Jobs" }, "own.a": { "module": "Own" } } }
            """;
        Build(released).Accept([]);
        var next = Build(current);

        var lines = Lines(next);
        lines.Where(static line => line.Contains("warning")).Should().ContainSingle().Which.Should()
            .Contain("Package 'Elarion.Jobs' changed 3 contracts of its module 'Jobs'").And.Contain("Its changelog says what to do.")
            .And.Contain("-p:Contracts=\"Jobs\"");
        lines.Should().HaveCount(4, "each break is listed below the warning");

        next.Accept(["Jobs"]);
        next.Compare().Should().BeEmpty();
    }

    [Fact]
    public void Spec0161_FR008_AWarningNamesItsFirstThreeBreaks_AndTheOthersFollow() {
        const string five = """{ "type": "object", "properties": { "a": {}, "b": {}, "c": {}, "d": {}, "e": {} }, "required": ["a", "b", "c", "d", "e"] }""";
        Build($$"""{ "methods": { "x.get": { "result": {{five}} } } }""").Accept([]);

        var lines = Lines(Build("""{ "methods": { "x.get": { "result": { "type": "object", "properties": {} } } } }"""));

        lines.Should().HaveCount(3);
        lines[0].Should().Contain("'a' of the answer").And.Contain("'c' of the answer").And.NotContain("'d' of the answer")
            .And.Contain("And 2 more, listed below.");
        lines[1].Should().Be("  ELCON001 break: Operation 'x.get': 'd' of the answer is gone. A page of the last release reads it as it was. "
                             + "Keep the member until nobody reads it, or keep its name on the wire with [JsonPropertyName] when it was renamed.");
    }

    [Fact]
    public void Spec0161_FR008_ANoteIsNoWarning() {
        Build("""{ "methods": { "x.get": { "result": { "enum": ["a"] } } } }""").Accept([]);

        Lines(Build("""{ "methods": { "x.get": { "result": { "enum": ["a", "b"] } } } }""")).Should()
            .Equal("  ELCON001 note: Operation 'x.get': The answer may be 'b' now. A page of the last release passes it through without knowing it.");
    }

    [Fact]
    public void AReleasedFileThatIsNoJson_FailsAndNamesTheFile() {
        Build(Operations(("a.list", "Plain"))).Accept([]);
        File.WriteAllText(Path.Combine(Folder, "rpc-schema.json"), "<<<<<<< HEAD");

        var act = () => Build(Operations(("a.list", "Plain"))).Compare();

        act.Should().Throw<ContractsException>().WithMessage("*rpc-schema.json' cannot be read as JSON:*");
    }

    [Fact]
    public void ACheckoutWithOtherLineEndings_IsUpToDate() {
        var contracts = Build(Operations(("a.list", "Plain")));
        contracts.Accept([]);
        var path = Path.Combine(Folder, "rpc-schema.json");
        File.WriteAllText(path, File.ReadAllText(path).ReplaceLineEndings("\r\n"));

        contracts.Compare().Should().BeEmpty();
        contracts.Accept([]).Changed.Should().BeEmpty();
    }

    // The files a build wrote, in the form the export writes them, and the folder beside them.
    private ReleasedContracts Build(string operations, string? api = null, string? stored = null) {
        var files = new List<ContractFile> { Write("rpc-schema.json", operations) };
        if (stored is not null) files.Add(Write("stored-schema.json", stored));
        if (api is not null) files.Add(Write("openapi/public.json", api));
        return new ReleasedContracts(Folder, files);

        ContractFile Write(string name, string content) {
            var path = Path.Combine(_root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonNode.Parse(content)!.ToJsonString(new JsonSerializerOptions {
                WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
            return new ContractFile(name, path);
        }
    }

    private static string Schema(string name) {
        return name == "Plain"
            ? """{ "type": "object", "properties": { "id": { "type": "integer" } }, "required": ["id"] }"""
            : """{ "type": "object", "properties": { "id": { "type": "integer" }, "due": { "type": "string" } }, "required": ["id", "due"] }""";
    }

    private static string Operations(params (string Name, string Result)[] operations) {
        return $$"""{ "methods": { {{string.Join(", ", operations.Select(static o => $"\"{o.Name}\": {{ \"result\": {Schema(o.Result)} }}"))}} } }""";
    }

    private static string Api(params string[] answers) {
        return $$"""{ "paths": { {{string.Join(", ", answers.Select(static (answer, index) =>
            $$"""
              "/{{(char)('a' + index)}}": { "get": { "responses": { "200": { "content": { "application/json": { "schema": {{Schema(answer)}} } } } } } }
              """))}} } }""";
    }

    private static IReadOnlyList<string> Lines(ReleasedContracts contracts) {
        return ContractWarnings.Describe("App.csproj", contracts.Compare(), contracts.Packages());
    }

    private JsonObject Released() {
        return JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "rpc-schema.json")))!.AsObject();
    }

    private Dictionary<string, string> Snapshot() {
        return Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories).ToDictionary(static path => path, File.ReadAllText);
    }
}
