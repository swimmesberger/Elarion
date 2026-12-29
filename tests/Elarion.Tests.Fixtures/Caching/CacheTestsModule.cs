using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Previews;
using Elarion.Sql;

namespace Elarion.Tests.Caching;

// The query and the commands of spec 0150's tests, with the pipelines the build writes for them: where the eviction stands
// between the stages is what these tests are about.

/// <summary>The module of a cached note.</summary>
[AppModule("CacheTests")]
public static partial class CacheTestsModule;

/// <summary>What ran on one node, and where a test holds it. The host registers one per host.</summary>
public sealed class CacheProbe {
    private int _reads;

    /// <summary>How often the cached query ran its handler.</summary>
    public int Reads => Volatile.Read(ref _reads);

    /// <summary>Runs in the cached query after it has read, before it answers.</summary>
    public Func<CancellationToken, Task>? AfterRead { get; set; }

    /// <summary>Runs in a command that says so, inside its unit of work or between two of them.</summary>
    public Func<CancellationToken, Task>? InCommand { get; set; }

    /// <summary>What a command last saw when it queried its own change, also when it failed.</summary>
    public string? LastSeenInCommand { get; internal set; }

    internal Task HasReadAsync(CancellationToken ct) {
        Interlocked.Increment(ref _reads);
        return AfterRead?.Invoke(ct) ?? Task.CompletedTask;
    }

    internal Task IsInCommandAsync(CancellationToken ct) {
        return InCommand?.Invoke(ct) ?? Task.CompletedTask;
    }
}

/// <summary>How a command ends after it has written.</summary>
public enum CommandEnd {
    /// <summary>With a success.</summary>
    Succeeds,

    /// <summary>With a failed result.</summary>
    Fails,

    /// <summary>With an exception.</summary>
    Throws
}

/// <summary>The statements of the module's one table.</summary>
internal static class CacheNotes {
    public static Task RenameAsync(ISqlSession sql, string id, string name, CancellationToken ct) {
        return sql.ExecuteAsync($"UPDATE cache_notes SET name = {name} WHERE id = {id}", ct);
    }

    public static Result<string> End(CommandEnd end, string name) {
        return end switch {
            CommandEnd.Fails => AppError.BusinessRule("asked to fail"),
            CommandEnd.Throws => throw new InvalidOperationException("asked to throw"),
            _ => name
        };
    }
}

/// <summary>The cached query.</summary>
[Operation("cacheNotes.get")]
[AllowAnonymous]
[Cacheable(DurationSeconds = 600, Scope = HandlerCacheScope.Global)]
public sealed class GetCacheNote(ISqlSession sql, CacheProbe probe) : IHandler<GetCacheNote.Query, Result<string>> {
    public sealed record Query(string Id) : IQuery;

    public async ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) {
        var name = await sql.QueryValueAsync<string>($"SELECT name FROM cache_notes WHERE id = {request.Id}", ct);
        await probe.HasReadAsync(ct);
        return name ?? "nothing";
    }
}

/// <summary>A command with the eviction every command has.</summary>
[Operation("cacheNotes.rename")]
[AllowAnonymous]
public sealed class RenameCacheNote(ISqlSession sql, CacheProbe probe) : IHandler<RenameCacheNote.Command, Result<string>> {
    public sealed record Command(string Id, string Name, CommandEnd End = CommandEnd.Succeeds) : ICommand;

    public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        await CacheNotes.RenameAsync(sql, request.Id, request.Name, ct);
        await probe.IsInCommandAsync(ct);
        return CacheNotes.End(request.End, request.Name);
    }
}

/// <summary>A command that sends <see cref="RenameCacheNote"/> inside its own transaction, and goes on whatever that one answers.</summary>
[Operation("cacheOuter.rename")]
[AllowAnonymous]
public sealed class RenameCacheNoteWithin(IHandlerSender sender, CacheProbe probe) : IHandler<RenameCacheNoteWithin.Command, Result<string>> {
    public sealed record Command(string Id, string Name, CommandEnd Inner = CommandEnd.Succeeds, CommandEnd Outer = CommandEnd.Succeeds) : ICommand;

