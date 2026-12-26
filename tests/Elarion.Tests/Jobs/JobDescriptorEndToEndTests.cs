using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Generators;
using Elarion.Jobs;
using Elarion.Queues;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The generated descriptor of a job, run the way the worker will run it (spec 0068, FR-001, FR-021): the module
/// registers it, its command goes to JSON and back, and its dispatch runs the handler's registered pipeline, whose
/// completion stage marks the job done in the transaction. The sample is compiled with the generators, loaded and
/// composed; the job store's update is a fake.
/// </summary>
public sealed class JobDescriptorEndToEndTests {
    private const string Source =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Jobs;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Pipeline;

        #nullable enable
        namespace Sample.App {
            [AppModule("App")]
            public static class AppModule { }

            public sealed record SendReminder : ICommand {
                public Guid InvoiceId { get; init; }
                public string Recipient { get; init; } = "";
                public int Mode { get; init; }
            }

            public sealed record Cleanup(int Days) : ICommand;

            [Job("invoices.sendReminder", Aliases = new[] { "invoices.remind" }, Queue = "mail"), JobKey("invoice", nameof(SendReminder.InvoiceId))]
            public sealed class SendReminderHandler(IJobContext job) : IHandler<SendReminder, Result<string>> {
                public static string? LastRecipient;
                public static int? LastAttempt;

                public ValueTask<Result<string>> HandleAsync(SendReminder request, CancellationToken ct) {
                    LastRecipient = request.Recipient;
                    LastAttempt = job.Attempt;
                    return ValueTask.FromResult(request.Mode switch {
                        1 => Result<string>.Failure(AppError.Conflict("Already paid.", "invoices.paid")),
                        2 => Result<string>.Failure(AppError.RetryAfter(TimeSpan.FromMinutes(10))),
                        _ => Result<string>.Success("sent")
                    });
                }
            }

            [Job("maintenance.cleanup"), NoTransaction]
            public sealed class CleanupHandler : IHandler<Cleanup> {
                public ValueTask<Result> HandleAsync(Cleanup request, CancellationToken ct) => ValueTask.FromResult(Result.Success());
            }

            public sealed record SendNotice(string Text) : ICommand;

            // An operation and a job: an admin may send the notice now, and the worker sends it later.
            [Job("notices.send"), NoTransaction, Operation("notices.send"), RequireRole("Admin")]
            public sealed class SendNoticeHandler : IHandler<SendNotice, Result<string>> {
                public static string? LastText;

