using System.Collections.Concurrent;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Settings;
using Elarion.AspNetCore;

namespace Elarion.AotHost.Notes;

/// <summary>
/// A queue in a native binary: sent from a command, handled in batches, and what is dead by a handler of its own. What was
/// printed goes to a journal, which another handler reads and a stream follows, and what was refused is published as an
/// integration event. Letters are the messages of a consumer outside the application, which takes and reports them over HTTP.
/// </summary>
[AppModule("Notes")]
public static partial class NotesModule {
    public static void MapEndpoints(IEndpointRouteBuilder endpoints) {
        endpoints.MapGet("notes/{text}/stream", static (string text) =>
            ElarionHttpResults.ToJournalStreamResult<WatchNote.Query, NoteUpdate>(after => new WatchNote.Query(text, after)));
    }
}

/// <summary>What an operator sets while the binary runs, with limits it checks and a record it describes for a form.</summary>
[SettingDefinitions]
internal static partial class NoteSettings {
    [Setting("notes:copies", Default = 2, Description = "How many copies of a note are printed.")]
    [Range(1, 9)]
    public static partial SettingDefinition<int> Copies { get; }

    [Setting("notes:paper", Description = "The paper of the printer.")]
    public static partial SettingDefinition<NotePaper?> Paper { get; }
}

public sealed record NotePaper {
    [Description("As the printer names it.")]
    [StringLength(20)]
    public required string Tray { get; init; }

    [Range(40, 300)]
    public int GramsPerSquareMetre { get; init; } = 80;
}

/// <summary>What the consumers did, for the script to ask.</summary>
public sealed class PrintedNotes {
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => [.. _lines.Order(StringComparer.Ordinal)];

    public void Add(string line) {
        _lines.Enqueue(line);
    }
}

[Journal("notes", Key = nameof(Text))]
public abstract record NoteEntry(string Text);

[JournalEntry("printed")]
public sealed record NotePrinted(string Text, int Copies) : NoteEntry(Text);

[JournalEntry("note-refused")]
public sealed record NoteRefused(int Attempts, string Reason) : IIntegrationEvent;

[Queue("notes.print", Key = nameof(Text))]
public sealed record PrintNote(string Text, int Copies);

/// <summary>Sends a message per text.</summary>
[Operation("notes.print")]
[HttpEndpoint("notes")]
public sealed class PrintNotes(IQueue<PrintNote> queue) : IHandler<PrintNotes.Command> {
    public sealed record Command(IReadOnlyList<string> Texts) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        await queue.EnqueueManyAsync([.. command.Texts.Select(static text => new PrintNote(text, 2))], ct);
        return Result.Success();
    }
}

/// <summary>What was printed.</summary>
[Operation("notes.list")]
[HttpEndpoint("notes")]
public sealed class ListNotes(PrintedNotes printed) : IHandler<ListNotes.Query, Result<IReadOnlyList<string>>> {
    public sealed record Query : IQuery;

    public ValueTask<Result<IReadOnlyList<string>>> HandleAsync(Query query, CancellationToken ct) {
        return ValueTask.FromResult(Result<IReadOnlyList<string>>.Success(printed.Lines));
    }
}

/// <summary>Prints notes in batches, and refuses an empty one alone.</summary>
public sealed class NotePrinter(IJournal<NoteEntry> journal) : IHandler<Batch<PrintNote>> {
    public async ValueTask<Result> HandleAsync(Batch<PrintNote> batch, CancellationToken ct) {
        List<NoteEntry> done = [];
        for (var i = 0; i < batch.Count; i++)
            if (batch[i].Text.Length == 0) batch.Fail(i, AppError.BusinessRule("nothing to print"));
            else done.Add(new NotePrinted(batch[i].Text, batch[i].Copies));
        await journal.AppendManyAsync(done, ct);
        return Result.Success();
    }
}

