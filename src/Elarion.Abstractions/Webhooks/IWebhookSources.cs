namespace Elarion.Abstractions.Webhooks;

/// <summary>
/// Knows who may send to a receiver. The default reads <c>Elarion:WebhookReceivers:{name}:Secrets</c> and knows no account; an application
/// with several accounts at one sender registers its own, which reads them from its rows.
/// </summary>
/// <remarks>
/// It is asked at each call, in a scope of its own that has no user and no tenant. An exception is answered with <c>503</c>, and the sender
/// comes again.
/// </remarks>
/// <example>
/// <code>
/// public sealed class PaymentAccounts(ISqlSession db, IColumnProtector protector) : IWebhookSources {
///     public async ValueTask&lt;WebhookSource?&gt; FindAsync(string receiver, string? account, CancellationToken ct) {
///         // Compares the account exactly: one that is found under two spellings would take a recorded webhook twice.
///         …
///     }
/// }
///
/// builder.Services.AddScoped&lt;IWebhookSources, PaymentAccounts&gt;();
/// </code>
/// </example>
public interface IWebhookSources {
    /// <summary>The secrets of a sender, or <see langword="null"/> when it is not known.</summary>
    /// <param name="receiver">The name of the receiver.</param>
    /// <param name="account">The account in the URL, or <see langword="null"/> for the URL without one.</param>
    /// <param name="ct">Cancels the question.</param>
    ValueTask<WebhookSource?> FindAsync(string receiver, string? account, CancellationToken ct);
}

/// <summary>Who may send.</summary>
/// <param name="Secrets">The secrets that count, several while one is replaced.</param>
public sealed record WebhookSource(IReadOnlyList<string> Secrets) {
    /// <summary>
    /// The tenant the webhook is stored and handled in, where one instance serves several tenants. An application without tenants leaves it.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>Its type without the secrets.</summary>
    public override string ToString() {
        return nameof(WebhookSource);
    }
}
