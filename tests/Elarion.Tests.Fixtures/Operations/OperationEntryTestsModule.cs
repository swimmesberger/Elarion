using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Modules;

namespace Elarion.Tests.Operations;

// The operations and handlers the tests of spec 0086 reach through the framework's transports. The build writes their
// pipelines (the authorization decorator of an operation, the guard of a handler that is no operation), their
// registration and their routes on the named bus, as for an application's module: a test sees what a caller or the
// application sees, never a decorator it composed itself.

/// <summary>The module of the operations and handlers the tests of spec 0086 call.</summary>
[AppModule("OperationEntryTests")]
public static partial class OperationEntryTestsModule;

/// <summary>What the handlers of this module ran, in order, as a test reads it: the host registers one per host.</summary>
public sealed class HandlerRuns {
    private readonly ConcurrentQueue<string> _ran = new();

    /// <summary>The names of the handlers that ran, in the order they ran.</summary>
    public IReadOnlyList<string> Ran => [.. _ran];

    /// <summary>Records that <paramref name="handler"/> ran.</summary>
    public void Add(string handler) {
        _ran.Enqueue(handler);
    }
}

/// <summary>
/// The code an operation of this module runs while it serves its caller, which the test that hosts the module gives:
/// a call through a transport, from inside an admitted operation.
/// </summary>
public sealed class RelayCall(Func<IServiceProvider, CancellationToken, ValueTask<string>> run) {
    /// <summary>Runs the test's code with the services of the operation's scope.</summary>
    public ValueTask<string> RunAsync(IServiceProvider services, CancellationToken ct) {
        return run(services, ct);
    }
}

/// <summary>A record a caller may touch only as its owner.</summary>
public sealed record EntryNote;

/// <summary>A handler that is no operation: the application sends it, no caller reaches it.</summary>
public sealed class WritePage(HandlerRuns runs) : IHandler<WritePage.Command, Result<string>> {
    public sealed record Command(string Page) : ICommand;

    public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        runs.Add(nameof(WritePage));
        return ValueTask.FromResult(Result<string>.Success("written " + request.Page));
    }
}

/// <summary>A handler that is no operation and answers no <see cref="Result"/>, so a refusal cannot be its answer.</summary>
public sealed class CountPages(HandlerRuns runs) : IHandler<CountPages.Query, int> {
    public sealed record Query : IQuery;

    public ValueTask<int> HandleAsync(Query request, CancellationToken ct) {
        runs.Add(nameof(CountPages));
        return ValueTask.FromResult(3);
    }
}

/// <summary>A stream handler that is no operation.</summary>
public sealed class TailPages(HandlerRuns runs) : IStreamHandler<TailPages.Request, string> {
    public sealed record Request;

    public ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(Request request, CancellationToken ct) {
        runs.Add(nameof(TailPages));
        return ValueTask.FromResult(Result<IAsyncEnumerable<string>>.Success(Pages(ct)));
    }

    private static async IAsyncEnumerable<string> Pages([EnumeratorCancellation] CancellationToken ct) {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return "page";
    }
}

/// <summary>An operation with its operation permission, <c>entry.target</c>: what a transport reaches.</summary>
[Operation("entry.target")]
public sealed class Target(HandlerRuns runs) : IHandler<Target.Command, Result<string>> {
    public sealed record Command : ICommand;

    public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        runs.Add(nameof(Target));
        return ValueTask.FromResult(Result<string>.Success("target ran"));
    }
}

/// <summary>A stream operation with its operation permission, <c>entry.targetStream</c>.</summary>
[Operation("entry.targetStream")]
public sealed class TargetStream(HandlerRuns runs) : IStreamHandler<TargetStream.Request, string> {
    public sealed record Request;

    public ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(Request request, CancellationToken ct) {
        runs.Add(nameof(TargetStream));
        return ValueTask.FromResult(Result<IAsyncEnumerable<string>>.Success(Items(ct)));
    }

