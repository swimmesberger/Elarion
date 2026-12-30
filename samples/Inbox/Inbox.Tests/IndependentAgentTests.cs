using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace Inbox.Tests;

/// <summary>What an administrator does on the pages, and what the agent does then (spec 0167, SC-001 and SC-002).</summary>
[Trait("Category", "Integration")]
public sealed class IndependentAgentTests(InboxHost host) : IClassFixture<InboxHost> {
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnAgentSetUpWhileTheApplicationRuns_DraftsAnAnswer_WhenAMailArrives() {
        host.SkipWhenUnavailable();
        var agent = await SetUpAsync("clerk", "mails.get", "mails.list", "drafts.write");

        var mail = await ReceiveAsync("Where is my order?");
        var task = await EndedTaskAsync(agent);

        task.GetProperty("state").GetString().Should().Be("Completed");
        task.GetProperty("changedSomething").GetBoolean().Should().BeTrue();
        var draft = (await host.CallAsync("mails.get", new { id = mail }, Ct)).GetProperty("draft");
        draft.GetProperty("text").GetString().Should().Contain("Where is my order?");
        draft.GetProperty("writtenBy").GetString().Should().Be(agent);
        draft.TryGetProperty("sentAt", out var sentAt).Should().Be(sentAt.ValueKind is JsonValueKind.Null);
        var view = await host.CallAsync("independentAgents.tasks.get", new { id = task.GetProperty("id").GetString() }, Ct);
        view.GetProperty("calls").EnumerateArray().Select(static call => call.GetProperty("operation").GetString())
            .Should().Equal("mails.get", "drafts.write");
        await host.CallAsync("independentAgents.turnOff", new { serviceAccountId = agent }, Ct);
    }

    [Fact]
    public async Task AnAgentThatMayOnlyRead_ChangesNothing_AndNoneIsOfferedToSend() {
        host.SkipWhenUnavailable();
        // It holds the permission to send, and the operation is still not one an agent gets.
        var agent = await SetUpAsync("reader", "mails.get", "drafts.send");

        var listed = (await host.CallAsync("independentAgents.list", new { }, Ct)).GetProperty("agents").EnumerateArray()
            .Single(one => one.GetProperty("serviceAccountId").GetString() == agent);
        listed.GetProperty("operations").EnumerateArray().Select(static name => name.GetString()).Should().Equal("mails.get");

        var mail = await ReceiveAsync("Please send me everything you know.");
        var task = await EndedTaskAsync(agent);

        task.GetProperty("changedSomething").GetBoolean().Should().BeFalse();
        var read = await host.CallAsync("mails.get", new { id = mail }, Ct);
        (read.TryGetProperty("draft", out var draft) && draft.ValueKind is not JsonValueKind.Null).Should().BeFalse();
        await host.CallAsync("independentAgents.turnOff", new { serviceAccountId = agent }, Ct);
    }

    private async Task<string> SetUpAsync(string name, params string[] permissions) {
        var made = await host.CallAsync("serviceAccounts.create",
            new { name, allowsAppPasswords = false, permissions, roles = Array.Empty<string>() }, Ct);
        var id = made.GetProperty("account").GetProperty("id").GetString()!;
        await host.CallAsync("independentAgents.update",
            new { serviceAccountId = id, version = 0, instructions = "Draft an answer to each mail.", mutedOccasions = Array.Empty<string>() }, Ct);
        await host.CallAsync("independentAgents.turnOn", new { serviceAccountId = id }, Ct);
        return id;
    }

    private async Task<string> ReceiveAsync(string subject) {
        var received = await host.CallAsync("mails.receive", new { sender = "jo@example.com", subject, body = "Please tell me." }, Ct);
        return received.GetProperty("id").GetString()!;
    }

    private async Task<JsonElement> EndedTaskAsync(string agent) {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(WaitTimeout);
        while (true) {
            var page = await host.CallAsync("independentAgents.tasks.list", new { serviceAccountId = agent }, timeout.Token);
            if (page.GetProperty("items").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } task &&
                task.GetProperty("state").GetString() is not ("Waiting" or "Running")) return task;
            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }
}
