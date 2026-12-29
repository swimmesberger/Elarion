using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Webhooks;

/// <summary>What the fixture of a test reads of the events.</summary>
internal sealed class WebhookTestSupport : IWebhookTestSupport {
    /// <summary>Whether an event is written that no endpoint chose. Only the fixture of a test sets it.</summary>
    public bool KeepsEveryEvent { get; private set; }

    /// <inheritdoc />
    public void KeepEveryEvent() {
        KeepsEveryEvent = true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<WebhookEventListing>> ListAsync(IServiceProvider scope, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scope);
        var rows = await scope.GetRequiredService<ISqlSession>().QueryAsync<WebhookEventRow>($"{WebhookEventRow.Select} ORDER BY id", ct).ConfigureAwait(false);
        return [.. rows.Select(static row => new WebhookEventListing(row.Id, row.Type, row.Body))];
    }
}
