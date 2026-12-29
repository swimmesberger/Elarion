using System.Text.Json;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>
/// The webhook events the host under test published (spec 0159): <see cref="ListAsync"/> answers them as a receiver gets them.
/// <see cref="ElarionTestFixture.Webhooks"/>, or <see cref="TenantStoreTestFixture.WebhooksIn"/> for one tenant's store.
/// </summary>
/// <remarks>
/// The host composes the package <c>Elarion.Webhooks</c>. No endpoint is needed: under the fixture each event is written, also one that no
/// endpoint chose. Without an endpoint nothing leaves the machine.
/// </remarks>
/// <example>
/// <code>
/// await host.RunInScopeAsync((services, ct) =&gt; services.GetRequiredService&lt;Invoices&gt;().PayAsync(invoiceId, ct));
///
/// var paid = (await host.Webhooks.ListAsync("invoice.paid")).Should().ContainSingle().Which;
/// paid.Data.GetProperty("number").GetString().Should().Be("2026-0117");
/// </code>
/// </example>
public sealed class ElarionTestWebhooks {
    private readonly ElarionTestFixture _fixture;
    private readonly string? _tenantId;

    internal ElarionTestWebhooks(ElarionTestFixture fixture, string? tenantId) {
        _fixture = fixture;
        _tenantId = tenantId;
    }

    /// <summary>The committed events, oldest first.</summary>
    /// <param name="eventType">The name of a type, <c>invoice.paid</c>; <see langword="null"/> for the events of all types.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The host composes no webhooks.</exception>
    public async Task<IReadOnlyList<TestWebhook>> ListAsync(string? eventType = null, CancellationToken cancellationToken = default) {
        var support = Support(_fixture.Services);
        await using var scope = _fixture.CreateScope(null, _tenantId);
        return TestWebhook.From(await support.ListAsync(scope.ServiceProvider, cancellationToken), eventType);
    }

    internal static IWebhookTestSupport Support(IServiceProvider services) {
        return services.GetService<IWebhookTestSupport>()
               ?? throw new InvalidOperationException(
                   "The host under test composes no webhooks, so it has none to list. Reference the package Elarion.Webhooks in the application (a "
                   + "host on PostgreSQL then registers it), or call AddElarionWebhooks in the host.");
    }
}

/// <summary>The webhook events a test scope sees on its own session (<see cref="ElarionTestScope.Webhooks"/>).</summary>
public sealed class ElarionTestScopeWebhooks {
    private readonly IServiceProvider _services;

    internal ElarionTestScopeWebhooks(IServiceProvider services) {
        _services = services;
    }

    /// <summary>The events as the scope's session sees them, oldest first.</summary>
    /// <param name="eventType">The name of a type, <c>invoice.paid</c>; <see langword="null"/> for the events of all types.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidOperationException">The host composes no webhooks.</exception>
    public async Task<IReadOnlyList<TestWebhook>> ListAsync(string? eventType = null, CancellationToken cancellationToken = default) {
        return TestWebhook.From(await ElarionTestWebhooks.Support(_services).ListAsync(_services, cancellationToken), eventType);
    }
}

/// <summary>A webhook event of the host under test, as a receiver gets it.</summary>
public sealed record TestWebhook {
    private TestWebhook(WebhookEventListing listing) {
        (Id, Type, Body) = listing;
        using var body = JsonDocument.Parse(Body);
        Data = body.RootElement.GetProperty("data").Clone();
    }

    /// <summary>Its id, which a receiver gets as <c>webhook-id</c>.</summary>
    public Guid Id { get; }

    /// <summary>The name of its type.</summary>
    public string Type { get; }

    /// <summary>The JSON a receiver gets, with <c>type</c>, <c>timestamp</c> and <c>data</c>.</summary>
    public string Body { get; }

    /// <summary>The member <c>data</c>: the published record under the names a receiver reads.</summary>
    public JsonElement Data { get; }

    internal static IReadOnlyList<TestWebhook> From(IReadOnlyList<WebhookEventListing> listings, string? eventType) {
        return [.. listings.Where(listing => eventType is null || listing.Type == eventType).Select(static listing => new TestWebhook(listing))];
    }
}
