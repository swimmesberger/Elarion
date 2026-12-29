using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Webhooks;
using Elarion.Paging;

namespace Elarion.Webhooks.Operations;

/// <summary>Lists the event types the application sends.</summary>
public sealed record ListWebhookEventTypes : IQuery;

/// <summary>The event types, by name.</summary>
public sealed record WebhookEventTypeList {
    /// <summary>Those of the modules that are switched on.</summary>
    public required IReadOnlyList<WebhookEventTypeSummary> Items { get; init; }
}

/// <summary>An event type an endpoint can choose.</summary>
public sealed record WebhookEventTypeSummary {
    /// <summary>Its name, which an endpoint chooses it by and a receiver gets as <c>type</c>.</summary>
    public required string Name { get; init; }

    /// <summary>What happened.</summary>
    public string? Description { get; init; }

    /// <summary>The module that sends it.</summary>
    public required string Module { get; init; }

    /// <summary>Whether the caller meets its requirements, and so may let an endpoint get it.</summary>
    public required bool CanBeChosen { get; init; }
}

/// <summary>Lists the event types of the modules that are switched on, by name, and says of each whether the caller may choose it.</summary>
[Operation(WebhooksModule.ListEventTypes, Transports = WebhooksModule.Transports)]
[Description("Lists the event types an endpoint can choose, with what each means and whether the caller may choose it.")]
internal sealed class ListWebhookEventTypesHandler(WebhookCatalog catalog, EndpointAccess access)
    : IHandler<ListWebhookEventTypes, Result<WebhookEventTypeList>> {
    /// <inheritdoc />
    public async ValueTask<Result<WebhookEventTypeList>> HandleAsync(ListWebhookEventTypes query, CancellationToken ct) {
        var items = new List<WebhookEventTypeSummary>(catalog.All.Count);
        foreach (var type in catalog.All)
            items.Add(new WebhookEventTypeSummary {
                Name = type.Name, Description = type.Description, Module = type.Module, CanBeChosen = await access.AllowsAsync(type, ct).ConfigureAwait(false)
            });
        return new WebhookEventTypeList { Items = items };
    }
}

/// <summary>Lists the endpoints, newest first, a page at a time.</summary>
public sealed record ListWebhookEndpoints : IQuery, IKeysetPageRequest {
    /// <inheritdoc />
    [Description("The endCursor of the page before, to read the page after it.")]
    public string? After { get; init; }

    /// <inheritdoc />
    [Description("The startCursor of the page after, to read the page before it.")]
    public string? Before { get; init; }

    /// <summary>How many endpoints a page holds: 100 unless set, which is the most.</summary>
    [Description("How many endpoints a page holds: 100 unless set, which is the most.")]
    public int Size { get; init; } = WebhooksModule.MaxPageSize;
}

/// <summary>A page of endpoints, newest first.</summary>
public sealed record WebhookEndpointPage {
    /// <summary>The endpoints of the page.</summary>
    public required IReadOnlyList<WebhookEndpointSummary> Items { get; init; }

    /// <summary>The cursor of the page's first endpoint: send it as <see cref="ListWebhookEndpoints.Before"/> for the page before.</summary>
    public string? StartCursor { get; init; }

    /// <summary>The cursor of the page's last endpoint: send it as <see cref="ListWebhookEndpoints.After"/> for the page after.</summary>
    public string? EndCursor { get; init; }

    /// <summary>Whether older endpoints follow.</summary>
    public bool HasNext { get; init; }

    /// <summary>Whether newer endpoints precede.</summary>
    public bool HasPrevious { get; init; }
}

/// <summary>An endpoint. Its secret is only in the answer that made it.</summary>
public sealed record WebhookEndpointSummary {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>Where its events go.</summary>
    public required string Url { get; init; }

    /// <summary>What a person called it.</summary>
    public required string Description { get; init; }

    /// <summary>The names of the event types it gets, in the order of the alphabet.</summary>
    public required IReadOnlyList<string> EventTypes { get; init; }

    /// <summary>Whether it gets its events.</summary>
    public required WebhookEndpointState State { get; init; }

    /// <summary>Why it is off; <see langword="null"/> while it is on.</summary>
    public WebhookDisabledReason? DisabledReason { get; init; }

    /// <summary>Since when it is on or off.</summary>
    public required DateTimeOffset StateAt { get; init; }

    /// <summary>Since when it fails without a success. After five days it is switched off.</summary>
    public DateTimeOffset? FailingSince { get; init; }

