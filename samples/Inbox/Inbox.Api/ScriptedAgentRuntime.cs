using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Elarion.Agents;

namespace Inbox.Api;

/// <summary>
/// An agent runtime without a model, so that the sample runs on any machine: it reads the mails its task names and writes the same
/// friendly answer to each. It calls the application's operations the way a runtime with a model does, through the turn, so the
/// rights of the agent's account, its limits and the record of its calls are the real ones. It reads no instructions.
/// </summary>
public sealed partial class ScriptedAgentRuntime : IAgentRuntime {
    /// <inheritdoc />
    public async Task RunTurnAsync(AgentTurn turn, CancellationToken ct) {
        var mails = MailIds().Matches(turn.Message).Select(static match => match.Value).Distinct().ToList();
        // Woken by its schedule or by a person, the task names no mail: look for those nobody answered.
        if (mails.Count == 0) {
            var listed = await CallAsync("mails_list", new JsonObject());
            foreach (var mail in listed.Data?.GetProperty("mails").EnumerateArray() ?? default)
                if (!mail.GetProperty("hasDraft").GetBoolean()) mails.Add(mail.GetProperty("id").GetString()!);
        }

        var report = new List<string>();
        foreach (var id in mails) {
            var read = await CallAsync("mails_get", new JsonObject { ["id"] = id });
            if (!read.Succeeded) {
                report.Add($"I could not read the mail {id}: {read.ErrorCode}.");
                continue;
            }

            var subject = read.Data!.Value.GetProperty("subject").GetString();
            var written = await CallAsync("drafts_write", new JsonObject {
                ["mailId"] = id, ["text"] = $"Hello,\n\nthank you for your mail \"{subject}\". We look into it and answer within two days.\n\nYour team"
            });
            report.Add(written.Succeeded ? $"I drafted an answer to \"{subject}\"." : $"I could not write a draft: {written.ErrorCode}.");
        }

        turn.Emit(new AgentUsage { Model = "script", InputTokens = 0, OutputTokens = 0 });
        turn.Emit(new AgentTurnEnded { Text = report.Count == 0 ? "Every mail has an answer." : string.Join("\n", report) });

        Task<AgentToolReply> CallAsync(string tool, JsonObject arguments) {
            using var document = JsonDocument.Parse(arguments.ToJsonString());
            return turn.CallToolAsync(tool, document.RootElement.Clone(), Guid.CreateVersion7().ToString("N"), ct);
        }
    }

    /// <inheritdoc />
    public ValueTask ForgetSessionAsync(string sessionId, CancellationToken ct) {
        return ValueTask.CompletedTask;
    }

    [GeneratedRegex("[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}")]
    private static partial Regex MailIds();
}