                public ValueTask<Result<string>> HandleAsync(SendNotice request, CancellationToken ct) {
                    LastText = request.Text;
                    return ValueTask.FromResult(Result<string>.Success("sent"));
                }
            }
        }
        """;

    // The canonical options of a host hold the framework's context and the modules' contexts; the dynamically compiled
    // sample has no generated context, so its types are resolved by reflection here.
    private static readonly JsonSerializerOptions CanonicalOptions = new(JsonSerializerDefaults.Web) {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(ElarionFrameworkJsonContext.Default, new DefaultJsonTypeInfoResolver())
    };

    private static Assembly? _compiled;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Spec0068_FR001_TheModule_RegistersADescriptorPerJob_WithItsDeclaredRules() {
        var (assembly, provider) = Compose();
        using var _ = provider;

        var jobs = provider.GetServices<JobDescriptor>().OrderBy(static job => job.Name).ToList();

        jobs.Select(static job => job.Name).Should().Equal("invoices.sendReminder", "maintenance.cleanup", "notices.send");
        var reminder = jobs[0];
        reminder.Aliases.Should().Equal("invoices.remind");
        reminder.Module.Should().Be("App");
        reminder.Queue.Should().Be("mail");
        reminder.HandlerType.Should().Be(assembly.GetType("Sample.App.SendReminderHandler"));
        reminder.CommandType.Should().Be(assembly.GetType("Sample.App.SendReminder"));
        reminder.RunsInTransaction.Should().BeTrue();
        jobs[1].RunsInTransaction.Should().BeFalse();
        jobs[1].Key.Should().BeNull();
        provider.GetRequiredService<JobCatalog>().TryGetByName("invoices.remind", out var byFormerName).Should().BeTrue();
        byFormerName.Should().BeSameAs(reminder);
    }

    [Fact]
    public void Spec0068_FR008_TheKey_IsTheScopeAndTheMembersValue() {
        var (assembly, provider) = Compose();
        using var _ = provider;
        var reminder = provider.GetRequiredService<JobCatalog>().For(assembly.GetType("Sample.App.SendReminder")!);
        var invoice = Guid.CreateVersion7();

        reminder.Key!(Command(assembly, invoice, "a@example.com", 0)).Should().Be("invoice:" + invoice.ToString("D"));
    }

    [Fact]
    public async Task Spec0068_FR001_AStoredCommand_IsReadBack_AndRunThroughTheHandlersPipeline_WhichMarksTheJobDone() {
        var (assembly, provider) = Compose();
        await using var _ = provider;
        var reminder = provider.GetRequiredService<JobCatalog>().For(assembly.GetType("Sample.App.SendReminder")!);
        var stored = reminder.Serialize(Command(assembly, Guid.CreateVersion7(), "a@example.com", 0), CanonicalOptions);

        using var scope = provider.CreateScope();
        var command = reminder.Deserialize(stored, CanonicalOptions);
        var completion = new FakeCompletion();
        Begin(scope, command, completion, attempt: 2);

        var error = await reminder.DispatchAsync(scope.ServiceProvider, command, Ct);

        error.Should().BeNull();
        stored.Should().Contain("\"recipient\":\"a@example.com\"");
        Static(assembly, "LastRecipient").Should().Be("a@example.com");
        Static(assembly, "LastAttempt").Should().Be(2);
        completion.Calls.Should().Be(1);
        scope.ServiceProvider.GetRequiredService<MessageRun>().CompletedInTransaction.Should().BeTrue();
    }

    [Theory]
    [InlineData(1, "invoices.paid")]
    [InlineData(2, ErrorCodes.RetryAfter)]
    public async Task Spec0068_FR001_AFailedRun_AnswersItsError_AndIsNotMarkedDone(int mode, string code) {
        var (assembly, provider) = Compose();
        await using var _ = provider;
        var reminder = provider.GetRequiredService<JobCatalog>().For(assembly.GetType("Sample.App.SendReminder")!);

        using var scope = provider.CreateScope();
        var command = Command(assembly, Guid.CreateVersion7(), "a@example.com", mode);
        var completion = new FakeCompletion();
        Begin(scope, command, completion);

        var error = await reminder.DispatchAsync(scope.ServiceProvider, command, Ct);

        error!.Code.Should().Be(code);
        completion.Calls.Should().Be(0);
        if (mode == 2) {
            AppError.TryGetRetryAfter(error, out var delay).Should().BeTrue();
            delay.Should().Be(TimeSpan.FromMinutes(10));
        }
    }

    [Fact]
    public async Task Spec0088_FR015_FR017_AJobsHandler_RunsWhenTheApplicationSendsIt_AndWhenTheWorkerDispatchesIt() {
        // A job's handler is no operation: the worker's dispatch runs it, and so does the application when it resolves
        // the handler by its type; no caller reaches it, since it has no way in.
        var (assembly, provider) = Compose();
        await using var _ = provider;
        var commandType = assembly.GetType("Sample.App.SendReminder")!;
        var reminder = provider.GetRequiredService<JobCatalog>().For(commandType);
        var command = Command(assembly, Guid.CreateVersion7(), "outside@example.com", 0);

        using (var scope = provider.CreateScope()) {
            var handler = scope.ServiceProvider.GetRequiredService(
                typeof(IHandler<,>).MakeGenericType(commandType, typeof(Result<string>)));
            var handle = handler.GetType().GetMethod("HandleAsync")!;
            var outside = await (ValueTask<Result<string>>)handle.Invoke(handler, [command, Ct])!;

            outside.IsSuccess.Should().BeTrue();
            Static(assembly, "LastRecipient").Should().Be("outside@example.com");
            scope.ServiceProvider.GetService(
                    typeof(IOperation<,>).MakeGenericType(commandType, typeof(Result<string>)))
                .Should().BeNull("a job's handler has no way in");
        }

        var dispatched = Command(assembly, Guid.CreateVersion7(), "worker@example.com", 0);

        using (var scope = provider.CreateScope()) {
            Begin(scope, dispatched, new FakeCompletion());

            (await reminder.DispatchAsync(scope.ServiceProvider, dispatched, Ct)).Should().BeNull();
            Static(assembly, "LastRecipient").Should().Be("worker@example.com");
        }
    }

    [Theory]
    [InlineData(null, ErrorKind.Unauthorized)]
    [InlineData("Clerk", ErrorKind.Forbidden)]
    [InlineData("Admin", null)]
    public async Task Spec0086_FR032_AJobThatIsAnOperation_ChecksItsCaller_AsAnyOperation(string? role, ErrorKind? refusal) {
        ICurrentUser user = role is null ? new NoUser() : new SignedIn(role);
        var (assembly, provider) = Compose(user);
        await using var _ = provider;
        var commandType = assembly.GetType("Sample.App.SendNotice")!;
        var text = "caller " + role;

        using var scope = provider.CreateScope();
        // A caller reaches the operation through its way in (spec 0088, FR-006).
        var wayInType = typeof(IOperation<,>).MakeGenericType(commandType, typeof(Result<string>));
        var wayIn = scope.ServiceProvider.GetRequiredService(wayInType);
        var answer = await (ValueTask<Result<string>>)wayInType.GetMethod("HandleAsync")!
            .Invoke(wayIn, [Activator.CreateInstance(commandType, text)!, Ct])!;

        if (refusal is null) {
            answer.Value.Should().Be("sent");
            Notice(assembly).Should().Be(text);
        }
        else {
            answer.Error.Kind.Should().Be(refusal.Value);
            Notice(assembly).Should().NotBe(text);
        }
    }

    [Fact]
    public async Task Spec0086_FR032_AJobThatIsAnOperation_IsRunByTheWorker_WithoutAskingWhoMayCall() {
        var (assembly, provider) = Compose();
        await using var _ = provider;
        var commandType = assembly.GetType("Sample.App.SendNotice")!;
        var notice = provider.GetRequiredService<JobCatalog>().For(commandType);
        var command = Activator.CreateInstance(commandType, "from the worker")!;

        using var scope = provider.CreateScope();
        Begin(scope, command, new FakeCompletion());

        (await notice.DispatchAsync(scope.ServiceProvider, command, Ct)).Should().BeNull("the role concerns callers");
        Notice(assembly).Should().Be("from the worker");
    }

    [Fact]
    public async Task Spec0068_FR022_ANoTransactionJob_RunsWithoutTheCompletionStage() {
        var (assembly, provider) = Compose();
        await using var _ = provider;
        var cleanup = provider.GetRequiredService<JobCatalog>().For(assembly.GetType("Sample.App.Cleanup")!);

        using var scope = provider.CreateScope();
        var command = cleanup.Deserialize(cleanup.Serialize(Activator.CreateInstance(cleanup.CommandType, 30)!, CanonicalOptions), CanonicalOptions);
        var completion = new FakeCompletion();
        Begin(scope, command, completion);

        (await cleanup.DispatchAsync(scope.ServiceProvider, command, Ct)).Should().BeNull();
        completion.Calls.Should().Be(0);
    }

    [Fact]
    public void Spec0068_FR001_AStoredNull_IsRefused() {
        var (assembly, provider) = Compose();
        using var _ = provider;
        var reminder = provider.GetRequiredService<JobCatalog>().For(assembly.GetType("Sample.App.SendReminder")!);

        var act = () => reminder.Deserialize("null", CanonicalOptions);

        act.Should().Throw<JsonException>().WithMessage("*invoices.sendReminder*");
    }

    private static object Command(Assembly assembly, Guid invoice, string recipient, int mode) {
        var type = assembly.GetType("Sample.App.SendReminder")!;
        var command = Activator.CreateInstance(type)!;
        type.GetProperty("InvoiceId")!.SetValue(command, invoice);
        type.GetProperty("Recipient")!.SetValue(command, recipient);
        type.GetProperty("Mode")!.SetValue(command, mode);
        return command;
    }

    private static object? Static(Assembly assembly, string field) {
        return assembly.GetType("Sample.App.SendReminderHandler")!.GetField(field)!.GetValue(null);
    }

    private static object? Notice(Assembly assembly) {
        return assembly.GetType("Sample.App.SendNoticeHandler")!.GetField("LastText")!.GetValue(null);
    }

    private static (Assembly Assembly, ServiceProvider Provider) Compose(ICurrentUser? user = null) {
        var assembly = CompileAndLoad();
        var services = new ServiceCollection();
        services.AddSingleton<IUnitOfWork>(new OneUnitOfWork());
        services.AddElarionJobContext();
        services.AddLogging();
        services.AddElarionAuthorization();
        services.AddSingleton(user ?? new NoUser());
        assembly.GetType("Sample.App.AppModuleElarionModuleServices")!
            .GetMethod("ConfigureDefaultServices", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);
        return (assembly, services.BuildServiceProvider());
    }

    private static Assembly CompileAndLoad() {
        if (_compiled is not null) return _compiled;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Elarion.Tests.JobDescriptorEndToEnd.Sample",
            [CSharpSyntaxTree.ParseText(Source, parseOptions, cancellationToken: Ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator(), new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, Ct);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        using var stream = new MemoryStream();
        var emit = output.Emit(stream, cancellationToken: Ct);
        emit.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();
        emit.Success.Should().BeTrue();

        return _compiled = Assembly.Load(stream.ToArray());
    }

    // A worker's scope has no user.
    private sealed class NoUser : ICurrentUser {
        public string UserId => "";
        public string? Email => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => false;
        public bool IsInRole(string role) => false;
    }

    private sealed class SignedIn(string role) : ICurrentUser {
        public string UserId => "user-1";
        public string? Email => null;
        public IReadOnlyList<string> Roles => [role];
        public bool IsAuthenticated => true;
        public bool IsInRole(string candidate) => candidate == role;
    }

    // What the queue and the job store do before they dispatch a job.
    private static JobRun Begin(IServiceScope scope, object command, FakeCompletion completion, int attempt = 1) {
        var id = Guid.CreateVersion7();
        var message = scope.ServiceProvider.GetRequiredService<MessageRun>();
        message.Begin(command, id, attempt, completion.CompleteAsync, static _ => ValueTask.CompletedTask);
        var run = scope.ServiceProvider.GetRequiredService<JobRun>();
        run.Begin(command, id, message);
        return run;
    }

    private sealed class FakeCompletion {
        public int Calls { get; private set; }

        public ValueTask CompleteAsync(CancellationToken ct) {
            Calls++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OneUnitOfWork : IUnitOfWork {
        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            return new ValueTask<IUnitOfWorkScope>(new Scope());
        }

        public ValueTask ResetAsync(CancellationToken ct) => default;

        private sealed class Scope : IUnitOfWorkScope {
            public bool OwnsTransaction => true;
            public ValueTask CommitAsync(CancellationToken ct) => default;
            public ValueTask RollbackAsync(CancellationToken ct) => default;
            public ValueTask CreateSavepointAsync(string name, CancellationToken ct) => default;
            public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) => default;
            public ValueTask DisposeAsync() => default;
        }
    }
}