    public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        _ = await sender.SendAsync<RenameCacheNote.Command, string>(new RenameCacheNote.Command(request.Id, request.Name, request.Inner), ct);
        await probe.IsInCommandAsync(ct);
        return CacheNotes.End(request.Outer, request.Name);
    }
}

/// <summary>A command that queries what it has just changed.</summary>
[Operation("cacheNotes.renameAndGet")]
[AllowAnonymous]
public sealed class RenameAndGetCacheNote(ISqlSession sql, IHandlerSender sender, CacheProbe probe) : IHandler<RenameAndGetCacheNote.Command, Result<string>> {
    public sealed record Command(string Id, string Name, CommandEnd End = CommandEnd.Succeeds) : ICommand;

    public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        await CacheNotes.RenameAsync(sql, request.Id, request.Name, ct);
        var seen = await sender.SendAsync<GetCacheNote.Query, string>(new GetCacheNote.Query(request.Id), ct);
        probe.LastSeenInCommand = seen.Value;
        return CacheNotes.End(request.End, request.Name);
    }
}

/// <summary>A command that can be previewed.</summary>
[Operation("cacheNotes.renamePreviewed")]
[AllowAnonymous]
public sealed class RenamePreviewedCacheNote(ISqlSession sql) : IHandler<RenamePreviewedCacheNote.Command, Result<RenamePreviewedCacheNote.Outcome>> {
    public sealed record Command(string Id, string Name, bool Preview = false, string? PreviewFingerprint = null) : IPreviewableRequest;

    public sealed record Outcome(string Name) : IPreviewOutcome<Outcome> {
        public string? PreviewFingerprint { get; init; }

        public Outcome WithPreviewFingerprint(string? fingerprint) {
            return this with { PreviewFingerprint = fingerprint };
        }
    }

    public async ValueTask<Result<Outcome>> HandleAsync(Command request, CancellationToken ct) {
        await CacheNotes.RenameAsync(sql, request.Id, request.Name, ct);
        return new Outcome(request.Name);
    }
}

/// <summary>A command that runs once per key.</summary>
[Operation("cacheNotes.renameOnce")]
[AllowAnonymous]
[Idempotent(Scope = IdempotencyScope.Global)]
public sealed class RenameCacheNoteOnce(ISqlSession sql) : IHandler<RenameCacheNoteOnce.Command, Result<string>> {
    public sealed record Command(string Id, string Name) : ICommand;

    public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        await CacheNotes.RenameAsync(sql, request.Id, request.Name, ct);
        return request.Name;
    }
}

/// <summary>A command that commits each of its names by itself.</summary>
[Operation("cacheNotes.renameEach")]
[AllowAnonymous]
[NoTransaction]
public sealed class RenameCacheNoteEach(ISqlSession sql, IUnitOfWork unitOfWork, CacheProbe probe)
    : IHandler<RenameCacheNoteEach.Command, Result<string>> {
    public sealed record Command(string Id, string[] Names, CommandEnd End = CommandEnd.Succeeds) : ICommand;

    public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        foreach (var name in request.Names) {
            await using (var unit = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct)) {
                await CacheNotes.RenameAsync(sql, request.Id, name, ct);
                await unit.CommitAsync(ct);
            }

            await probe.IsInCommandAsync(ct);
        }

        return CacheNotes.End(request.End, request.Names[^1]);
    }
}

/// <summary>A command that writes what no query is cached under.</summary>
[Operation("cacheUnread.write")]
[AllowAnonymous]
public sealed class WriteUnread(ISqlSession sql) : IHandler<WriteUnread.Command, Result<string>> {
    public sealed record Command(string Id, string Name) : ICommand;

    public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        await CacheNotes.RenameAsync(sql, request.Id, request.Name, ct);
        return request.Name;
    }
}

/// <summary>The same, and it says that it evicts.</summary>
[Operation("cacheUnread.writeDeclared")]
[AllowAnonymous]
[CacheInvalidate("cacheOfAnotherHost")]
public sealed class WriteUnreadDeclared(ISqlSession sql) : IHandler<WriteUnreadDeclared.Command, Result<string>> {
    public sealed record Command(string Id, string Name) : ICommand;

    public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
        await CacheNotes.RenameAsync(sql, request.Id, request.Name, ct);
        return request.Name;
    }
}
