using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions.Agents;
using Elarion.Agents;
using Elarion.Agents.Copilot;
using Microsoft.Copilot.Rpc;
using Xunit;

// The SDK marks its session filesystem types as evaluation-only (MCPSDK001); Elarion.Agents.Copilot pins the SDK.
#pragma warning disable MCPSDK001

namespace Elarion.Tests.Agents;

/// <summary>
/// The runtime's session filesystem over the agent session store (ADR-0207), without a runtime: the runtime's absolute
/// paths become the session's relative files, and a missing file is reported as the runtime expects.
/// </summary>
public sealed class AgentSessionFsProviderTests : IDisposable {
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "elarion-agent-fs-" + Guid.CreateVersion7().ToString("N"));
    private readonly FileSystemAgentSessionStore _store;
    private readonly AgentSessionFsProvider _provider;
    private readonly string _id = Guid.CreateVersion7().ToString("N");

    public AgentSessionFsProviderTests() {
        _store = new FileSystemAgentSessionStore(_directory);
        _store.CreateAsync(new AgentSession { Id = _id, OwnerId = "ed", Agent = "assistant", CreatedAt = DateTimeOffset.UnixEpoch },
            CancellationToken.None).AsTask().GetAwaiter().GetResult();
        _provider = new AgentSessionFsProvider(_store, _id);
    }

    // The provider's members are the SDK's protected callbacks; the runtime calls them through the SDK's dispatcher.
    private async Task<T> Call<T>(string name, params object?[] arguments) {
        var method = typeof(AgentSessionFsProvider).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<T>)method.Invoke(_provider, [.. arguments, TestContext.Current.CancellationToken])!;
        return await task;
    }

    private async Task Call(string name, params object?[] arguments) {
        var method = typeof(AgentSessionFsProvider).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(_provider, [.. arguments, TestContext.Current.CancellationToken])!;
    }

    [Fact]
    public async Task The_runtimes_absolute_paths_are_the_sessions_relative_files() {
        await Call("WriteFileAsync", "/session-state/workspace.yaml", "id: 1\n", null);
        await Call("AppendFileAsync", "/session-state/events.jsonl", "{\"a\":1}\n", null);
        await Call("AppendFileAsync", "/session-state/events.jsonl", "{\"b\":2}\n", null);
        await Call("MakeDirectoryAsync", "/session-state/checkpoints", true, null);

        (await _store.GetFileAsync(_id, "session-state/events.jsonl", TestContext.Current.CancellationToken))!.Content
            .Should().Be("{\"a\":1}\n{\"b\":2}\n");
        (await Call<string>("ReadFileAsync", "/session-state/workspace.yaml")).Should().Be("id: 1\n");
        (await Call<IList<string>>("ReadDirectoryAsync", "/session-state")).Should()
            .Equal("checkpoints", "events.jsonl", "workspace.yaml");
        var typed = await Call<IList<SessionFsReaddirWithTypesEntry>>("ReadDirectoryWithTypesAsync", "/session-state");
        typed.Single(static e => e.Name == "checkpoints").Type.Should().Be(SessionFsReaddirWithTypesEntryType.Directory);
        var stat = await Call<SessionFsStatResult>("StatAsync", "/session-state/workspace.yaml");
        stat.IsFile.Should().BeTrue();
        stat.Size.Should().Be(6);
        (await Call<SessionFsStatResult>("StatAsync", "/")).IsDirectory.Should().BeTrue();
    }

    [Fact]
    public async Task A_missing_file_is_not_found_and_renames_and_removals_reach_the_store() {
        (await Call<bool>("ExistsAsync", "/session-state/missing")).Should().BeFalse();
        await FluentActions.Awaiting(() => Call<string>("ReadFileAsync", "/session-state/missing"))
            .Should().ThrowAsync<FileNotFoundException>();
        await FluentActions.Awaiting(() => Call<SessionFsStatResult>("StatAsync", "/session-state/missing"))
            .Should().ThrowAsync<FileNotFoundException>();

        await Call("WriteFileAsync", "/workspace/draft.md", "x", null);
        await Call("RenameAsync", "/workspace/draft.md", "/workspace/final.md");
        (await Call<bool>("ExistsAsync", "/workspace/final.md")).Should().BeTrue();
        await Call("RemoveAsync", "/workspace", true, false);
        (await Call<bool>("ExistsAsync", "/workspace/final.md")).Should().BeFalse();
    }

    public void Dispose() {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }
}
