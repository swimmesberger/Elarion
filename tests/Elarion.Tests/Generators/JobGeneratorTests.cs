using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// <c>[Job]</c> and <c>[JobKey]</c> (spec 0068, ADR-0221): a command handler that declares <c>[Job]</c> gets a descriptor
/// in its module's registration with generated code for the key, the merge, the JSON round trip and the dispatch, and the
/// completion stage directly inside the transaction stage; every declaration the store could not honour is a build error,
/// and so is an enqueue of a command whose handler is no job.
/// </summary>
public sealed class JobGeneratorTests {
    private const string Preamble =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Idempotency;
        using Elarion.Abstractions.Jobs;
        using Elarion.Abstractions.Messaging;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Pipeline;

        #nullable enable
        namespace Sample.App {
            [AppModule("App")]
            public static class AppModule { }

            public enum Region { North, South }

            public sealed record Deploy : ICommand {
                public Guid StackId { get; init; }
                public string Name { get; init; } = "";
                public string? Note { get; init; }
                public int Number { get; init; }
                public Region Region { get; init; }
                public DateTime When { get; init; }
            }
            public sealed record Sync(string[] Ids) : ICommand, IMergeableJob<Sync> {
                public static Sync Merge(Sync waiting, Sync next) => new([.. waiting.Ids, .. next.Ids]);
            }
            public sealed record Hidden(int Id) : ICommand, IMergeableJob<Hidden> {
                static Hidden IMergeableJob<Hidden>.Merge(Hidden waiting, Hidden next) => next;
            }
            public readonly record struct Tick(int Id) : ICommand;
            public sealed record Pinned : ICommand {
                public required string Region { get; init; }
            }
            public sealed record Read(int Id) : IQuery;
            public sealed record Changed(int Id) : IDomainEvent;