/// <summary>Reads the journal of what was printed.</summary>
[ConsumeJournal("printed-notes", Start = JournalStart.Beginning)]
public sealed class PrintedNotesReader(PrintedNotes printed) : IHandler<Batch<NoteEntry>> {
    public ValueTask<Result> HandleAsync(Batch<NoteEntry> batch, CancellationToken ct) {
        foreach (var entry in batch.OfType<NotePrinted>()) printed.Add($"{entry.Text} x{entry.Copies}");
        return ValueTask.FromResult(Result.Success());
    }
}

/// <summary>What a browser is told of a note.</summary>
public sealed record NoteUpdate(int Copies);

/// <summary>Follows the journal of what was printed.</summary>
[Operation("notes.watch")]
public sealed class WatchNote(IJournalReader<NoteEntry> journal) : IStreamHandler<WatchNote.Query, JournalItem<NoteUpdate>> {
    public sealed record Query(string Text, long? After) : IQuery;

    public ValueTask<Result<IAsyncEnumerable<JournalItem<NoteUpdate>>>> HandleAsync(Query query, CancellationToken ct) {
        return journal.ReadAsync(new JournalReadOptions { Key = query.Text, After = query.After },
            static entry => entry is NotePrinted printed ? new NoteUpdate(printed.Copies) : null, ct);
    }
}

/// <summary>Announces what could not be printed.</summary>
public sealed class NoteNotPrinted(IIntegrationEventBus events) : IHandler<DeadMessage<PrintNote>> {
    public async ValueTask<Result> HandleAsync(DeadMessage<PrintNote> dead, CancellationToken ct) {
        await events.PublishAsync(new NoteRefused(dead.Attempts, dead.Error.Message), ct);
        return Result.Success();
    }
}

/// <summary>Notes what was refused.</summary>
[ConsumeEvent]
public sealed class RefusedNotes(PrintedNotes printed) : IHandler<NoteRefused> {
    public ValueTask<Result> HandleAsync(NoteRefused refused, CancellationToken ct) {
        printed.Add($"failed after {refused.Attempts}: {refused.Reason}");
        return ValueTask.FromResult(Result.Success());
    }
}

/// <summary>A letter a postman outside the application delivers.</summary>
[Queue("notes.letters", Key = nameof(Street), InOrder = true, Expires = "1h")]
[ConsumedOutside(MaxAttempts = 3)]
public sealed record DeliverLetter(string Street, string Text);

/// <summary>Sends a letter.</summary>
[Operation("letters.send")]
[HttpEndpoint("letters")]
public sealed class SendLetter(IQueue<DeliverLetter> queue) : IHandler<SendLetter.Command> {
    public sealed record Command(string Street, string Text) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        await queue.EnqueueAsync(new DeliverLetter(command.Street, command.Text), ct);
        return Result.Success();
    }
}

/// <summary>A letter the postman has.</summary>
public sealed record TakenLetter(Guid Id, string Text, int Attempt);

/// <summary>Gives the postman the next letters.</summary>
[Operation("letters.take")]
[HttpEndpoint("letters/take")]
public sealed class TakeLetters(IOutsideConsumer<DeliverLetter> letters) : IHandler<TakeLetters.Command, Result<IReadOnlyList<TakenLetter>>> {
    public sealed record Command(string Postman) : ICommand;

    public async ValueTask<Result<IReadOnlyList<TakenLetter>>> HandleAsync(Command command, CancellationToken ct) {
        var taken = await letters.TakeAsync(command.Postman, new TakeOptions { Max = 10 }, ct);
        return Result<IReadOnlyList<TakenLetter>>.Success(
            [.. taken.Select(static letter => new TakenLetter(letter.Id, letter.Message.Text, letter.Attempt))]);
    }
}

/// <summary>What the postman says of a letter: delivered, or why not.</summary>
[Operation("letters.report")]
[HttpEndpoint("letters/report")]
public sealed class ReportLetter(IOutsideConsumer<DeliverLetter> letters) : IHandler<ReportLetter.Command> {
    public sealed record Command(string Postman, Guid Id, string? Problem) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        return command.Problem is { } problem
            ? await letters.FailAsync(command.Id, command.Postman, AppError.RetryAfter(TimeSpan.FromSeconds(1), problem), ct)
            : await letters.CompleteAsync(command.Id, command.Postman, ct);
    }
}