    private static async IAsyncEnumerable<string> Items([EnumeratorCancellation] CancellationToken ct) {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return "streamed";
    }
}

/// <summary>
/// An operation, <c>entry.relay</c>, whose handler runs the test's <see cref="RelayCall"/> once its caller was admitted,
/// and answers what that call answered.
/// </summary>
[Operation("entry.relay")]
public sealed class Relay(RelayCall call, IServiceProvider services, HandlerRuns runs)
    : IHandler<Relay.Command, Result<string>> {
    public sealed record Command : ICommand;

    public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        runs.Add(nameof(Relay));
        return await call.RunAsync(services, ct);
    }
}

/// <summary>An operation that requires the permission <c>entry.stamp</c> of its callers.</summary>
[Operation]
[RequirePermission("entry", "stamp")]
public sealed class Stamp(HandlerRuns runs) : IHandler<Stamp.Command, Result<string>> {
    public sealed record Command : ICommand;

    public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        runs.Add(nameof(Stamp));
        return ValueTask.FromResult(Result<string>.Success("stamped"));
    }
}

/// <summary>
/// An operation that requires the role <c>Admin</c> of its callers. A module does not know the application's roles
/// (ELAUTH015, which this project does not report); this one stands for an application's operation that requires one.
/// </summary>
[Operation]
[RequireRole("Admin")]
public sealed class Archive(HandlerRuns runs) : IHandler<Archive.Command, Result<string>> {
    public sealed record Command : ICommand;

    public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        runs.Add(nameof(Archive));
        return ValueTask.FromResult(Result<string>.Success("archived"));
    }
}

/// <summary>
/// An operation, <c>entry.publish</c>, whose handler sends a handler that is no operation and two operations its caller
/// may not call, and answers what each answered.
/// </summary>
[Operation("entry.publish")]
public sealed class Publish(IHandlerSender sender, HandlerRuns runs) : IHandler<Publish.Command, Result<string>> {
    public sealed record Command : ICommand;

    public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        runs.Add(nameof(Publish));
        var written = await sender.SendAsync<WritePage.Command, string>(new WritePage.Command("1"), ct);
        var stamped = await sender.SendAsync<Stamp.Command, string>(new Stamp.Command(), ct);
        var archived = await sender.SendAsync<Archive.Command, string>(new Archive.Command(), ct);
        return string.Join(", ", Answer(written), Answer(stamped), Answer(archived));
    }

    private static string Answer(Result<string> result) {
        return result.IsSuccess ? result.Value : result.Error.Kind.ToString();
    }
}

/// <summary>
/// A stream operation, <c>entry.tail</c>, each of whose three steps sends a handler that is no operation and yields what
/// it answered.
/// </summary>
[Operation("entry.tail")]
public sealed class Tail(IHandlerSender sender, HandlerRuns runs) : IStreamHandler<Tail.Request, string> {
    public sealed record Request;

    public ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(Request request, CancellationToken ct) {
        runs.Add(nameof(Tail));
        return ValueTask.FromResult(Result<IAsyncEnumerable<string>>.Success(Steps(ct)));
    }

    private async IAsyncEnumerable<string> Steps([EnumeratorCancellation] CancellationToken ct) {
        for (var step = 1; step <= 3; step++) {
            await Task.Yield();
            var written = await sender.SendAsync<WritePage.Command, string>(new WritePage.Command($"{step}"), ct);
            yield return written.IsSuccess ? written.Value : written.Error.Kind.ToString();
        }
    }
}

/// <summary>A handler that is no operation with a resource rule: only the owner of the note may read it.</summary>
[RequireResource(typeof(EntryNote))]
public sealed class ReadNote(HandlerRuns runs) : IHandler<ReadNote.Query, Result<string>> {
    public sealed record Query(string Id) : IQuery;

    public ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) {
        runs.Add(nameof(ReadNote));
        return ValueTask.FromResult(Result<string>.Success("note " + request.Id));
    }
}