        """;

    [Fact]
    public void Spec0068_FR001_AJobHandler_WithoutAnyOtherAttribute_GetsADescriptor_InItsModulesRegistration() {
        var result = Run(Handler("[Job(\"stacks.deploy\")]"));

        result.Diagnostics.Should().BeEmpty();
        var handler = Generated(result);
        handler.Should()
            .Contain("internal static global::Elarion.Abstractions.Jobs.JobDescriptor __JobDescriptor(string module) => new()")
            .And.Contain("Name = \"stacks.deploy\",")
            .And.Contain("Aliases = global::System.Array.Empty<string>(),")
            .And.Contain("HandlerType = typeof(global::Sample.App.SubjectHandler),")
            .And.Contain("CommandType = typeof(global::Sample.App.Deploy),")
            .And.Contain("Queue = \"default\",")
            .And.Contain("WhenWaiting = (global::Elarion.Abstractions.Jobs.WhenWaiting)0,")
            .And.Contain("OnInterrupted = (global::Elarion.Abstractions.Jobs.OnInterrupted)0,")
            .And.Contain("RunsInTransaction = true,")
            .And.Contain("Serialize = __JobSerialize,")
            .And.Contain("Deserialize = __JobDeserialize,")
            .And.Contain("DispatchAsync = __JobDispatchAsync,")
            .And.NotContain("Key = __JobKey")
            .And.NotContain("Merge = __JobMerge")
            .And.NotContain("RetryPolicy =");
        Module(result).Should().Contain("services.AddSingleton(Sample.App.SubjectHandlerRegistration.__JobDescriptor(\"App\"));");
        File(result, "Sample_App_AppModuleElarionModuleServices.HandlerUses.g.cs").Should()
            .Contain("Capability = global::Elarion.Abstractions.Hosting.ElarionCapability.Jobs, Module = \"App\", Handler = \"SubjectHandler\"");
    }

    [Fact]
    public void Spec0068_FR001_TheCommand_IsStoredAndRead_WithTheCanonicalOptionsGeneratedMetadata_AndDispatchedThroughThePipeline() {
        var handler = Generated(Run(Handler("[Job(\"stacks.deploy\")]")));

        // The metadata comes from the canonical options, which the module's generated JSON context describes: no
        // reflection, so it works on a NativeAOT host.
        handler.Should()
            .Contain("global::System.Text.Json.JsonSerializer.Serialize((global::Sample.App.Deploy)command, "
                     + "(global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<global::Sample.App.Deploy>)options.GetTypeInfo(typeof(global::Sample.App.Deploy)));")
            .And.Contain("global::System.Text.Json.JsonSerializer.Deserialize(stored, "
                         + "(global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<global::Sample.App.Deploy>)options.GetTypeInfo(typeof(global::Sample.App.Deploy)))")
            .And.Contain("?? throw new global::System.Text.Json.JsonException(\"The stored command of the job 'stacks.deploy' is null.\");")
            .And.Contain("services.GetRequiredService<global::Elarion.Abstractions.IHandler<global::Sample.App.Deploy, global::Elarion.Abstractions.Result<int>>>()")
            .And.Contain("global::Elarion.Abstractions.ResultInspection.TryGetError(response, out var error) ? error : null;")
            .And.NotContain("ApplicationCall");
    }

    [Fact]
    public void Spec0068_FR021_TheCompletionStage_IsDirectlyInsideTheTransactionStage() {
        var handler = Generated(Run(Handler("[Job(\"stacks.deploy\"), Exclusive(\"stack\", nameof(Deploy.StackId))]")));

        handler.Should()
            .Contain("if (sp.GetService<global::Elarion.Abstractions.Queues.IMessageContext>() is { } __messageContext)")
            .And.Contain("handler = new global::Elarion.Pipeline.MessageCompletionDecorator<global::Sample.App.Deploy, global::Elarion.Abstractions.Result<int>>(handler, __messageContext);")
            .And.Contain("PipelineStep(typeof(global::Elarion.Pipeline.MessageCompletionDecorator<,>), true)");
        // Emitted innermost first: the exclusive stage, then the completion stage, then the transaction stage, so the
        // completion runs inside the transaction and the lock stays its first statement.
        var exclusive = handler.IndexOf("ExclusiveDecorator<", StringComparison.Ordinal);
        var completion = handler.IndexOf("MessageCompletionDecorator<", StringComparison.Ordinal);
        var transaction = handler.IndexOf("handler = new global::Elarion.Pipeline.TransactionDecorator<", StringComparison.Ordinal);
        exclusive.Should().BeLessThan(completion);
        completion.Should().BeLessThan(transaction);
        // No other stage between the two.
        var after = completion + "MessageCompletionDecorator<".Length;
        handler.Substring(after, transaction - after).Should().NotContain("handler = new");
    }

    [Fact]
    public void Spec0068_FR022_ANoTransactionJob_HasNoCompletionStage_AndSaysSo() {
        var handler = Generated(Run(Handler("[Job(\"stacks.deploy\"), NoTransaction]")));

        handler.Should().NotContain("MessageCompletionDecorator<").And.Contain("RunsInTransaction = false,");
    }

    [Fact]
    public void Spec0083_FR012_AJobWhoseHandlerAnswersAValue_KeepsItsAnswerForAWorkflowRun_WithTheOptionsMetadata() {
        var handler = Generated(Run(Handler("[Job(\"stacks.deploy\")]")));

        handler.Should()
            .Contain("SerializeAnswer = __JobAnswer,")
            .And.Contain("private static string? __JobAnswer(object response, global::System.Text.Json.JsonSerializerOptions options) =>")
            .And.Contain("global::Elarion.Jobs.JobAnswers.Serialize(((global::Elarion.Abstractions.Result<int>)response).Value, options);")
            .And.NotContain("JobAnswers.Answered(", "a job in a transaction hands its answer over in the completion stage");
    }

    [Fact]
    public void Spec0083_FR012_ANoTransactionJobThatAnswersAValue_HandsItsAnswerOverAfterASuccess() {
        var handler = Generated(Run(Handler("[Job(\"stacks.deploy\"), NoTransaction]")));

        handler.Should()
            .Contain("SerializeAnswer = __JobAnswer,")
            .And.Contain("if (global::Elarion.Abstractions.ResultInspection.TryGetError(response, out var error)) return error;")
            .And.Contain("global::Elarion.Jobs.JobAnswers.Answered(services, response);");
    }

    [Fact]
    public void Spec0083_FR012_AJobWhoseHandlerAnswersNoValue_KeepsNoAnswer() {
        var result = Run(TwoHandlers("", "[Job(\"stacks.backup\"), NoTransaction]"));

        result.Diagnostics.Should().BeEmpty();
        File(result, "Sample_App_BackupHandler.g.cs").Should().Contain("Name = \"stacks.backup\",").And.NotContain("SerializeAnswer").And.NotContain("JobAnswers");
    }

    [Fact]
    public void AHandlerWithoutJob_HasNeitherDescriptorNorStage() {
        var result = Run(Handler(""));

        Generated(result).Should().NotContain("MessageCompletionDecorator<").And.NotContain("__JobDescriptor");
        Module(result).Should().NotContain("__JobDescriptor").And.NotContain("ElarionCapability.Jobs");
    }

    [Fact]
    public void TheRules_AliasesQueueAndRetryPolicy_AreCarriedIntoTheDescriptor() {
        var result = Run(Handler(
            "[Job(\"stacks.deploy\", Aliases = new[] { \"stacks.rollout\", \"deploy\" }, Queue = \"long\", Retry = \"slow\", "
            + "WhenWaiting = WhenWaiting.Replace, OnInterrupted = OnInterrupted.Fail)]"));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should()
            .Contain("Aliases = new[] { \"stacks.rollout\", \"deploy\" },")
            .And.Contain("Queue = \"long\",")
            .And.Contain("RetryPolicy = \"slow\",")
            .And.Contain("WhenWaiting = (global::Elarion.Abstractions.Jobs.WhenWaiting)2,")
            .And.Contain("OnInterrupted = (global::Elarion.Abstractions.Jobs.OnInterrupted)1,");
    }

    [Theory]
    [InlineData("JobKey(\"stack\", nameof(Deploy.StackId))", "string.Concat(\"stack:\", global::Elarion.Pipeline.ExclusiveLocks.Key(request.@StackId))")]
    [InlineData("JobKey(\"stack\", nameof(Deploy.Name))", "string.Concat(\"stack:\", global::Elarion.Pipeline.ExclusiveLocks.Key(request.@Name, \"Name\"))")]
    [InlineData("JobKey(\"stack\", nameof(Deploy.Number))", "string.Concat(\"stack:\", global::Elarion.Pipeline.ExclusiveLocks.Key((long)request.@Number))")]
    [InlineData("JobKey(\"stack\", nameof(Deploy.Region))", "string.Concat(\"stack:\", global::Elarion.Pipeline.ExclusiveLocks.Key((long)request.@Region))")]
    [InlineData("JobKey(\"mailbox\")", "\"mailbox\"")]
    public void Spec0068_FR008_AKey_IsAFunctionOfTheCommand_AsForExclusive(string key, string expression) {
        var result = Run(Handler($"[Job(\"stacks.deploy\"), {key}]"));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should()
            .Contain("Key = __JobKey,")
            .And.Contain("private static string __JobKey(object command)")
            .And.Contain("var request = (global::Sample.App.Deploy)command;")
            .And.Contain($"return {expression};");
    }

    [Fact]
    public void Spec0104_FR020_AnOrderedKey_IsCarriedIntoTheDescriptor() {
        Generated(Run(Handler("[Job(\"stacks.deploy\"), JobKey(\"stack\", nameof(Deploy.StackId), InOrder = true)]"))).Should()
            .Contain("InOrder = true,").And.NotContain("ContinueAfterFailure");
        Generated(Run(Handler("[Job(\"stacks.deploy\"), JobKey(\"stack\", InOrder = true, ContinueAfterFailure = true)]"))).Should()
            .Contain("InOrder = true,").And.Contain("ContinueAfterFailure = true,");
        Generated(Run(Handler("[Job(\"stacks.deploy\"), JobKey(\"stack\")]"))).Should().NotContain("InOrder");
    }

    [Theory]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Keep), JobKey(\"stack\", InOrder = true)]", "WhenWaiting.Keep")]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Replace), JobKey(\"stack\", InOrder = true)]", "WhenWaiting.Keep")]
    [InlineData("[Job(\"x\"), JobKey(\"stack\", ContinueAfterFailure = true)]", "add InOrder = true")]
    public void Spec0104_FR027_AnOrderThatCannotHold_IsReported(string attributes, string says) {
        var result = Run(Handler(attributes), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB006");
        diagnostic.GetMessage().Should().Contain(says);
        Generated(result).Should().NotContain("__JobDescriptor");
    }

    [Theory]
    [InlineData("Sync")]
    [InlineData("Hidden")]
    public void Spec0068_FR009_AMergingJob_CallsTheCommandsMerge_EvenWhenItIsImplementedExplicitly(string command) {
        var result = Run(Handler("[Job(\"sync\", WhenWaiting = WhenWaiting.Merge)]", command));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should()
            .Contain("Merge = __JobMerge,")
            .And.Contain($"__JobMerge(object waiting, object next) => __MergeJob((global::Sample.App.{command})waiting, (global::Sample.App.{command})next);")
            .And.Contain("where T : global::Elarion.Abstractions.Jobs.IMergeableJob<T> => T.Merge(waiting, next);");
    }

    [Fact]
    public void Spec0084_FR001_OtherQueues_AreCarriedIntoTheDescriptor_WithoutTheDefaultQueueOrARepeat() {
        var result = Run(Handler(
            "[Job(\"documents.ocr\", OtherQueues = new[] { \"ocr-premium\", \"ocr\", \"ocr-premium\", \"ocr.bulk\" }, Queue = \"ocr\")]"));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should()
            .Contain("Queue = \"ocr\",")
            .And.Contain("OtherQueues = new[] { \"ocr-premium\", \"ocr.bulk\" },");
    }

    [Theory]
    [InlineData("[Job(\"documents.ocr\")]")]
    [InlineData("[Job(\"documents.ocr\", OtherQueues = new string[0])]")]
    [InlineData("[Job(\"documents.ocr\", OtherQueues = new[] { \"default\" })]")]
    public void Spec0084_FR001_AJobWithoutOtherQueues_GetsTheDescriptorAsBefore(string attribute) {
        var result = Run(Handler(attribute));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should().NotContain("OtherQueues");
    }

    [Theory]
    [InlineData("[Job(\"documents.ocr\", OtherQueues = new[] { \"\" })]")]
    [InlineData("[Job(\"documents.ocr\", OtherQueues = new[] { \"ocr premium\" })]")]
    [InlineData("[Job(\"documents.ocr\", OtherQueues = new[] { \"9ocr\" })]")]
    public void Spec0084_FR001_AMalformedOtherQueue_IsReported_AsAMalformedQueue(string attribute) {
        var result = Run(Handler(attribute), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB001");
        diagnostic.GetMessage().Should().Contain("declares the job queue");
        Generated(result).Should().NotContain("__JobDescriptor");
    }

    [Theory]
    [InlineData("36h", 36 * TimeSpan.TicksPerHour)]
    [InlineData("3d", 3 * TimeSpan.TicksPerDay)]
    [InlineData("1.12:00:00", 36 * TimeSpan.TicksPerHour)]
    public void Spec0092_FR007_MaxPostponed_IsCarriedIntoTheDescriptor(string value, long ticks) {
        var result = Run(Handler($"[Job(\"stacks.deploy\", MaxPostponed = \"{value}\")]"));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should().Contain($"MaxPostponed = global::System.TimeSpan.FromTicks({ticks}L),");
    }

    [Theory]
    [InlineData("[Job(\"stacks.deploy\")]")]
    [InlineData("[Job(\"stacks.deploy\", MaxPostponed = null)]")]
    public void Spec0092_FR007_WithoutMaxPostponed_TheDescriptorKeepsItsDay(string attribute) {
        var result = Run(Handler(attribute));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should().NotContain("MaxPostponed");
    }

    [Theory]
    [InlineData("", "is no duration")]
    [InlineData("three days", "is no duration")]
    [InlineData("${Jobs:Limit}", "is no duration")]
    [InlineData("0s", "is not more than zero")]
    [InlineData("-5m", "is not more than zero")]
    public void Spec0092_FR008_AMaxPostponedThatCannotBeUsed_IsReported_SayingWhy(string value, string reason) {
        var result = Run(Handler($"[Job(\"stacks.deploy\", MaxPostponed = \"{value}\")]"), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB015");
        diagnostic.GetMessage().Should().Contain(reason);
        Generated(result).Should().NotContain("__JobDescriptor");
    }

    [Theory]
    [InlineData("[Job(\"\")]")]
    [InlineData("[Job(\"  \")]")]
    [InlineData("[Job(\"stacks..deploy\")]")]
    [InlineData("[Job(\"1stacks.deploy\")]")]
    [InlineData("[Job(\"stacks deploy\")]")]
    [InlineData("[Job(\"stacks.deploy\", Aliases = new[] { \"old name\" })]")]
    [InlineData("[Job(\"stacks.deploy\", Queue = \"\")]")]
    public void Spec0068_FR002_AnEmptyOrMalformedName_IsReported(string attribute) {
        var result = Run(Handler(attribute), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELJOB001");
        Generated(result).Should().NotContain("__JobDescriptor");
    }

    [Fact]
    public void Spec0068_FR002_ANameLongerThan128Characters_IsReported() {
        var result = Run(Handler($"[Job(\"{new string('a', 129)}\")]"), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELJOB001");
    }

    [Theory]
    [InlineData("stacks.deploy")]
    [InlineData("invoices.sendEmail")]
    [InlineData("a_b-c.D9")]
    public void Spec0068_FR002_AWellFormedName_IsNotReported(string name) {
        Run(Handler($"[Job(\"{name}\")]")).Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("[Job(\"stacks.deploy\")]", "[Job(\"stacks.deploy\")]")]
    [InlineData("[Job(\"stacks.deploy\")]", "[Job(\"stacks.backup\", Aliases = new[] { \"stacks.deploy\" })]")]
    [InlineData("[Job(\"stacks.deploy\", Aliases = new[] { \"stacks.old\" })]", "[Job(\"stacks.backup\", Aliases = new[] { \"stacks.old\" })]")]
    public void Spec0068_FR002_TwoJobsOfOneCompilation_ThatShareANameOrAFormerName_AreReported(string first, string second) {
        var result = Run(TwoHandlers(first, second), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELJOB002");
    }

    [Fact]
    public void Spec0068_FR002_TwoJobsWithTheirOwnNames_AreNotReported() {
        Run(TwoHandlers("[Job(\"stacks.deploy\")]", "[Job(\"stacks.backup\", Aliases = new[] { \"stacks.copy\" })]"))
            .Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Read")]
    [InlineData("Changed")]
    [InlineData("Tick")]
    public void Spec0068_FR004_JobOnTheHandlerOfAQueryAnEventOrAStructCommand_IsReported(string request) {
        var result = Run(Handler("[Job(\"x\")]", request), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELJOB003");
        Generated(result).Should().NotContain("__JobDescriptor");
    }

    [Theory]
    [InlineData("public sealed class NotAHandler { }")]
    [InlineData("public abstract class BaseHandler : IHandler<Deploy, Result<int>> { public abstract ValueTask<Result<int>> HandleAsync(Deploy request, CancellationToken ct); }")]
    [InlineData("public sealed class Streams : IStreamHandler<Deploy, int> { public ValueTask<Result<System.Collections.Generic.IAsyncEnumerable<int>>> HandleAsync(Deploy request, CancellationToken ct) => throw new NotSupportedException(); }")]
    public void Spec0068_FR004_JobOnAClassThatIsNoHandler_IsReported(string declaration) {
        var result = Run(Preamble + $"    [Job(\"x\")]\n    {declaration}\n}}\n", expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELJOB003");
    }

    [Theory]
    [InlineData("[Job(\"x\"), Idempotent]", "[Idempotent]")]
    [InlineData("[Job(\"x\"), RequireResource(typeof(Deploy), Id = nameof(Deploy.StackId))]", "[RequireResource]")]
    [InlineData("[Job(\"x\"), Operation(\"stacks.deploy\"), RequireResource(typeof(Deploy), Id = nameof(Deploy.StackId))]",
        "[RequireResource]")]
    public void Spec0068_FR007_Spec0086_FR031_JobWithIdempotentOrAResourceRule_IsReported_SayingAJobHasNoCaller(
        string attributes, string named) {
        var result = Run(Handler(attributes), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB005");
        diagnostic.GetMessage().Should().Contain(named)
            .And.Contain("a job's run is the application's code, in a scope without a user");
        Generated(result).Should().NotContain("__JobDescriptor");
    }

    [Theory]
    [InlineData("[Job(\"x\"), Operation(\"stacks.deploy\")]")]
    [InlineData("[Job(\"x\"), Operation(\"stacks.deploy\", Transports = OperationTransports.None)]")]
    [InlineData("[Job(\"x\"), Operation(\"stacks.deploy\"), RequirePermission(\"stacks\", \"deploy\")]")]
    [InlineData("[Job(\"x\"), Operation(\"stacks.deploy\"), RequireRole(\"admin\")]")]
    [InlineData("[Job(\"x\"), Operation(\"stacks.deploy\"), RequireAuthenticated]")]
    [InlineData("[Job(\"x\"), Operation(\"stacks.deploy\"), AllowAnonymous]")]
    public void Spec0086_FR031_FR032_AJobThatIsAnOperation_AndSaysWhoMayCallIt_Builds(string attributes) {
        var result = Run(Handler(attributes));

        result.Diagnostics.Should().BeEmpty();
        var handler = Generated(result);
        handler.Should().Contain("__JobDescriptor")
            .And.NotContain("ApplicationCall");
    }

    [Fact]
    public void Spec0086_FR032_Spec0088_FR017_AJobThatIsAnOperation_HasItsPermissionInTheWayIn_AndTheWorkerSendsTheHandler() {
        var handler = Generated(Run(Handler("[Job(\"x\"), Operation(\"stacks.deploy\")]")));

        handler.Should().Contain("new global::Elarion.Pipeline.AuthorizationDecorator<global::Sample.App.Deploy, ")
            .And.Contain("operationPermission: \"stacks.deploy\"")
            .And.Contain("services.GetRequiredService<global::Elarion.Abstractions.IHandler<global::Sample.App.Deploy, ")
            .And.NotContain("ApplicationCall");
        handler.IndexOf("if (wayIn)", StringComparison.Ordinal).Should().BePositive()
            .And.BeLessThan(handler.IndexOf("AuthorizationDecorator<", StringComparison.Ordinal));
    }

    [Fact]
    public void Spec0086_FR001_FR011_Spec0088_FR007_AJobsHandler_IsNoOperation_WithoutAPermission_OrAnAuthorizationStage() {
        var handler = Generated(Run(Handler("[Job(\"stacks.deploy\")]")));

        handler.Should().NotContain("ApplicationCall")
            .And.NotContain("AuthorizationDecorator")
            .And.NotContain("operationPermission")
            .And.NotContain("IOperationGate");
    }

    [Theory]
    [InlineData("[Job(\"x\"), HttpEndpoint(\"stacks\")]", "[HttpEndpoint]")]
    [InlineData("[Job(\"x\"), AllowAnonymous]", "[AllowAnonymous]")]
    [InlineData("[Job(\"x\"), RequirePermission(\"stacks\", \"deploy\")]", "[RequirePermission]")]
    [InlineData("[Job(\"x\"), RequireRole(\"admin\")]", "[RequireRole]")]
    [InlineData("[Job(\"x\"), RequireAuthenticated]", "[RequireAuthenticated]")]
    public void Spec0086_FR029_AJobThatIsNoOperation_WithAStatementAboutCallers_IsReported(string attributes, string named) {
        var result = Run(Handler(attributes), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELAUTH019");
        diagnostic.GetMessage().Should().Contain($"carries {named}").And.Contain("add [Operation]");
    }

    [Theory]
    [InlineData("[Job(\"x\"), JobKey(\"\", nameof(Deploy.StackId))]")]
    [InlineData("[Job(\"x\"), JobKey(\"stack:42\")]")]
    [InlineData("[Job(\"x\"), JobKey(\"elarion.jobs\")]")]
    [InlineData("[Job(\"x\"), JobKey(\"stack\", \"StackNumber\")]")]
    [InlineData("[Job(\"x\"), JobKey(\"stack\", nameof(Deploy.Note))]")]
    [InlineData("[Job(\"x\"), JobKey(\"stack\", nameof(Deploy.When))]")]
    [InlineData("[JobKey(\"stack\", nameof(Deploy.StackId))]")]
    public void Spec0068_FR008_AKeyThatExclusiveWouldRefuse_OrAKeyWithoutJob_IsReported(string attributes) {
        var result = Run(Handler(attributes), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELJOB006");
        Generated(result).Should().NotContain("__JobDescriptor");
    }

    [Fact]
    public void Spec0068_FR008_AKeyOnAClassThatIsNoHandler_IsReported() {
        var result = Run(Preamble + "    [JobKey(\"stack\")]\n    public sealed class NotAHandler { }\n}\n", expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELJOB006");
    }

    [Fact]
    public void Spec0068_FR008_TwoKeysOnOneHandler_AreRefusedByTheBuild() {
        // [JobKey] allows one attribute per handler, so the compiler refuses a second before any generator runs.
        var compilation = Compile(Handler("[Job(\"x\"), JobKey(\"stack\"), JobKey(\"region\")]"));

        compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Should().Contain(d => d.Id == "CS0579");
    }

    [Fact]
    public void Spec0068_FR009_MergeOnACommandThatCannotMerge_IsReported() {
        var result = Run(Handler("[Job(\"x\", WhenWaiting = WhenWaiting.Merge)]"), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELJOB007");
        Generated(result).Should().NotContain("__JobDescriptor");
    }

    [Theory]
    [InlineData("WhenWaiting.Keep")]
    [InlineData("WhenWaiting.Replace")]
    public void Spec0068_FR009_TheOtherRules_NeedNoMerge(string rule) {
        Run(Handler($"[Job(\"x\", WhenWaiting = {rule})]")).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0082_ASavedStateWhoseTypeIsATypeParameter_IsReportedAtTheCall_AConcreteOneIsNot() {
        var diagnostics = await AnalyzeAsync(Handler("[Job(\"stacks.deploy\")]") +
            """

