using System.Globalization;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>What the build makes of <c>[Journal]</c>, its entries and its consumers (spec 0113, FR-001 to FR-004).</summary>
public sealed class JournalGeneratorTests {
    private const string Transaction = "new global::Elarion.Pipeline.TransactionDecorator<";
    private const string Completion = "new global::Elarion.Pipeline.MessageCompletionDecorator<";

    private const string Orders =
        """
        [Journal("orders", Key = nameof(Order), KeepDays = 90)]
        public abstract record OrderEntry(System.Guid Order, double Weight);
        [JournalEntry("placed")] public sealed record OrderPlaced(System.Guid Order) : OrderEntry(Order, 1);
        [JournalEntry("paid", Aliases = ["settled"])] public sealed record OrderPaid(System.Guid Order) : OrderEntry(Order, 1);
        """;

    [Fact]
    public void Spec0113_FR001_FR004_AJournal_IsRegisteredWithItsEntriesAndItsKey() {
        var generated = Source(Orders, "AppJournalExtensions.g.cs");

        Assert.Contains("Name = \"orders\",", generated);
        Assert.Contains("KeepDays = 90,", generated);
        Assert.Contains("return global::Elarion.Pipeline.ExclusiveLocks.Key(request.@Order);", generated);
        Assert.True(generated.IndexOf("Name = \"paid\",", StringComparison.Ordinal) < generated.IndexOf("Name = \"placed\",", StringComparison.Ordinal));
        Assert.Contains("Aliases = new[] { \"settled\" },", generated);
        Assert.DoesNotContain("Type = typeof(global::Sample.App.OrderEntry),\n                    Serialize", generated);
        Assert.Contains(Run(Orders).GeneratedTrees, static tree => tree.GetText(TestContext.Current.CancellationToken).ToString() is var text
                                                               && text.Contains("static partial void AddJournals(", StringComparison.Ordinal)
                                                               && text.Contains("AddAppJournals(services)", StringComparison.Ordinal));
    }

    [Fact]
    public void Spec0113_FR001_ATypeThatIsNotAbstract_IsAnEntryItself() {
        var generated = Source("[Journal(\"notes\")] public sealed record Note(string Text);", "AppJournalExtensions.g.cs");

        Assert.Equal(2, generated.Split("Name = \"notes\",").Length - 1);
        Assert.DoesNotContain("KeyOf", generated);
    }