/// <summary>
/// An operation, <c>entry.readOwnNote</c>, with its operation permission and a resource rule: a caller needs the
/// permission and must own the note, and the application that sends it is asked only the second (spec 0088, scenario
/// "The application sends a handler and it runs").
/// </summary>
[Operation("entry.readOwnNote")]
[RequireResource(typeof(EntryNote))]
public sealed class ReadOwnNote(HandlerRuns runs) : IHandler<ReadOwnNote.Query, Result<string>> {
    public sealed record Query(string Id) : IQuery;

    public ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) {
        runs.Add(nameof(ReadOwnNote));
        return ValueTask.FromResult(Result<string>.Success("own note " + request.Id));
    }
}

/// <summary>
/// An operation, <c>entry.readNotes</c>, that takes ids from its caller and sends <see cref="ReadNote"/> for each,
/// answering what each answered.
/// </summary>
[Operation("entry.readNotes")]
public sealed class ReadNotes(IHandlerSender sender) : IHandler<ReadNotes.Query, Result<string>> {
    public sealed record Query(IReadOnlyList<string> Ids) : IQuery;

    public async ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) {
        var answers = new List<string>();
        foreach (var id in request.Ids) {
            var read = await sender.SendAsync<ReadNote.Query, string>(new ReadNote.Query(id), ct);
            answers.Add(read.IsSuccess ? read.Value : read.Error.Kind.ToString());
        }

        return string.Join(", ", answers);
    }
}

/// <summary>An integration event the in-memory bus delivers.</summary>
public sealed record PageTouched(string Page) : IIntegrationEvent;

/// <summary>
/// A consumer of the method form, which is no operation: its delivery sends <see cref="Archive"/>, which requires a role
/// of its callers, and records what it answered. (A consumer of the handler form of an integration event claims the
/// event in the inbox, in the unit of work of a database, which these tests do not have.)
/// </summary>
[Service]
public sealed class ArchiveTouchedPage(IHandlerSender sender, HandlerRuns runs) {
    [ConsumeEvent]
    public async Task OnPageTouched(PageTouched touched, CancellationToken ct) {
        var archived = await sender.SendAsync<Archive.Command, string>(new Archive.Command(), ct);
        runs.Add(nameof(ArchiveTouchedPage) + ": " + (archived.IsSuccess ? archived.Value : archived.Error.Kind.ToString()));
    }
}

/// <summary>A domain event that names a note.</summary>
public sealed record NoteTouched(string Id) : IDomainEvent;

/// <summary>
/// An event consumer of the handler form, which is no operation: its delivery, which has no user, sends
/// <see cref="ReadNote"/>, whose resource rule needs one, and records what it answered.
/// </summary>
[ConsumeEvent]
public sealed class ReadTouchedNote(IHandlerSender sender, HandlerRuns runs) : IHandler<NoteTouched> {
    public async ValueTask<Result> HandleAsync(NoteTouched request, CancellationToken ct) {
        var read = await sender.SendAsync<ReadNote.Query, string>(new ReadNote.Query(request.Id), ct);
        runs.Add(nameof(ReadTouchedNote) + ": " + (read.IsSuccess ? read.Value : read.Error.Kind.ToString()));
        return Result.Success();
    }
}

/// <summary>A domain event on which <see cref="RelayOnTouched"/> runs the test's code.</summary>
public sealed record RelayTouched : IDomainEvent;

/// <summary>
/// An event consumer of the handler form, which is no operation: its delivery runs the test's <see cref="RelayCall"/>
/// with the services of the delivery's scope, as a consumer's own code would, and records what it answered.
/// </summary>
[ConsumeEvent]
public sealed class RelayOnTouched(RelayCall call, IServiceProvider services, HandlerRuns runs) : IHandler<RelayTouched> {
    public async ValueTask<Result> HandleAsync(RelayTouched request, CancellationToken ct) {
        runs.Add(nameof(RelayOnTouched) + ": " + await call.RunAsync(services, ct));
        return Result.Success();
    }
}