            namespace Sample.State {
                using System.Collections.Generic;
                using System.Threading;
                using System.Threading.Tasks;
                using Elarion.Abstractions.Jobs;

                public sealed record Cursor(int Page);

                public static class Steps {
                    public static async Task RunAsync(IJobContext job, CancellationToken ct) {
                        await job.SaveAsync(new Cursor(1), ct);
                        await job.LoadAsync<List<Cursor>>(ct);
                    }

                    public static ValueTask Keep<TState>(IJobContext job, TState state) where TState : class =>
                        job.SaveAsync(state);

                    public static ValueTask<List<TState>?> Read<TState>(IJobContext job) => job.LoadAsync<List<TState>>();
                }
            }
            """);

        diagnostics.Select(static d => d.Id).Should().Equal("ELJOB014", "ELJOB014");
        var save = diagnostics.Single(d => d.GetMessage().Contains("SaveAsync"));
        save.GetMessage().Should().Contain("IJobContext.SaveAsync stores or reads the job's state as 'TState'")
            .And.Contain("call SaveAsync with the concrete type");
        save.Location.SourceTree!.ToString().Substring(save.Location.SourceSpan.Start, save.Location.SourceSpan.Length)
            .Should().Be("job.SaveAsync(state)");
        diagnostics.Should().Contain(d => d.GetMessage().Contains("List<TState>'"));
    }

    [Fact]
    public async Task Spec0068_FR005_AnEnqueueOfACommandWhoseHandlerHasNoJob_IsReportedAtTheCall() {
        var diagnostics = await AnalyzeAsync(Handler("") + Enqueuer("jobs.EnqueueAsync(new Deploy(), ct)"));

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB004");
        diagnostic.GetMessage().Should().Contain("Sample.App.Deploy").And.Contain("SubjectHandler");
        diagnostic.Location.SourceTree!.ToString().Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
            .Should().Be("jobs.EnqueueAsync(new Deploy(), ct)");
    }

    [Theory]
    // A job's command.
    [InlineData("[Job(\"stacks.deploy\")]", "jobs.EnqueueAsync(new Deploy(), ct)")]
    [InlineData("[Job(\"stacks.deploy\")]", "jobs.EnqueueAsync(new Deploy(), new JobOptions { Delay = TimeSpan.FromDays(1) }, ct)")]
    // A command without a handler in this compilation, and a type parameter: left to the run-time check (FR-006).
    [InlineData("", "jobs.EnqueueAsync(new Sync([]), ct)")]
    [InlineData("", "Generic(new Deploy())")]
    public async Task Spec0068_FR005_AnEnqueueTheBuildCannotFault_IsNotReported(string attributes, string call) {
        var diagnostics = await AnalyzeAsync(Handler(attributes) + Enqueuer(call));

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("[Job(\"documents.ocr\", Queue = \"ocr\", OtherQueues = new[] { \"ocr-premium\" })]", "\"ocr-premuim\"", "'ocr', 'ocr-premium'")]
    [InlineData("[Job(\"documents.ocr\", Queue = \"ocr\")]", "\"ocr-premium\"", "'ocr'")]
    [InlineData("[Job(\"documents.ocr\")]", "\"ocr\"", "'default'")]
    [InlineData("[Job(\"documents.ocr\", OtherQueues = new[] { \"ocr\" })]", "Premium + \"x\"", "'default', 'ocr'")]
    public async Task Spec0084_FR004_AnEnqueueIntoAConstantQueueTheJobDoesNotDeclare_IsReportedAtTheQueue(
        string attributes, string queue, string declared) {
        var call = $"jobs.EnqueueAsync(new Deploy(), new JobOptions {{ Delay = TimeSpan.FromDays(1), Queue = {queue} }}, ct)";

        var diagnostics = await AnalyzeAsync(Handler(attributes) + Enqueuer(call));

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB013");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("Sample.App.Deploy").And.Contain("'documents.ocr'").And.Contain(declared);
        diagnostic.Location.SourceTree!.ToString().Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
            .Should().Be(queue);
    }

    [Theory]
    // A declared queue, the default by name, and none.
    [InlineData("jobs.EnqueueAsync(new Deploy(), new JobOptions { Queue = \"ocr-premium\" }, ct)")]
    [InlineData("jobs.EnqueueAsync(new Deploy(), new JobOptions { Queue = Premium }, ct)")]
    [InlineData("jobs.EnqueueAsync(new Deploy(), new() { Queue = \"ocr\" }, ct)")]
    [InlineData("jobs.EnqueueAsync(new Deploy(), new JobOptions { Queue = null }, ct)")]
    [InlineData("jobs.EnqueueAsync(new Deploy(), new JobOptions(), ct)")]
    // A queue the build cannot read: left to the enqueue's refusal.
    [InlineData("jobs.EnqueueAsync(new Deploy(), new JobOptions { Queue = Pick() }, ct)")]
    [InlineData("jobs.EnqueueAsync(new Deploy(), Options, ct)")]
    public async Task Spec0084_FR004_AnEnqueueIntoADeclaredQueue_OrOneTheBuildCannotRead_IsNotReported(string call) {
        var diagnostics = await AnalyzeAsync(
            Handler("[Job(\"documents.ocr\", Queue = \"ocr\", OtherQueues = new[] { \"ocr-premium\" })]") + Enqueuer(call));

        diagnostics.Should().BeEmpty();
    }

    // Spec 0073: the descriptor carries the scope and the value type a waiting job is found by.
    [Theory]
    [InlineData("JobKey(\"stack\", nameof(Deploy.StackId))", "global::System.Guid")]
    [InlineData("JobKey(\"stack\", nameof(Deploy.Name))", "string")]
    [InlineData("JobKey(\"stack\", nameof(Deploy.Number))", "long")]
    [InlineData("JobKey(\"stack\", nameof(Deploy.Region))", "long")]
    public void Spec0073_FR008_AKeyOfAMember_GivesTheDescriptorItsScopeAndValueType(string key, string valueType) {
        var result = Run(Handler($"[Job(\"stacks.deploy\", WhenWaiting = WhenWaiting.Keep), {key}]"));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should()
            .Contain("KeyScope = \"stack\",")
            .And.Contain($"KeyValueType = typeof({valueType}),");
    }

    [Theory]
    [InlineData("[Job(\"stacks.deploy\", WhenWaiting = WhenWaiting.Keep), JobKey(\"mailbox\")]")]
    [InlineData("[Job(\"stacks.deploy\", WhenWaiting = WhenWaiting.Keep)]")]
    public void Spec0073_FR008_AConstantKeyOrNone_GivesNoScopeOrValueType(string attributes) {
        var result = Run(Handler(attributes));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should().NotContain("KeyScope =").And.NotContain("KeyValueType =");
    }

    [Theory]
    [InlineData("[Job(\"x\"), JobKey(\"stack\", nameof(Deploy.StackId))]", "jobs.FindWaitingAsync<Deploy>(Guid.Empty, ct)", "WhenWaiting.Add")]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Add), JobKey(\"stack\", nameof(Deploy.StackId))]", "jobs.CancelWaitingAsync<Deploy>(Guid.Empty, ct)", "WhenWaiting.Add")]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Keep)]", "jobs.CancelWaitingAsync<Deploy>(\"a\", ct)", "declares no [JobKey] with a member")]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Replace), JobKey(\"mailbox\")]", "jobs.FindWaitingAsync<Deploy>(\"mailbox\", ct)", "declares no [JobKey] with a member")]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Keep), JobKey(\"stack\", nameof(Deploy.StackId))]", "jobs.FindWaitingAsync<Deploy>(\"a\", ct)", "the key is a 'string', but the [JobKey] member of the job of 'SubjectHandler' takes a 'Guid'")]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Keep), JobKey(\"stack\", nameof(Deploy.Number))]", "jobs.CancelWaitingAsync<Deploy>(Guid.Empty, ct)", "the key is a 'Guid', but the [JobKey] member of the job of 'SubjectHandler' takes a 'long'")]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Keep), JobKey(\"stack\", nameof(Deploy.Name))]", "jobs.CancelWaitingAsync<Deploy>(42, ct)", "the key is a 'long', but the [JobKey] member of the job of 'SubjectHandler' takes a 'string'")]
    [InlineData("", "jobs.FindWaitingAsync<Deploy>(\"a\", ct)", "its handler 'SubjectHandler' declares no [Job]")]
    public async Task Spec0073_FR008_AKeyThatNamesNoOneWaitingJob_IsReportedAtTheCall(string attributes, string call,
        string reason) {
        var diagnostics = await AnalyzeAsync(Handler(attributes) + Enqueuer(call));

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB012");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("Sample.App.Deploy").And.Contain(reason);
        diagnostic.Location.SourceTree!.ToString().Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
            .Should().Be(call);
    }

    [Theory]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Keep), JobKey(\"stack\", nameof(Deploy.StackId))]", "jobs.FindWaitingAsync<Deploy>(Guid.Empty, ct)")]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Replace), JobKey(\"stack\", nameof(Deploy.Name))]", "jobs.CancelWaitingAsync<Deploy>(\"a\", ct)")]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Keep), JobKey(\"stack\", nameof(Deploy.Number))]", "jobs.FindWaitingAsync<Deploy>(42, ct)")]
    [InlineData("[Job(\"x\", WhenWaiting = WhenWaiting.Keep), JobKey(\"stack\", nameof(Deploy.Region))]", "jobs.CancelWaitingAsync<Deploy>((long)Region.South, ct)")]
    // A command without a handler in this compilation, and a type parameter: left to the run-time check.
    [InlineData("", "jobs.FindWaitingAsync<Sync>(\"a\", ct)")]
    [InlineData("", "GenericFind<Deploy>()")]
    public async Task Spec0073_FR008_AKeyThatNamesOneWaitingJob_OrACallTheBuildCannotJudge_IsNotReported(string attributes,
        string call) {
        var diagnostics = await AnalyzeAsync(Handler(attributes) + Enqueuer(call));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void Spec0069_FR001_AScheduledJob_GetsItsScheduleInItsDescriptor_WithTheCodeThatCreatesItsCommand() {
        var result = Run(Handler("[Job(\"reports.nightly\"), Schedule(Cron = \"0 3 * * *\", TimeZone = \"Europe/Vienna\")]"));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should()
            .Contain("Schedule = new global::Elarion.Abstractions.Jobs.JobSchedule")
            .And.Contain("Cron = \"0 3 * * *\",")
            .And.Contain("TimeZone = \"Europe/Vienna\",")
            .And.Contain("CreateCommand = static () => new global::Sample.App.Deploy(),")
            .And.NotContain("Every =")
            .And.NotContain("Enabled =");
    }

    [Fact]
    public void Spec0069_FR001_AnInterval_AndAPlaceholderThatSwitchesTheSchedule_AreCarriedAsWritten() {
        var result = Run(Handler("[Job(\"stacks.sweep\"), Schedule(Every = \"15m\", Enabled = \"${Jobs:Sweep:Enabled:-true}\")]"));

        result.Diagnostics.Should().BeEmpty();
        Generated(result).Should()
            .Contain("Every = \"15m\",")
            .And.Contain("Enabled = \"${Jobs:Sweep:Enabled:-true}\",")
            .And.NotContain("Cron =");
    }

    [Fact]
    public void Spec0069_FR013_AScheduledJobWithoutAKey_IsKeyedByItsName_AndOneWithAKeyKeepsIt() {
        Generated(Run(Handler("[Job(\"reports.nightly\"), Schedule(Every = \"1h\")]")))
            .Should().Contain("Key = static _ => \"reports.nightly\",");
        Generated(Run(Handler("[Job(\"reports.nightly\"), Schedule(Every = \"1h\"), JobKey(\"stack\", nameof(Deploy.StackId))]")))
            .Should().Contain("Key = __JobKey,").And.NotContain("Key = static _ =>");
        Generated(Run(Handler("[Job(\"stacks.deploy\")]"))).Should().NotContain("Key =");
    }

    [Fact]
    public void Spec0069_FR002_AScheduleOnAHandlerWithoutJob_IsReported() {
        var result = Run(Handler("[Schedule(Every = \"1h\")]"), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB008");
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain("[NodeTimer]");
        Generated(result).Should().NotContain("__JobDescriptor");
    }

    [Theory]
    [InlineData("public sealed class NotAHandler { }")]
    [InlineData("public abstract class BaseHandler : IHandler<Deploy, Result<int>> { public abstract ValueTask<Result<int>> HandleAsync(Deploy request, CancellationToken ct); }")]
    public void Spec0069_FR002_AScheduleOnAClassThatIsNoHandler_IsReported(string declaration) {
        var result = Run(Preamble + $"    [Schedule(Every = \"1h\")]\n    {declaration}\n}}\n", expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELJOB008");
    }

    [Theory]
    [InlineData("Cron = \"0 3 * * *\", Every = \"1h\"", "both Cron and Every")]
    [InlineData("TimeZone = \"Europe/Vienna\"", "neither Cron nor Every")]
    [InlineData("Cron = \"0 3 * *\"", "5 or 6")]
    [InlineData("Cron = \"0 25 * * *\"", "outside the range 0-23")]
    [InlineData("Cron = \"*/0 * * * *\"", "step")]
    [InlineData("Cron = \"0 3 * * MON-XYZ\"", "'XYZ'")]
    [InlineData("Cron = \"0 3 * * *\", TimeZone = \"Mars/Olympus_Mons\"", "not known")]
    [InlineData("Every = \"soon\"", "cannot be read")]
    [InlineData("Every = \"1h\", TimeZone = \"Europe/Vienna\"", "TimeZone belongs to Cron")]
    [InlineData("Every = \"1h\", Enabled = \"yes\"", "neither true nor false")]
    public void Spec0069_FR003_AScheduleThatCannotBeUsed_IsReported_SayingWhy(string arguments, string reason) {
        var result = Run(Handler($"[Job(\"x\"), Schedule({arguments})]"), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB009");
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain(reason);
        Generated(result).Should().NotContain("__JobDescriptor");
    }

    [Theory]
    [InlineData("5s")]
    [InlineData("00:00:09")]
    [InlineData("500ms")]
    public void Spec0069_FR003_FR036_AnIntervalUnderTenSeconds_IsReported_PointingToANodeTimerAndAnEnqueue(string every) {
        var result = Run(Handler($"[Job(\"x\"), Schedule(Every = \"{every}\")]"), expectErrors: true);

        var message = result.Diagnostics.Should().ContainSingle().Which.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        message.Should().Contain("[NodeTimer]").And.Contain("enqueues");
    }

    [Theory]
    [InlineData("Every = \"10s\"")]
    [InlineData("Cron = \"0 0/15 8-18 ? JAN-DEC MON-FRI\"")]
    [InlineData("Cron = \"30 0 3 * * *\", TimeZone = \"UTC\"")]
    [InlineData("Every = \"01:00:00\", Enabled = \"false\"")]
    public void Spec0069_FR003_AUsableSchedule_IsNotReported(string arguments) {
        Run(Handler($"[Job(\"x\"), Schedule({arguments})]")).Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Cron = \"${Jobs:Nightly:Cron}\", TimeZone = \"${Jobs:Nightly:Zone:-Europe/Vienna}\"")]
    [InlineData("Every = \"${Jobs:Sweep:Every:-2s}\"")]
    [InlineData("Every = \"1h\", Enabled = \"${Jobs:Sweep:Enabled}\"")]
    public void Spec0069_FR005_APlaceholder_IsLeftToTheHostsStart(string arguments) {
        Run(Handler($"[Job(\"x\"), Schedule({arguments})]")).Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Sync", "no accessible constructor without parameters")]
    [InlineData("Pinned", "'Region' is required")]
    public void Spec0069_FR004_AScheduleWhoseCommandCannotBeCreatedWithoutAValue_IsReported(string command, string reason) {
        var result = Run(Handler("[Job(\"x\"), Schedule(Every = \"1h\")]", command), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELJOB010");
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain(reason);
    }

    private const string AcrossTenants = "Elarion.Abstractions.MultiTenancy.AcrossTenants";

    [Fact]
    public void Spec0070_FR001_AJobAcrossTenants_MarksItsDescriptor_AsOneOfTheApplicationsOwnStore() {
        var handler = Generated(Run(Handler($"[Job(\"prices.recalculate\"), {AcrossTenants}, NoTransaction]")));

        handler.Should().Contain("OwnStore = true,").And.Contain("RunsInTransaction = false,");
    }

    [Fact]
    public void Spec0070_FR001_AJobWithoutAcrossTenants_LeavesTheFlagAlone() {
        Generated(Run(Handler("[Job(\"stacks.deploy\"), NoTransaction]"))).Should().NotContain("OwnStore");
    }

    [Fact]
    public void Spec0070_FR003_AScheduledJobAcrossTenants_IsNotReported() {
        var handler = Generated(Run(Handler(
            $"[Job(\"prices.recalculate\"), {AcrossTenants}, NoTransaction, Schedule(Cron = \"0 3 * * *\")]")));

        handler.Should().Contain("OwnStore = true,").And.Contain("Schedule = new");
    }

    [Fact]
    public void Spec0070_FR004_AcrossTenantsOnAJobThatRunsInATransaction_IsReported_SayingItHasNone() {
        var result = Run(Handler($"[Job(\"prices.recalculate\"), {AcrossTenants}]"), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELTEN002");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should()
            .Contain("no transaction to run in").And.Contain("[NoTransaction]").And.Contain("ITenantLoop")
            .And.NotContain("enter each tenant");
        Generated(result).Should().NotContain("__JobDescriptor");
    }

    [Fact]
    public void Spec0070_FR004_AcrossTenantsOnAHandlerWithoutJob_IsReported() {
        var result = Run(Handler($"[{AcrossTenants}, NoTransaction]"), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELTEN002");
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain("no [Job]");
    }

    [Theory]
    [InlineData("public sealed class NotAHandler { }")]
    [InlineData("public abstract class BaseHandler : IHandler<Deploy, Result<int>> { public abstract ValueTask<Result<int>> HandleAsync(Deploy request, CancellationToken ct); }")]
    public void Spec0070_FR004_AcrossTenantsOnAClassThatIsNoHandler_IsReported(string declaration) {
        var result = Run(Preamble + $"    [{AcrossTenants}]\n    {declaration}\n}}\n", expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELTEN002");
    }

    [Fact]
    public void Spec0070_FR004_AcrossTenantsOnAJobOfAQuery_IsSaidByTheJobsDiagnostic() {
        var result = Run(Handler($"[Job(\"x\"), {AcrossTenants}, NoTransaction]", "Read"), expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELJOB003");
    }

    private const string Loop =
        "await tenants.ForEachTenantAsync((services, token) => Task.CompletedTask, cancellationToken: ct);";

    [Theory]
    // The loop in the handler's method, and in a local function of it.
    [InlineData("[Job(\"prices.recalculateAll\"), " + AcrossTenants + ", NoTransaction]", Loop)]
    [InlineData("[Job(\"prices.recalculateAll\"), " + AcrossTenants + ", NoTransaction]",
        "await Local(); async Task Local() { " + Loop + " }")]
    // A job of a tenant whose loop the run-time check refuses only when a schedule starts it.
    [InlineData("[Job(\"prices.recalculateAll\")]", Loop)]
    public async Task Spec0070_FR014_AJobThatLoopsOverTheTenants_IsWarnedAtTheCall_NamingTheHandOut(string attributes,
        string body) {
        var diagnostics = await AnalyzeLoopAsync(LoopingHandler(attributes, body));

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELTEN003");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should()
            .Contain("'LoopingHandler'").And.Contain("ITenantJobs.EnqueueInEachAsync")
            .And.Contain("only reads").And.Contain("one result over all tenants");
        diagnostic.Location.SourceTree!.ToString()
            .Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)
            .Should().StartWith("tenants.ForEachTenantAsync(");
    }

    [Theory]
    // A handler that is no job, and a job without the loop.
    [InlineData("", Loop)]
    [InlineData("[Job(\"prices.recalculateAll\"), " + AcrossTenants + ", NoTransaction]",
        "await jobs.EnqueueInEachAsync(new Deploy(), cancellationToken: ct);")]
    // A job that only reads, which keeps the loop and says why.
    [InlineData("[Job(\"reports.usage\"), " + AcrossTenants + ", NoTransaction]",
        "#pragma warning disable ELTEN003 // reads only, and writes one report\n" + Loop
        + "\n#pragma warning restore ELTEN003")]
    public async Task Spec0070_FR014_AHandlerWithoutJob_AJobWithoutTheLoop_AndASuppressedLoop_AreNotWarned(
        string attributes, string body) {
        var diagnostics = await AnalyzeLoopAsync(LoopingHandler(attributes, body));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0070_FR014_ALoopInAServiceTheJobCalls_IsNotSeen() {
        var source = LoopingHandler("[Job(\"prices.recalculateAll\"), " + AcrossTenants + ", NoTransaction]",
                         "await new Looper(tenants).RunAsync(ct);")
                     + """