    /// <summary>When it took an event the last time.</summary>
    public DateTimeOffset? LastSuccessAt { get; init; }

    /// <summary>Until when it is left alone, because its server was away or slow.</summary>
    public DateTimeOffset? RestsUntil { get; init; }

    /// <summary>Why it is left alone.</summary>
    public string? RestReason { get; init; }

    /// <summary>Until when the secret before the last change signs as well.</summary>
    public DateTimeOffset? PreviousSecretUntil { get; init; }

    /// <summary>When it was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Lists the endpoints, newest first, a page at a time: where each is, what it gets, and how it does.</summary>
[Operation(WebhooksModule.ListEndpoints, Transports = WebhooksModule.Transports)]
[Description("Lists the webhook endpoints, newest first, a page at a time: the URL, the event types, whether it is on, and since when it fails.")]
[ProducesError(WebhookErrorCodes.MalformedCursor, ErrorKind.Validation)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
internal sealed class ListWebhookEndpointsHandler(WebhookBrowser webhooks) : IHandler<ListWebhookEndpoints, Result<WebhookEndpointPage>> {
    /// <inheritdoc />
    public async ValueTask<Result<WebhookEndpointPage>> HandleAsync(ListWebhookEndpoints query, CancellationToken ct) {
        if (webhooks.TenantMissing() is { } missing) return missing;

        try {
            return await webhooks.ListEndpointsAsync(query, ct).ConfigureAwait(false);
        }
        catch (MalformedCursorException) {
            return AppError.Validation("The cursor is not one this list answered.", WebhookErrorCodes.MalformedCursor);
        }
    }
}

/// <summary>Reads one endpoint.</summary>
public sealed record GetWebhookEndpoint : IQuery {
    /// <summary>The endpoint's id.</summary>
    [Description("The endpoint's id.")]
    public required Guid Id { get; init; }
}

/// <summary>Reads one endpoint, without its secret.</summary>
[Operation(WebhooksModule.GetEndpoint, Transports = WebhooksModule.Transports)]
[Description("Reads one webhook endpoint by its id: the URL, the event types, whether it is on, and since when it fails. Never its secret.")]
[ProducesError(WebhookErrorCodes.EndpointNotFound, ErrorKind.NotFound)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
internal sealed class GetWebhookEndpointHandler(WebhookBrowser webhooks) : IHandler<GetWebhookEndpoint, Result<WebhookEndpointSummary>> {
    /// <inheritdoc />
    public async ValueTask<Result<WebhookEndpointSummary>> HandleAsync(GetWebhookEndpoint query, CancellationToken ct) {
        var found = await webhooks.FindEndpointAsync(query.Id, ct).ConfigureAwait(false);
        return found.IsSuccess ? await webhooks.DescribeAsync(found.Value, ct).ConfigureAwait(false) : found.Error;
    }
}

/// <summary>Creates an endpoint.</summary>
public sealed record CreateWebhookEndpoint : ICommand {
    /// <summary>Where its events go: <c>https</c>, on port 443 unless the host allows others, with the name of a server.</summary>
    [Description("Where its events go: https, on port 443, with the name of a server and no address.")]
    public required string Url { get; init; }

    /// <summary>What a person calls it, in at most 200 characters.</summary>
    [Description("What a person calls it, in at most 200 characters.")]
    public required string Description { get; init; }

    /// <summary>The names of the event types it gets. There is no word for all of them.</summary>
    [Description("The names of the event types it gets, from webhooks.eventTypes.list.")]
    public required IReadOnlyList<string> EventTypes { get; init; }
}

/// <summary>An endpoint with the secret its receiver checks the signatures with. No later call answers the secret again.</summary>
public sealed record WebhookEndpointSecret {
    /// <summary>The endpoint.</summary>
    public required WebhookEndpointSummary Endpoint { get; init; }

    /// <summary>The secret, in the form the libraries of Standard Webhooks take: <c>whsec_…</c>.</summary>
    public required string Secret { get; init; }
}

/// <summary>
/// Creates an endpoint that gets the events of the types from now on. The caller has to meet the requirements of each of them. The answer has the
/// secret, once.
/// </summary>
/// <remarks>It has no transaction while it looks the name of the server up.</remarks>
[Operation(WebhooksModule.CreateEndpoint, Transports = WebhooksModule.SecretTransports)]
[Auditable(RequiresTrail = false)]
[NoTransaction]
[Description("Creates a webhook endpoint that gets the events of the chosen types from now on. Answers its secret, once.")]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
[ProducesError(WebhookErrorCodes.EventTypeForbidden, ErrorKind.Forbidden)]
[ProducesError(WebhookErrorCodes.InvalidEventType, ErrorKind.Validation)]
[ProducesError(WebhookErrorCodes.InvalidDescription, ErrorKind.Validation)]
[ProducesError(WebhookErrorCodes.InvalidUrl, ErrorKind.Validation)]
[ProducesError(WebhookErrorCodes.Address, ErrorKind.Validation)]
[ProducesError(WebhookErrorCodes.TooManyEndpoints, ErrorKind.BusinessRule)]
internal sealed class CreateWebhookEndpointHandler(WebhookBrowser webhooks, WebhookEndpoints endpoints, EndpointAccess access, IAuditScope audit)
    : IHandler<CreateWebhookEndpoint, Result<WebhookEndpointSecret>> {
    /// <inheritdoc />
    public async ValueTask<Result<WebhookEndpointSecret>> HandleAsync(CreateWebhookEndpoint command, CancellationToken ct) {
        if (webhooks.TenantMissing() is { } missing) return missing;
        if (await access.RequireAllTypesAsync(command.EventTypes, ct, mayBeGone: true).ConfigureAwait(false) is { } refused) return refused;

        var created = await endpoints.CreateAsync(new WebhookEndpointInput(command.Url, command.Description, command.EventTypes), ct).ConfigureAwait(false);
        if (!created.IsSuccess) return created.Error;

        audit.SetResourceId(created.Value.Endpoint.Id.ToString());
        EndpointAudit.Describe(audit, created.Value.Endpoint);
        return new WebhookEndpointSecret {
            Endpoint = await webhooks.DescribeAsync(created.Value.Endpoint, ct).ConfigureAwait(false), Secret = created.Value.Secret
        };
    }
}

/// <summary>Changes what an endpoint gets, and where.</summary>
public sealed record UpdateWebhookEndpoint : ICommand {
    /// <summary>The endpoint's id.</summary>
    [Description("The endpoint's id.")]
    public required Guid Id { get; init; }

    /// <summary>Where its events go from now on, also those that wait.</summary>
    [Description("Where its events go from now on, also those that wait: https, on port 443, with the name of a server and no address.")]
    public required string Url { get; init; }

    /// <summary>What a person calls it, in at most 200 characters.</summary>
    [Description("What a person calls it, in at most 200 characters.")]
    public required string Description { get; init; }

    /// <summary>The names of the event types it gets from now on. A waiting event of a type that is not among them is not sent.</summary>
    [Description("The names of all event types it gets from now on. A waiting event of another type is not sent.")]
    public required IReadOnlyList<string> EventTypes { get; init; }
}

/// <summary>
/// Changes an endpoint. The caller has to meet the requirements of the types it had and of those it gets: whoever changes the URL gets the
/// events that wait.
/// </summary>
/// <remarks>It has no transaction while it looks the name of the server up.</remarks>
[Operation(WebhooksModule.UpdateEndpoint, Transports = WebhooksModule.Transports)]
[Auditable(RequiresTrail = false)]
[NoTransaction]
[Description("Changes the URL, the description and the event types of a webhook endpoint. Events that wait go to the new URL.")]
[ProducesError(WebhookErrorCodes.EndpointNotFound, ErrorKind.NotFound)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
[ProducesError(WebhookErrorCodes.EventTypeForbidden, ErrorKind.Forbidden)]
[ProducesError(WebhookErrorCodes.InvalidEventType, ErrorKind.Validation)]
[ProducesError(WebhookErrorCodes.InvalidDescription, ErrorKind.Validation)]
[ProducesError(WebhookErrorCodes.InvalidUrl, ErrorKind.Validation)]
[ProducesError(WebhookErrorCodes.Address, ErrorKind.Validation)]
[ProducesError(WebhookErrorCodes.Changed, ErrorKind.Conflict)]
internal sealed class UpdateWebhookEndpointHandler(WebhookBrowser webhooks, WebhookEndpoints endpoints, EndpointAccess access, IAuditScope audit)
    : IHandler<UpdateWebhookEndpoint, Result<WebhookEndpointSummary>> {
    /// <inheritdoc />
    public async ValueTask<Result<WebhookEndpointSummary>> HandleAsync(UpdateWebhookEndpoint command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        var found = await webhooks.FindEndpointAsync(command.Id, ct).ConfigureAwait(false);
        if (!found.IsSuccess) return found.Error;
        if (await access.RequireAllTypesAsync(found.Value.EventTypes.Concat(command.EventTypes), ct, mayBeGone: true).ConfigureAwait(false) is { } refused)
            return refused;

        var changed = await endpoints.UpdateAsync(found.Value, new WebhookEndpointInput(command.Url, command.Description, command.EventTypes), ct)
            .ConfigureAwait(false);
        if (!changed.IsSuccess) return changed.Error;

        EndpointAudit.Describe(audit, changed.Value);
        return await webhooks.DescribeAsync(changed.Value, ct).ConfigureAwait(false);
    }
}

/// <summary>Switches an endpoint on.</summary>
public sealed record EnableWebhookEndpoint : ICommand {
    /// <summary>The endpoint's id.</summary>
    [Description("The endpoint's id.")]
    public required Guid Id { get; init; }
}

/// <summary>
/// Switches an endpoint on. It gets the events from now on; <c>webhooks.endpoints.replay</c> sends the ones it missed. The caller has to meet the
/// requirements of its event types.
/// </summary>
[Operation(WebhooksModule.EnableEndpoint, Transports = WebhooksModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Switches a webhook endpoint on. It gets the events from now on, and webhooks.endpoints.replay sends the ones it missed.")]
[ProducesError(WebhookErrorCodes.EndpointNotFound, ErrorKind.NotFound)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
[ProducesError(WebhookErrorCodes.EventTypeForbidden, ErrorKind.Forbidden)]
[ProducesError(WebhookErrorCodes.EventTypeGone, ErrorKind.BusinessRule)]
[ProducesError(WebhookErrorCodes.Changed, ErrorKind.Conflict)]
internal sealed class EnableWebhookEndpointHandler(WebhookBrowser webhooks, WebhookEndpoints endpoints, EndpointAccess access, IAuditScope audit)
    : IHandler<EnableWebhookEndpoint, Result<WebhookEndpointSummary>> {
    /// <inheritdoc />
    public async ValueTask<Result<WebhookEndpointSummary>> HandleAsync(EnableWebhookEndpoint command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        var found = await webhooks.FindEndpointAsync(command.Id, ct).ConfigureAwait(false);
        if (!found.IsSuccess) return found.Error;
        if (await access.RequireAllTypesAsync(found.Value.EventTypes, ct).ConfigureAwait(false) is { } refused) return refused;

        var enabled = await endpoints.EnableAsync(found.Value, ct).ConfigureAwait(false);
        return enabled.IsSuccess ? await webhooks.DescribeAsync(enabled.Value, ct).ConfigureAwait(false) : enabled.Error;
    }
}

/// <summary>Switches an endpoint off.</summary>
public sealed record DisableWebhookEndpoint : ICommand {
    /// <summary>The endpoint's id.</summary>
    [Description("The endpoint's id.")]
    public required Guid Id { get; init; }
}

/// <summary>
/// Switches an endpoint off. Its events are recorded as <c>Skipped</c>, also those that wait. It needs no permission of an event type: it lets
/// nothing out.
/// </summary>
[Operation(WebhooksModule.DisableEndpoint, Transports = WebhooksModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Switches a webhook endpoint off. Its events are recorded as Skipped and not sent, also those that wait.")]
[ProducesError(WebhookErrorCodes.EndpointNotFound, ErrorKind.NotFound)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
internal sealed class DisableWebhookEndpointHandler(WebhookBrowser webhooks, WebhookEndpoints endpoints, IAuditScope audit)
    : IHandler<DisableWebhookEndpoint, Result<WebhookEndpointSummary>> {
    /// <inheritdoc />
    public async ValueTask<Result<WebhookEndpointSummary>> HandleAsync(DisableWebhookEndpoint command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        if (webhooks.TenantMissing() is { } missing) return missing;

        return await endpoints.DisableAsync(command.Id, ct).ConfigureAwait(false) is { } disabled
            ? await webhooks.DescribeAsync(disabled, ct).ConfigureAwait(false)
            : WebhookBrowser.NoSuchEndpoint(command.Id);
    }
}

/// <summary>Deletes an endpoint.</summary>
public sealed record DeleteWebhookEndpoint : ICommand {
    /// <summary>The endpoint's id.</summary>
    [Description("The endpoint's id.")]
    public required Guid Id { get; init; }
}

/// <summary>Deletes an endpoint with the record of what it got. Nothing more is sent to it. It needs no permission of an event type.</summary>
[Operation(WebhooksModule.DeleteEndpoint, Transports = WebhooksModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Deletes a webhook endpoint with the record of what it got. Nothing more is sent to it.")]
[ProducesError(WebhookErrorCodes.EndpointNotFound, ErrorKind.NotFound)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
internal sealed class DeleteWebhookEndpointHandler(WebhookBrowser webhooks, WebhookEndpoints endpoints, IAuditScope audit)
    : IHandler<DeleteWebhookEndpoint, Result<Unit>> {
    /// <inheritdoc />
    public async ValueTask<Result<Unit>> HandleAsync(DeleteWebhookEndpoint command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        var found = await webhooks.FindEndpointAsync(command.Id, ct).ConfigureAwait(false);
        if (!found.IsSuccess) return found.Error;

        EndpointAudit.Describe(audit, found.Value);
        return await endpoints.DeleteAsync(command.Id, ct).ConfigureAwait(false) ? Unit.Value : WebhookBrowser.NoSuchEndpoint(command.Id);
    }
}

/// <summary>Gives an endpoint a new secret.</summary>
public sealed record RotateWebhookSecret : ICommand {
    /// <summary>The endpoint's id.</summary>
    [Description("The endpoint's id.")]
    public required Guid Id { get; init; }
}

/// <summary>
/// Gives an endpoint a new secret and answers it, once. For 24 hours the one before signs as well, so its receiver has a day to change; the one
/// before that ends at once. The caller has to meet the requirements of its event types.
/// </summary>
[Operation(WebhooksModule.RotateSecret, Transports = WebhooksModule.SecretTransports)]
[Auditable(RequiresTrail = false)]
[Description("Gives a webhook endpoint a new secret and answers it, once. The one before signs as well for 24 hours.")]
[ProducesError(WebhookErrorCodes.EndpointNotFound, ErrorKind.NotFound)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
[ProducesError(WebhookErrorCodes.EventTypeForbidden, ErrorKind.Forbidden)]
[ProducesError(WebhookErrorCodes.EventTypeGone, ErrorKind.BusinessRule)]
[ProducesError(WebhookErrorCodes.Changed, ErrorKind.Conflict)]
internal sealed class RotateWebhookSecretHandler(WebhookBrowser webhooks, WebhookEndpoints endpoints, EndpointAccess access, IAuditScope audit)
    : IHandler<RotateWebhookSecret, Result<WebhookEndpointSecret>> {
    /// <inheritdoc />
    public async ValueTask<Result<WebhookEndpointSecret>> HandleAsync(RotateWebhookSecret command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        var found = await webhooks.FindEndpointAsync(command.Id, ct).ConfigureAwait(false);
        if (!found.IsSuccess) return found.Error;
        if (await access.RequireAllTypesAsync(found.Value.EventTypes, ct).ConfigureAwait(false) is { } refused) return refused;

        var rotated = await endpoints.RotateSecretAsync(found.Value, ct).ConfigureAwait(false);
        return rotated.IsSuccess
            ? new WebhookEndpointSecret {
                Endpoint = await webhooks.DescribeAsync(rotated.Value.Endpoint, ct).ConfigureAwait(false), Secret = rotated.Value.Secret
            }
            : rotated.Error;
    }
}

/// <summary>Sends a test to an endpoint.</summary>
public sealed record TestWebhookEndpoint : ICommand {
    /// <summary>The endpoint's id.</summary>
    [Description("The endpoint's id.")]
    public required Guid Id { get; init; }
}

/// <summary>What the server of an endpoint did with a test.</summary>
public sealed record WebhookTestResult {
    /// <summary>Whether it took it: a status from 200 to 299 within 15 seconds.</summary>
    public required bool WasTaken { get; init; }

    /// <summary>The status it answered; <see langword="null"/> when there was no answer.</summary>
    public int? Status { get; init; }

    /// <summary>Why there was no answer.</summary>
    public WebhookProblem? Problem { get; init; }

    /// <summary>How long it took, in milliseconds.</summary>
    public int? DurationMs { get; init; }
}

/// <summary>
/// Sends the event <c>webhook.test</c> to an endpoint at once and answers what its server did. It works while the endpoint is off, rests or has
/// events waiting, and changes and records nothing about it. It needs no permission of an event type: the test has no data.
/// </summary>
[Operation(WebhooksModule.TestEndpoint, Transports = WebhooksModule.Transports)]
[Auditable(RequiresTrail = false)]
[NoTransaction]
[Description("Sends the event webhook.test, without data, to a webhook endpoint at once and answers the status of its server and the time it took. Changes nothing about the endpoint.")]
[ProducesError(WebhookErrorCodes.EndpointNotFound, ErrorKind.NotFound)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
internal sealed class TestWebhookEndpointHandler(WebhookBrowser webhooks, WebhookEndpoints endpoints, IAuditScope audit)
    : IHandler<TestWebhookEndpoint, Result<WebhookTestResult>> {
    /// <inheritdoc />
    public async ValueTask<Result<WebhookTestResult>> HandleAsync(TestWebhookEndpoint command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        var found = await webhooks.FindEndpointAsync(command.Id, ct).ConfigureAwait(false);
        if (!found.IsSuccess) return found.Error;

        var answer = await endpoints.TestAsync(found.Value, ct).ConfigureAwait(false);
        return new WebhookTestResult {
            WasTaken = answer.IsTaken, Status = answer.Status, Problem = WebhookProblems.Of(answer), DurationMs = (int?)answer.TookForUser?.TotalMilliseconds
        };
    }
}

/// <summary>Sends an endpoint what it missed.</summary>
public sealed record ReplayWebhookEndpoint : ICommand {
    /// <summary>The endpoint's id.</summary>
    [Description("The endpoint's id.")]
    public required Guid Id { get; init; }

    /// <summary>The time since when.</summary>
    [Description("Since when: the events published at or after this time that never arrived are sent again.")]
    public required DateTimeOffset Since { get; init; }
}

/// <summary>What <c>webhooks.endpoints.replay</c> did.</summary>
public sealed record ReplayedWebhookEndpoint {
    /// <summary>How many events are sent again.</summary>
    public required int Count { get; init; }

    /// <summary>How many more there are. The same call again sends the next ones.</summary>
    public required long Remaining { get; init; }
}

/// <summary>
/// Sends an endpoint again what is <c>Failed</c> or <c>Skipped</c> since a time, at most a thousand events in one call, the oldest first and each
/// with the id and the body it had. What ever arrived or waits is left out. The caller has to meet the requirements of its event types.
/// </summary>
[Operation(WebhooksModule.ReplayEndpoint, Transports = WebhooksModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Sends a webhook endpoint again what failed or was skipped since a time, at most a thousand events in one call, and answers how many more there are. Leaves out what ever arrived.")]
[ProducesError(WebhookErrorCodes.EndpointNotFound, ErrorKind.NotFound)]
[ProducesError(WebhookErrorCodes.TenantRequired, ErrorKind.BusinessRule)]
[ProducesError(WebhookErrorCodes.EventTypeForbidden, ErrorKind.Forbidden)]
[ProducesError(WebhookErrorCodes.EventTypeGone, ErrorKind.BusinessRule)]
[ProducesError(WebhookErrorCodes.EndpointOff, ErrorKind.BusinessRule)]
internal sealed class ReplayWebhookEndpointHandler(WebhookBrowser webhooks, WebhookRecords records, EndpointAccess access, IAuditScope audit)
    : IHandler<ReplayWebhookEndpoint, Result<ReplayedWebhookEndpoint>> {
    /// <inheritdoc />
    public async ValueTask<Result<ReplayedWebhookEndpoint>> HandleAsync(ReplayWebhookEndpoint command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        var found = await webhooks.FindEndpointAsync(command.Id, ct).ConfigureAwait(false);
        if (!found.IsSuccess) return found.Error;
        if (await access.RequireAllTypesAsync(found.Value.EventTypes, ct).ConfigureAwait(false) is { } refused) return refused;
        if (found.Value.State == WebhookEndpointState.Disabled) return ReplayRules.IsOff();

        var (count, remaining) = await records.ReplayMissedAsync(found.Value, command.Since.ToUniversalTime(), WebhooksModule.MaxReplayed, ct)
            .ConfigureAwait(false);
        audit.AddDetail("since", command.Since.ToString("O"));
        audit.AddDetail("count", count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return new ReplayedWebhookEndpoint { Count = count, Remaining = remaining };
    }
}

/// <summary>What the audit record says of an endpoint.</summary>
internal static class EndpointAudit {
    /// <summary>The server and the events. Many receivers have a secret in the rest of the URL.</summary>
    public static void Describe(IAuditScope audit, WebhookEndpointRow endpoint) {
        audit.AddDetail("server", new Uri(endpoint.Url).Authority);
        audit.AddDetail("eventTypes", string.Join(", ", endpoint.EventTypes));
    }
}
