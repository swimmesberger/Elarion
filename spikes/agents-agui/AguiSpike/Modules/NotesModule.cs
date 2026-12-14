using System.Collections.Concurrent;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Results;

namespace AguiSpike.Modules;

// The operations the spike's agent gets: a query it runs without asking, a command it must have approved, and an
// operation that needs a decision only the person may make.

[AppModule("Notes")]
public static partial class NotesModule;

public sealed record Note(int Id, string Title, string Author);

public sealed class NotesStore {
    private int _lastId;

    public ConcurrentQueue<Note> Notes { get; } = new();

    public int NextId() => Interlocked.Increment(ref _lastId);
}

[Handler("notes.list")]
[RequireAuthenticated]
[Description("Lists the notes.")]
public sealed class ListNotes(NotesStore store) : IHandler<ListNotes.Query, Result<ListNotes.NoteList>> {
    public sealed record Query : IQuery;

    public sealed record NoteList(IReadOnlyList<Note> Notes);

    public ValueTask<Result<NoteList>> HandleAsync(Query query, CancellationToken ct) =>
        ValueTask.FromResult<Result<NoteList>>(new NoteList(store.Notes.ToArray()));
}

[Handler("notes.add")]
[RequireAuthenticated]
[Description("Adds a note.")]
public sealed class AddNote(NotesStore store, ICurrentUser user) : IHandler<AddNote.Command, Result<Note>> {
    public sealed record Command([property: StringLength(40, MinimumLength = 1)] string Title) : ICommand;

    public ValueTask<Result<Note>> HandleAsync(Command command, CancellationToken ct) {
        var note = new Note(store.NextId(), command.Title, user.UserId);
        store.Notes.Enqueue(note);
        return ValueTask.FromResult<Result<Note>>(note);
    }
}

public enum ArchiveScope {
    KeepForOthers,
    Everyone
}

[Handler("notes.archive")]
[RequireAuthenticated]
[Description("Archives a note.")]
[RequiresDecision(ArchiveNote.Shared, Options = typeof(ArchiveScope))]
public sealed class ArchiveNote : IHandler<ArchiveNote.Command, Result<ArchiveNote.Archived>> {
    public const string Shared = "notes.archive_shared";

    public sealed record Command(int Id) : ICommand, IDecidingRequest {
        public IReadOnlyList<DecisionAnswer>? Decisions { get; init; }
    }

    public sealed record Archived(int Id, ArchiveScope Scope);

    public ValueTask<Result<Archived>> HandleAsync(Command command, CancellationToken ct) {
        // A shared note: only the person may say whether it goes for everyone.
        if (command.Decision<ArchiveScope>(Shared) is not { } scope)
            return ValueTask.FromResult<Result<Archived>>(AppError.DecisionRequired(Shared,
                "The note is shared; keep it for the others or archive it for everyone?"));
        return ValueTask.FromResult<Result<Archived>>(new Archived(command.Id, scope));
    }
}