                       namespace Sample.App {
                           public sealed class Looper(Elarion.Sql.Tenancy.ITenantLoop tenants) {
                               public async Task RunAsync(CancellationToken ct) {
                                   await tenants.ForEachTenantAsync((services, token) => Task.CompletedTask, cancellationToken: ct);
                               }
                           }
                       }

                       """;

        (await AnalyzeLoopAsync(source)).Should().BeEmpty();
    }

    // A handler that injects the loop across tenants and the hand-out, with `body` in its HandleAsync.
    private static string LoopingHandler(string attributes, string body) {
        return Preamble + $$"""
                                {{attributes}}
                                public sealed class LoopingHandler(Elarion.Sql.Tenancy.ITenantLoop tenants, Elarion.Sql.Tenancy.ITenantJobs jobs) : IHandler<Deploy, Result<int>> {
                                    public async ValueTask<Result<int>> HandleAsync(Deploy request, CancellationToken ct) {
                                        {{body}}
                                        return Result<int>.Success(1);
                                    }
                                }
                            }

                            """;
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeLoopAsync(string source) {
        var ct = TestContext.Current.CancellationToken;
        var compilation = Compile(source);
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return await compilation.WithAnalyzers([new TenantLoopInJobAnalyzer()]).GetAnalyzerDiagnosticsAsync(ct);
    }

    [Fact]
    public void IrrelevantEdit_ReusesHandlerOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new HandlerRegistrationGenerator(),
            Handler("[Job(\"stacks.deploy\", WhenWaiting = WhenWaiting.Keep), JobKey(\"stack\", nameof(Deploy.StackId)), "
                    + "Schedule(Cron = \"0 3 * * *\")]"),
            "Handlers", "JobSites", "JobKeySites", "ScheduleSites");
    }

    private static string Handler(string attributes, string request = "Deploy") {
        var signature = request == "Changed"
            ? "IHandler<Changed> { public ValueTask<Result> HandleAsync(Changed request, CancellationToken ct) => ValueTask.FromResult(Result.Success()); }"
            : $"IHandler<{request}, Result<int>> {{ public ValueTask<Result<int>> HandleAsync({request} request, CancellationToken ct) => ValueTask.FromResult(Result<int>.Success(1)); }}";
        return Preamble + $"    {attributes}\n    public sealed class SubjectHandler : {signature}\n}}\n";
    }

    private static string TwoHandlers(string first, string second) {
        return Preamble +
               $$"""
                     public sealed record Backup(Guid StackId) : ICommand;

