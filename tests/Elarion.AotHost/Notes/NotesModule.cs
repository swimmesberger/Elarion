using System.Collections.Concurrent;
using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Queues;

namespace Elarion.AotHost.Notes;

/// <summary>A queue in a native binary: sent from a command, handled in batches, and what is dead by a handler of its own.</summary>
[AppModule("Notes")]
public static partial class NotesModule;

/// <summary>What the consumers did, for the script to ask.</summary>
public sealed class PrintedNotes {
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => [.. _lines.Order(StringComparer.Ordinal)];

    public void Add(string line) {
        _lines.Enqueue(line);
    }
}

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
public sealed class NotePrinter(PrintedNotes printed) : IHandler<Batch<PrintNote>> {
    public ValueTask<Result> HandleAsync(Batch<PrintNote> batch, CancellationToken ct) {
        for (var i = 0; i < batch.Count; i++)
            if (batch[i].Text.Length == 0) batch.Fail(i, AppError.BusinessRule("nothing to print"));
            else printed.Add($"{batch[i].Text} x{batch[i].Copies}");
        return ValueTask.FromResult(Result.Success());
    }
}

/// <summary>Notes what could not be printed.</summary>
public sealed class NoteNotPrinted(PrintedNotes printed) : IHandler<DeadMessage<PrintNote>> {
    public ValueTask<Result> HandleAsync(DeadMessage<PrintNote> dead, CancellationToken ct) {
        printed.Add($"failed after {dead.Attempts}: {dead.Error.Message}");
        return ValueTask.FromResult(Result.Success());
    }
}
