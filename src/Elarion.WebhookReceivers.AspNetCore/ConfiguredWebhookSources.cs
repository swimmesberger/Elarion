using Elarion.Abstractions.Webhooks;
using Microsoft.Extensions.Configuration;

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>
/// The sources of a host that registers none: the secrets of <c>Elarion:WebhookReceivers:{name}:Secrets</c>, a list or one text, read at each
/// call, so a changed file counts without a restart. It knows no account.
/// </summary>
internal sealed class ConfiguredWebhookSources(IConfiguration configuration) : IWebhookSources {
    /// <inheritdoc />
    public ValueTask<WebhookSource?> FindAsync(string receiver, string? account, CancellationToken ct) {
        return new ValueTask<WebhookSource?>(account is null && SecretsOf(receiver) is { Count: > 0 } secrets ? new WebhookSource(secrets) : null);
    }

    public IReadOnlyList<string> SecretsOf(string receiver) {
        var section = configuration.GetSection(KeyOf(receiver));
        var list = section.GetChildren().Select(static child => child.Value);
        // One text is one secret: that of some senders may have a comma.
        return [.. list.Append(section.Value).OfType<string>().Select(static secret => secret.Trim()).Where(static secret => secret.Length > 0)];
    }

    public static string KeyOf(string receiver) {
        return $"{WebhookReceiversOptions.SectionName}:{receiver}:Secrets";
    }
}
