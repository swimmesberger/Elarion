using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>
/// The options of incoming webhooks, beside the secrets of the receivers (<c>Elarion:WebhookReceivers:{name}:Secrets</c>). Read once, when
/// the host starts.
/// </summary>
public sealed class WebhookReceiversOptions {
    /// <summary>The section of the configuration.</summary>
    public const string SectionName = "Elarion:WebhookReceivers";

    /// <summary>What the URL of a receiver starts with. Defaults to <c>/webhooks</c>.</summary>
    public string Path { get; set; } = "/webhooks";

    /// <summary>How large the body of a webhook may be. Defaults to one megabyte.</summary>
    public int MaxBodyBytes { get; set; } = 1024 * 1024;

    internal void ReadFrom(IConfiguration section) {
        if (section[nameof(Path)] is { } path && !string.IsNullOrWhiteSpace(path)) Path = path.Trim();
        if (section[nameof(MaxBodyBytes)] is { } bytes && !string.IsNullOrWhiteSpace(bytes))
            MaxBodyBytes = int.TryParse(bytes, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    internal void Check() {
        if (MaxBodyBytes < 1) throw new InvalidOperationException($"The option '{SectionName}:{nameof(MaxBodyBytes)}' must be a whole number from 1.");
        if (!Path.StartsWith('/') || Path.Length < 2 || Path.EndsWith('/') || Path.AsSpan().ContainsAny("{}*?# "))
            throw new InvalidOperationException($"The option '{SectionName}:{nameof(Path)}' must be a path like /webhooks, without a '/' at the end.");
    }
}