                     {{first}}
                     public sealed class SubjectHandler : IHandler<Deploy, Result<int>> {
                         public ValueTask<Result<int>> HandleAsync(Deploy request, CancellationToken ct) => ValueTask.FromResult(Result<int>.Success(1));
                     }

                     {{second}}
                     public sealed class BackupHandler : IHandler<Backup> {
                         public ValueTask<Result> HandleAsync(Backup request, CancellationToken ct) => ValueTask.FromResult(Result.Success());
                     }
                 }

                 """;
    }

    // A class that enqueues, after the handler's namespace.
    private static string Enqueuer(string call) {
        return $$"""

                 namespace Sample.Callers {
                     using System;
                     using System.Threading;
                     using System.Threading.Tasks;
                     using Elarion.Abstractions;
                     using Elarion.Abstractions.Jobs;
                     using Sample.App;

                     public sealed class Caller(IJobs jobs) {
                         public async Task RunAsync(CancellationToken ct) {
                             await {{call}};
                         }

                         private ValueTask<EnqueuedJob> Generic<T>(T command) where T : class, ICommand => jobs.EnqueueAsync(command);

                         private ValueTask<JobInfo?> GenericFind<T>() where T : class, ICommand => jobs.FindWaitingAsync<T>("a");

                         private const string Premium = "ocr-premium";

                         private static readonly JobOptions Options = new() { Queue = "elsewhere" };

                         private static string Pick() => "elsewhere";
                     }
                 }

                 """;
    }

    private static CSharpCompilation Compile(string source) {
        var ct = TestContext.Current.CancellationToken;
        return CSharpCompilation.Create(
            "JobGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source) {
        var ct = TestContext.Current.CancellationToken;
        var compilation = Compile(source);
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return await compilation.WithAnalyzers([new JobEnqueueAnalyzer()]).GetAnalyzerDiagnosticsAsync(ct);
    }

    // Runs the handler generator (with the module skeleton the module services generator adds in a real build) and
    // asserts the source and everything generated compile, unless the test expects an error.
    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false) {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = Compile(source);
        compilation.GetDiagnostics(ct).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new HandlerRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        var result = driver.GetRunResult();
        if (!expectErrors)
            output.GetDiagnostics(ct).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Should().BeEmpty();

        return result;
    }

    private static string Generated(GeneratorDriverRunResult result) {
        return File(result, "Sample_App_SubjectHandler.g.cs");
    }

    private static string Module(GeneratorDriverRunResult result) {
        return File(result, "AppHandlerExtensions.g.cs");
    }

    private static string File(GeneratorDriverRunResult result, string name) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), name, StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
    }
}
