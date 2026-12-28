using System.ComponentModel;

namespace Elarion.Webhooks;

/// <summary>
/// What the package <c>Elarion.Testing.Sql</c> asks the outgoing webhooks for (spec 0159), so it references none. Not for an application, whose
/// tests use <c>ElarionTestFixture.Webhooks</c>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IWebhookTestSupport {
    /// <summary>
    /// Writes each event from now on, also one that no endpoint chose: a test asks what the application published, and needs no endpoint for
    /// that.
    /// </summary>
    void KeepEveryEvent();

    /// <summary>The events the scope's session sees, oldest first.</summary>
    Task<IReadOnlyList<WebhookEventListing>> ListAsync(IServiceProvider scope, CancellationToken ct);
}

/// <summary>A published webhook event as a test reads it.</summary>
/// <param name="Id">Its id, which the receiver gets as <c>webhook-id</c>.</param>
/// <param name="Type">The name of its type.</param>
/// <param name="Body">The JSON that is sent.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record WebhookEventListing(Guid Id, string Type, string Body);
