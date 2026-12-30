using AwesomeAssertions;
using Elarion.Abstractions.Agents;
using Elarion.Agents;
using Xunit;

namespace Elarion.Tests.Agents;

/// <summary>
/// What every <see cref="IAgentSessionStore"/> does (ADR-0207): the ownership record and the session's files. Each store
/// runs these tests through a subclass.
/// </summary>
public abstract class AgentSessionStoreContract {
    protected abstract ValueTask<IAgentSessionStore> CreateStoreAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AgentSession Session(string id, string owner = "ed", int minute = 0) {
        return new AgentSession {
            Id = id, OwnerId = owner, Agent = "assistant",
            CreatedAt = DateTimeOffset.Parse("2026-12-13T12:00:00Z").AddMinutes(minute)
        };
    }

    private static string NewId() => Guid.CreateVersion7().ToString("N");

    [Fact]
    public async Task A_session_is_found_by_id_with_its_owner() {
        var store = await CreateStoreAsync();
        var id = NewId();
        await store.CreateAsync(Session(id, "ed"), Ct);

        (await store.FindAsync(id, Ct)).Should().Be(Session(id, "ed"));
        (await store.FindAsync(NewId(), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task The_list_holds_one_owners_sessions_newest_first() {
        var store = await CreateStoreAsync();
        var owner = "owner-" + NewId();
        string older = NewId(), newer = NewId(), otherOwner = NewId();
        await store.CreateAsync(Session(older, owner, 1), Ct);
        await store.CreateAsync(Session(newer, owner, 2), Ct);
        await store.CreateAsync(Session(otherOwner, "someone-else", 4), Ct);

        (await store.ListAsync(owner, Ct)).Select(static s => s.Id).Should().Equal(newer, older);
    }

    [Fact]
    public async Task A_title_is_replaced_and_a_deleted_session_is_gone_with_its_files() {
        var store = await CreateStoreAsync();
        var id = NewId();
        await store.CreateAsync(Session(id), Ct);
        await store.SetTitleAsync(id, "Groceries", Ct);
        await store.WriteFileAsync(id, "events.jsonl", "{}\n", false, Ct);

        (await store.FindAsync(id, Ct))!.Title.Should().Be("Groceries");
        (await store.DeleteAsync(id, Ct)).Should().BeTrue();
        (await store.FindAsync(id, Ct)).Should().BeNull();
        (await store.GetFileAsync(id, "events.jsonl", Ct)).Should().BeNull();
        (await store.DeleteAsync(id, Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task A_session_keeps_the_access_mode_it_was_created_with_and_the_one_set_later() {
        var store = await CreateStoreAsync();
        string plain = NewId(), writable = NewId();
        await store.CreateAsync(Session(plain), Ct);
        await store.CreateAsync(Session(writable) with { AccessMode = AgentAccessMode.ReadWrite }, Ct);

        (await store.FindAsync(plain, Ct))!.AccessMode.Should().Be(AgentAccessMode.ReadOnly, "read-only is the default");
        (await store.FindAsync(writable, Ct))!.AccessMode.Should().Be(AgentAccessMode.ReadWrite);
        await store.SetAccessModeAsync(writable, AgentAccessMode.ReadOnly, Ct);
        await store.SetAccessModeAsync(plain, AgentAccessMode.ReadWrite, Ct);
        (await store.FindAsync(writable, Ct))!.AccessMode.Should().Be(AgentAccessMode.ReadOnly);
        (await store.FindAsync(plain, Ct))!.AccessMode.Should().Be(AgentAccessMode.ReadWrite);
        (await store.ListAsync("ed", Ct)).Single(s => s.Id == plain).AccessMode.Should().Be(AgentAccessMode.ReadWrite);
    }

    [Fact]
    public async Task A_file_is_written_appended_and_read_back_with_its_parents_implied() {
        var store = await CreateStoreAsync();
        var id = NewId();
        await store.CreateAsync(Session(id), Ct);

        await store.WriteFileAsync(id, "state/events.jsonl", "a\n", false, Ct);
        await store.WriteFileAsync(id, "state/events.jsonl", "b\n", true, Ct);

        var file = await store.GetFileAsync(id, "state/events.jsonl", Ct);
        file!.Content.Should().Be("a\nb\n");
        file.IsDirectory.Should().BeFalse();
        file.Length.Should().Be(4);
        var parent = await store.GetFileAsync(id, "state", Ct);
        parent!.IsDirectory.Should().BeTrue();
        parent.Content.Should().BeNull();

        await store.WriteFileAsync(id, "state/ü.txt", "ü", false, Ct);
        (await store.GetFileAsync(id, "state/ü.txt", Ct))!.Length.Should().Be(2, "a length counts UTF-8 bytes");

        await store.WriteFileAsync(id, "state/events.jsonl", "c\n", false, Ct);
        (await store.GetFileAsync(id, "state/events.jsonl", Ct))!.Content.Should().Be("c\n");
    }

    [Fact]
    public async Task A_listing_holds_the_direct_children_of_a_directory() {
        var store = await CreateStoreAsync();
        var id = NewId();
        await store.CreateAsync(Session(id), Ct);
        await store.WriteFileAsync(id, "a.txt", "1", false, Ct);
        await store.WriteFileAsync(id, "dir/b.txt", "22", false, Ct);
        await store.WriteFileAsync(id, "dir/sub/c.txt", "333", false, Ct);
        await store.CreateDirectoryAsync(id, "empty", Ct);
        await store.CreateDirectoryAsync(id, "empty", Ct);

        (await store.ListFilesAsync(id, "", Ct)).Select(static f => (f.Path, f.IsDirectory)).Should()
            .Equal(("a.txt", false), ("dir", true), ("empty", true));
        (await store.ListFilesAsync(id, "dir", Ct)).Select(static f => (f.Path, f.IsDirectory, f.Length)).Should()
            .Equal(("dir/b.txt", false, 2L), ("dir/sub", true, 0L));
        (await store.ListFilesAsync(id, "missing", Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Remove_and_rename_take_a_directory_with_everything_under_it() {
        var store = await CreateStoreAsync();
        var id = NewId();
        await store.CreateAsync(Session(id), Ct);
        await store.WriteFileAsync(id, "from/x.txt", "x", false, Ct);
        await store.WriteFileAsync(id, "from/deep/y.txt", "y", false, Ct);
        await store.WriteFileAsync(id, "to/old.txt", "old", false, Ct);
        await store.WriteFileAsync(id, "file.txt", "f", false, Ct);
        await store.WriteFileAsync(id, "target.txt", "t", false, Ct);

        await store.RenameFileAsync(id, "from", "to", Ct);
        await store.RenameFileAsync(id, "file.txt", "target.txt", Ct);

        (await store.GetFileAsync(id, "from", Ct)).Should().BeNull();
        (await store.GetFileAsync(id, "to/deep/y.txt", Ct))!.Content.Should().Be("y");
        (await store.GetFileAsync(id, "to/old.txt", Ct)).Should().BeNull("a rename replaces what is at the destination");
        (await store.GetFileAsync(id, "target.txt", Ct))!.Content.Should().Be("f");

        await store.RemoveFileAsync(id, "to", Ct);
        await store.RemoveFileAsync(id, "missing", Ct);
        (await store.GetFileAsync(id, "to/x.txt", Ct)).Should().BeNull();
        (await store.ListFilesAsync(id, "", Ct)).Select(static f => f.Path).Should().Equal("target.txt");
    }

    [Fact]
    public async Task Sessions_do_not_see_each_others_files() {
        var store = await CreateStoreAsync();
        string first = NewId(), second = NewId();
        await store.CreateAsync(Session(first), Ct);
        await store.CreateAsync(Session(second), Ct);
        await store.WriteFileAsync(first, "a.txt", "1", false, Ct);

        (await store.GetFileAsync(second, "a.txt", Ct)).Should().BeNull();
        (await store.ListFilesAsync(second, "", Ct)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("a/../../escape.txt")]
    [InlineData("a/./b.txt")]
    [InlineData("a//b.txt")]
    [InlineData("a\\b.txt")]
    public async Task A_path_that_leaves_the_session_is_refused(string path) {
        var store = await CreateStoreAsync();
        var id = NewId();
        await store.CreateAsync(Session(id), Ct);

        await FluentActions.Awaiting(async () => await store.WriteFileAsync(id, path, "x", false, Ct))
            .Should().ThrowAsync<ArgumentException>();
    }
}

public sealed class FileSystemAgentSessionStoreTests : AgentSessionStoreContract, IDisposable {
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "elarion-agent-store-" + Guid.CreateVersion7().ToString("N"));

    protected override ValueTask<IAgentSessionStore> CreateStoreAsync() {
        return ValueTask.FromResult<IAgentSessionStore>(new FileSystemAgentSessionStore(_directory));
    }

    [Fact]
    public async Task A_session_written_by_one_store_is_read_by_a_new_one_over_the_same_directory() {
        var id = Guid.CreateVersion7().ToString("N");
        await new FileSystemAgentSessionStore(_directory).CreateAsync(new AgentSession {
            Id = id, OwnerId = "ed", Agent = "assistant", CreatedAt = DateTimeOffset.UnixEpoch
        }, TestContext.Current.CancellationToken);

        (await new FileSystemAgentSessionStore(_directory).FindAsync(id, TestContext.Current.CancellationToken))!
            .OwnerId.Should().Be("ed");
    }

    [Fact]
    public async Task Each_store_of_a_host_with_several_has_sessions_of_its_own() {
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.CreateVersion7().ToString("N");
        var store = new FileSystemAgentSessionStore(_directory);
        await store.InStore("acme").CreateAsync(new AgentSession {
            Id = id, OwnerId = "ed", Store = "acme", Agent = "assistant", CreatedAt = DateTimeOffset.UnixEpoch
        }, ct);

        (await store.InStore("acme").FindAsync(id, ct))!.Store.Should().Be("acme");
        (await store.InStore("globex").FindAsync(id, ct)).Should().BeNull();
        (await store.FindAsync(id, ct)).Should().BeNull();
        (await store.InStore("globex").ListAsync("ed", ct)).Should().BeEmpty();
        (await store.ListAsync("ed", ct)).Should().BeEmpty("the folder of a store is no session");
    }

    [Fact]
    public async Task A_session_id_that_is_not_a_plain_name_is_refused() {
        var store = new FileSystemAgentSessionStore(_directory);
        await FluentActions.Awaiting(async () => await store.FindAsync("../x", TestContext.Current.CancellationToken))
            .Should().ThrowAsync<ArgumentException>();
    }

    public void Dispose() {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }
}