    [Fact]
    public void Spec0113_FR001_TheEntries_AreInTheModulesJsonMetadata() {
        var result = Run(Orders);
        Assert.Contains(result.GeneratedTrees, static tree => tree.GetText(TestContext.Current.CancellationToken).ToString().Contains("JsonTypeInfo<global::Sample.App.OrderPaid>", StringComparison.Ordinal)
                                                              && !tree.FilePath.Contains("JournalExtensions", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("OrderEntry", 1, false)]
    [InlineData("Batch<OrderEntry>", 100, false)]
    [InlineData("OrderPaid", 1, true)]
    [InlineData("Batch<OrderPaid>", 100, true)]
    public void Spec0113_FR002_AConsumer_RunsInATransactionThatMovesItsPosition(string request, int batchSize, bool one) {
        var generated = Source(Orders + Consumer(request), "Sample_App_SubjectHandler.g.cs");

        Assert.True(generated.IndexOf(Completion, StringComparison.Ordinal) is var stage and > 0
                    && stage < generated.IndexOf(Transaction, StringComparison.Ordinal));
        Assert.Contains("Name = \"subject\",", generated);
        Assert.Contains("Journal = \"orders\",", generated);
        Assert.Contains($"BatchSize = {batchSize},", generated);
        Assert.Contains("MaxAttempts = 10,", generated);
        Assert.Equal(one, generated.Contains("EntryNames = ", StringComparison.Ordinal));
        if (one) Assert.Contains("\"settled\"", generated);
        Assert.DoesNotContain("Start = ", generated);
        Assert.DoesNotContain("QueueDescriptor", generated);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" : Elarion.Abstractions.Messaging.IIntegrationEvent")]
    public void Spec0113_FR002_AConsumer_IsResolvedByAKeyOfItsOwn(string isEvent) {
        var note = $"[Journal(\"notes\")] public sealed record Note(string Text){isEvent};";
        var generated = Source(note + Consumer("Note") + Consumer("Note", "[ConsumeJournal(\"second\")]", "SecondHandler"), "Sample_App_SecondHandler.g.cs");

        const string key = "\"global::Sample.App.SecondHandler\"";
        Assert.Contains($"GetRequiredKeyedService<global::Elarion.Abstractions.IHandler<global::Sample.App.Note, global::Elarion.Abstractions.Result<global::Elarion.Abstractions.Results.Unit>>>({key})", generated);
        Assert.Contains($"            {key},\n", generated);
    }

    [Fact]
    public void Spec0113_FR002_TheTuning_IsInTheDescriptor_AndNoTransactionLeavesTheStagesOut() {
        var generated = Source(Orders + Consumer("Batch<OrderEntry>",
            "[Elarion.Abstractions.Pipeline.NoTransaction, ConsumeJournal(\"subject\", Aliases = [\"former\"], Start = JournalStart.Beginning, BatchSize = 7, MaxAttempts = 3)]"),
            "Sample_App_SubjectHandler.g.cs");

        Assert.Contains("Start = (global::Elarion.Abstractions.Journals.JournalStart)1,", generated);
        Assert.Contains("BatchSize = 7,", generated);
        Assert.Contains("\"former\"", generated);
        Assert.Contains("MaxAttempts = 3,", generated);
        Assert.DoesNotContain(Transaction, generated);
        Assert.DoesNotContain(Completion, generated);
    }

    [Theory]
    [InlineData("ELJRN001", "[Journal(\"not a name\")] public sealed record Note(string Text);")]
    [InlineData("ELJRN001", "[Journal(\"notes\", KeepDays = 0)] public sealed record Note(string Text);")]
    [InlineData("ELJRN001", "[Journal(\"notes\", Key = \"Nobody\")] public sealed record Note(string Text);")]
    [InlineData("ELJRN001", "[Journal(\"notes\", Key = nameof(Text))] public sealed record Note(string? Text);")]
    [InlineData("ELJRN001", "[Journal(\"notes\")] public sealed record Note<T>(T Text);")]
    [InlineData("ELJRN001", "[Journal(\"notes\"), Queue(\"notes\")] public sealed record Note(string Text);")]
    [InlineData("ELJRN001", "[Journal(\"notes\")] public sealed record Note(string Text); [Journal(\"notes\")] public sealed record Other(string Text);")]
    [InlineData("ELJRN001", "[Journal(\"notes\")] public record Note(string Text); [Journal(\"more\")] public sealed record Other(string Text) : Note(Text);")]
    [InlineData("ELJRN001", "} namespace Elsewhere { [Journal(\"notes\")] public sealed record Note(string Text);")]
    [InlineData("ELJRN002", "[JournalEntry(\"note\")] public sealed record Note(string Text);")]
    [InlineData("ELJRN002", Orders + "[JournalEntry(\"\")] public sealed record Lost(System.Guid Order) : OrderEntry(Order, 1);")]
    [InlineData("ELJRN002", Orders + "[JournalEntry(\"settled\")] public sealed record Lost(System.Guid Order) : OrderEntry(Order, 1);")]
    [InlineData("ELJRN002", Orders + "[JournalEntry(\"lost\")] public abstract record Lost(System.Guid Order) : OrderEntry(Order, 1);")]
    public void Spec0113_FR003_AJournalTheBuildCannotStore_FailsIt(string id, string source) {
        Assert.Equal([id], Run(source).Diagnostics.Select(static d => d.Id));
    }

    [Theory]
    [InlineData("OrderPaid", "")]
    [InlineData("Batch<OrderEntry>", "")]
    [InlineData("Plain", "[ConsumeJournal(\"subject\")]")]
    [InlineData("Batch<Plain>", "[ConsumeJournal(\"subject\")]")]
    [InlineData("OrderEntry", "[ConsumeJournal(\"not a name\")]")]
    [InlineData("OrderEntry", "[ConsumeJournal(\"subject\", Aliases = [\"not a name\"])]")]
    [InlineData("OrderEntry", "[ConsumeJournal(\"subject\", BatchSize = 5)]")]
    [InlineData("Batch<OrderEntry>", "[ConsumeJournal(\"subject\", BatchSize = 0)]")]
    [InlineData("OrderEntry", "[ConsumeJournal(\"subject\", MaxAttempts = 0)]")]
    public void Spec0113_FR003_AConsumerThatCannotBe_FailsTheBuild(string request, string attribute) {
        Assert.Equal(["ELJRN003"], Run(Orders + Consumer(request, attribute)).Diagnostics.Select(static d => d.Id));
    }

    [Fact]
    public void Spec0127_FR010_AnEntryThatIsAnEvent_HasConsumersOfBothKinds_ButOneHandlerIsOfOne() {
        const string events = """
                              [Journal("orders")] public abstract record OrderEvent : Elarion.Abstractions.Messaging.IIntegrationEvent;
                              [JournalEntry("paid")] public sealed record OrderPaid : OrderEvent;
                              """;
        const string consumeEvent = "[Elarion.Abstractions.Messaging.ConsumeEvent]";
        Assert.Empty(Run(events + Consumer("OrderPaid", consumeEvent) + Consumer("OrderEvent", name: "SecondHandler")).Diagnostics);
        Assert.Equal(["ELJRN003"], Run(events + Consumer("OrderPaid", consumeEvent + "[ConsumeJournal(\"subject\")]")).Diagnostics.Select(static d => d.Id));
    }

    [Fact]
    public void Spec0127_FR002_AnEventWithoutAJournal_MayHaveAStoredName_ItsFullTypeNameToo() {
        Assert.Empty(Run("[JournalEntry(\"Billing.Contracts.OrderPaid\", Aliases = [\"paid\"])] public sealed record OrderPaid : "
                         + "Elarion.Abstractions.Messaging.IIntegrationEvent;").Diagnostics);
    }

    [Fact]
    public void Spec0113_FR003_TwoConsumersOfOneName_FailTheBuild() {
        var diagnostic = Assert.Single(Run(Orders + Consumer("OrderPaid") + Consumer("OrderPlaced", name: "SecondHandler")).Diagnostics);
        Assert.Equal("ELJRN004", diagnostic.Id);
        Assert.Contains("SecondHandler, SubjectHandler", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("Local", null)]
    [InlineData("SingleHome", "services.GetService<global::Elarion.Actors.IActorHomeLease>()?.Role")]
    [InlineData("VirtualShards", "resolver.Resolve(\"Billing\", request.Order.ToString() ?? string.Empty).Role")]
    public void Spec0125_FR001_FR002_FR005_AnActorThatConsumesAJournal_GetsTheEntriesOfItsKey(string placement, string? role) {
        var source = Orders + Actor("[ConsumeJournal(\"billing\", Start = JournalStart.Beginning)] public Task OnPaid(OrderPaid entry, CancellationToken ct) => Task.CompletedTask;",
            placement: placement);
        var relay = Source(source, "Sample_App_BillingActor__OnPaid__JournalRelay.g.cs");
        Assert.Contains("GetByKey<global::Sample.App.IBilling, global::System.Guid>(request.Order)", relay);
        Assert.Contains("await facade.OnPaid(request, cancellationToken)", relay);

        var registration = Source(source, "Sample_App_BillingActor__OnPaid__JournalRelayRegistration.g.cs");
        Assert.Contains("Name = \"billing\",", registration);
        Assert.Contains("\"settled\"", registration);
        Assert.Contains("JournalStart)1,", registration);
        // The turn is no part of a transaction, so none is held open around it, and the position needs no inbox.
        Assert.DoesNotContain(Transaction, registration);
        Assert.DoesNotContain(Completion, registration);
        Assert.DoesNotContain("IdempotencyDecorator", registration);
        if (role is null) Assert.DoesNotContain("RoleOf", registration);
        else Assert.Contains(role, registration);
        Assert.Contains("BillingActor", Source(source, "AppActorExtensions.g.cs"));
        Assert.Contains("Billing_OnPaid_JournalRelayRegistration.__JournalDescriptor()", Source(source, "AppActorExtensions.g.cs"));
        // Spec 0155, FR-002: like a handler that consumes the journal, it uses the journals.
        Assert.Contains("ElarionCapability.Journals, Module = \"App\", Handler = \"BillingActor\", IsModuleSwitchedOff = isSwitchedOff",
            Source(source, "Sample_App_AppModuleElarionModuleServices.ActorUses.g.cs"));
    }

    [Theory]
    [InlineData("Task<Result>", true)]
    [InlineData("ValueTask<Result<int>>", true)]
    [InlineData("Task<int>", false)]
    [InlineData("Task", false)]
    public void Spec0125_FR003_TheResultOfAnActorsMethod_IsTheAnswer_ForAnEntryAndForAnEvent(string answer, bool passedOn) {
        const string shipped = "public sealed record Shipped(System.Guid Order) : Elarion.Abstractions.Messaging.IIntegrationEvent;";
        var source = Orders + shipped + Actor(
            $"[ConsumeJournal(\"billing\")] public {answer} OnPaid(OrderPaid entry) => throw new System.NotImplementedException();"
            + $"[Elarion.Abstractions.Messaging.ConsumeEvent] public {answer} OnShipped(Shipped shipped) => throw new System.NotImplementedException();");
        foreach (var file in new[] { "OnPaid__JournalRelay.g.cs", "OnShipped__EventRelay.g.cs" })
            Assert.Equal(passedOn, Source(source, file).Contains("TryGetError(answer, out var error)) return error;", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[ConsumeJournal(\"billing\")] internal Task OnPaid(OrderPaid entry) => Task.CompletedTask;", "not public")]
    [InlineData("[ConsumeJournal(\"billing\")] public Task OnPaid(Batch<OrderPaid> entries) => Task.CompletedTask;", "one entry at a time")]
    [InlineData("[ConsumeJournal(\"billing\")] public Task OnPaid(OrderPaid entry, OrderPaid other) => Task.CompletedTask;", "exactly one entry")]
    [InlineData("[ConsumeJournal(\"billing\")] public Task OnPaid(Plain entry) => Task.CompletedTask;", "no entry of a journal")]
    [InlineData("[ConsumeJournal(\"not a name\")] public Task OnPaid(OrderPaid entry) => Task.CompletedTask;", "cannot be used")]
    [InlineData("[ConsumeJournal(\"billing\"), Elarion.Actors.ActorKey(\"Customer\")] public Task OnPaid(Bill entry) => Task.CompletedTask;", "in order for the key of their journal")]
    [InlineData("[ConsumeJournal(\"billing\")] public Task OnPaid(Note entry) => Task.CompletedTask;", "add Key")]
    [InlineData("[ConsumeJournal(\"billing\")] public Task OnPaid(Named entry) => Task.CompletedTask;", "actor's key type")]
    [InlineData("[ConsumeJournal(\"billing\"), Elarion.Abstractions.Messaging.ConsumeEvent] public Task OnPaid(Bill entry) => Task.CompletedTask;", "every event twice")]
    public void Spec0125_FR004_AMethodThatNoEntryReachesInOrder_FailsTheBuild(string method, string why) {
        const string journals = """
                                [Journal("bills", Key = nameof(Order))]
                                public sealed record Bill(System.Guid Order, System.Guid Customer) : Elarion.Abstractions.Messaging.IIntegrationEvent;
                                [Journal("notes")] public sealed record Note(System.Guid Id);
                                [Journal("names", Key = nameof(Name))] public sealed record Named(string Name);
                                """;
        var diagnostics = Run(Orders + journals + Actor(method)).Diagnostics;
        Assert.Contains(why, Assert.Single(diagnostics, static d => d.Id == "ELJRN003").GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Spec0125_FR002_AnActorWithoutAKey_TakesAJournalWithoutOne() {
        const string actor = """
                             [Journal("notes")] public sealed record Note(string Text);
                             [Elarion.Actors.Actor] public sealed class BoardActor {
                                 [ConsumeJournal("board")] public Task OnNote(Note note) => Task.CompletedTask;
                             }
                             """;
        Assert.Contains("_actors.Get<global::Sample.App.IBoard>()", Source(actor, "OnNote__JournalRelay.g.cs"));
    }

    [Fact]
    public async Task Spec0125_FR004_AMethodOfNoActor_FailsTheBuild() {
        var compilation = Compile(Orders + "public sealed class Service { [ConsumeJournal(\"lost\")] public Task OnPaid(OrderPaid entry) => Task.CompletedTask; }"
                                         + Actor("[ConsumeJournal(\"billing\")] public Task OnPaid(OrderPaid entry) => Task.CompletedTask;"));
        var diagnostic = Assert.Single(await compilation.WithAnalyzers([new JournalEntryAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken));
        Assert.Equal("ELJRN003", diagnostic.Id);
        Assert.Contains("Service.OnPaid", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Spec0113_FR003_ATypeOfAJournalWithoutAName_FailsTheBuild() {
        var ct = TestContext.Current.CancellationToken;
        var compilation = Compile(Orders + "public sealed record Lost(System.Guid Order) : OrderEntry(Order, 1); public abstract record Between(System.Guid Order) : OrderEntry(Order, 1);");
        var diagnostic = Assert.Single(await compilation.WithAnalyzers([new JournalEntryAnalyzer()]).GetAnalyzerDiagnosticsAsync(ct));
        Assert.Equal("ELJRN005", diagnostic.Id);
        Assert.Contains("Lost", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void AnIrrelevantEdit_ReusesTheOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new JournalRegistrationGenerator(), Whole(Orders), "Journals", "JournalEntries", "JournalsCombined");
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new HandlerRegistrationGenerator(), Whole(Orders + Consumer("Batch<OrderEntry>")), "Handlers");
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new ActorRegistrationGenerator(),
            Whole(Orders + Actor("[ConsumeJournal(\"billing\")] public Task OnPaid(OrderPaid entry) => Task.CompletedTask;")), "Actors", "ActorsCombined");
    }

    private static string Consumer(string request, string attribute = "[ConsumeJournal(\"subject\")]", string name = "SubjectHandler") {
        return $$"""

                 {{attribute}}
                 public sealed class {{name}} : IHandler<{{request}}> {
                     public ValueTask<Result> HandleAsync({{request}} request, CancellationToken ct) => new(Result.Success());
                 }
                 """;
    }

    private static string Actor(string method, string placement = "Local") {
        return $$"""

                 [Elarion.Actors.Actor(Placement = Elarion.Actors.ActorPlacementMode.{{placement}})]
                 public sealed class BillingActor(Elarion.Actors.IActorContext<System.Guid> context) {
                     {{method}}
                 }
                 """;
    }

    private static string Source(string source, string file) {
        var result = Run(source);
        Assert.Empty(result.Diagnostics);
        return result.GeneratedTrees.Single(tree => tree.FilePath.EndsWith(file, StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken).ToString();
    }

    private static string Whole(string source) {
        return $$"""
                 using System.Threading;
                 using System.Threading.Tasks;
                 using Elarion.Abstractions;
                 using Elarion.Abstractions.Journals;
                 using Elarion.Abstractions.Modules;
                 using Elarion.Abstractions.Queues;

                 namespace Sample.App {
                     [AppModule("App")]
                     public static partial class AppModule { }

                     public sealed record Plain(string To);

                     {{source}}
                 }
                 """;
    }

    private static CSharpCompilation Compile(string source) {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(static path => Path.GetFileName(path) is not "Elarion.Tests.Fixtures.dll")
            .Select(static path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create("JournalSample",
            [CSharpSyntaxTree.ParseText(Whole(source), new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: TestContext.Current.CancellationToken)],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static GeneratorDriverRunResult Run(string source) {
        var ct = TestContext.Current.CancellationToken;
        var driver = CSharpGeneratorDriver.Create([
                    new HandlerRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator(),
                    new JournalRegistrationGenerator().AsSourceGenerator(), new ActorRegistrationGenerator().AsSourceGenerator(),
                    new EventConsumerRegistrationGenerator().AsSourceGenerator()
                ], parseOptions: new CSharpParseOptions(LanguageVersion.Preview))
            .RunGeneratorsAndUpdateCompilation(Compile(source), out var output, out _, ct);
        Assert.Empty(output.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error));
        return driver.GetRunResult();
    }
}
