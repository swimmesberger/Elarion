using System.Text;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Protection;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Webhooks;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Elarion.Webhooks.GuardedHttp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Webhooks;

/// <summary>What a person says of an endpoint.</summary>
internal sealed record WebhookEndpointInput(string Url, string Description, IReadOnlyList<string> EventTypes);

/// <summary>An endpoint with a secret nobody saw yet.</summary>
internal sealed record WebhookEndpointWithSecret(WebhookEndpointRow Endpoint, string Secret);

/// <summary>
/// Changes the endpoints on the scope's session. Whether the caller may is asked before, for the endpoint as it was read: a change says which
/// version it means, and is refused when there is another one meanwhile.
/// </summary>
/// <remarks>A caller in a tenant has that tenant's endpoints only.</remarks>
internal sealed class WebhookEndpoints(
    ISqlSession session,
    WebhookRecords records,
    WebhookCatalog catalog,
    WebhooksOptions options,
    GuardedHttpRules rules,
    GuardedConnector connector,
    GuardedHttpClient client,
    IQueueControl control,
    IServiceProvider services,
    ILogger<WebhookEndpoints> logger) {
    /// <summary>The event of a test. No module can declare its name (ELWHK001).</summary>
    public const string TestEvent = "webhook.test";

    private const int MaxDescriptionLength = 200;

    public Task<WebhookEndpointRow?> FindAsync(Guid id, CancellationToken ct) {
        return session.QueryFirstOrDefaultAsync<WebhookEndpointRow>(
            $"{WebhookEndpointRow.Select} WHERE id = {id}{TenantLabel.Matches(TenantLabel.Read(services))}", ct);
    }

    public async Task<Result<WebhookEndpointWithSecret>> CreateAsync(WebhookEndpointInput input, CancellationToken ct) {
        // Before the transaction, which must not wait for a name server.
        var read = await ReadAsync(input, null, ct).ConfigureAwait(false);
        if (!read.IsSuccess) return read.Error;

        var id = Guid.CreateVersion7();
        var tenant = TenantLabel.Read(services);
        var now = records.Now;
        var secret = WebhookSecrets.Create();
        var row = new WebhookEndpointRow {
            Id = id, TenantId = tenant, Url = read.Value.Url, Description = read.Value.Description, EventTypes = read.Value.EventTypes,
            Secret = Protect(id, secret), State = WebhookEndpointState.Enabled, StateAt = now, Failures = 0, CreatedAt = now, Version = 1
        };
        await using var own = await BeginAsync(ct).ConfigureAwait(false);
        // Two that are created at the same time count each other.
        await session.ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"elarion.webhooks.endpoints/" + tenant}, 0))", ct).ConfigureAwait(false);
        var count = await session.QueryValueAsync<long>(
            $"SELECT count(*) FROM {WebhookEndpointRow.Table} WHERE coalesce(tenant_id, '') = {tenant ?? ""}", ct).ConfigureAwait(false);
        if (count >= options.MaxEndpoints)
            return AppError.BusinessRule($"There are {options.MaxEndpoints} endpoints already, which is as many as there may be.", WebhookErrorCodes.TooManyEndpoints);

        await session.InsertAsync(row, ct).ConfigureAwait(false);
        if (own is not null) await own.CommitAsync(ct).ConfigureAwait(false);
        return new WebhookEndpointWithSecret(row, secret);
    }

    /// <summary>Changes what a person said of the endpoint. A delivery that waits goes to the new URL, and one of a type it gave up is skipped.</summary>
    public async Task<Result<WebhookEndpointRow>> UpdateAsync(WebhookEndpointRow current, WebhookEndpointInput input, CancellationToken ct) {
        var read = await ReadAsync(input, current.Url, ct).ConfigureAwait(false);
        if (!read.IsSuccess) return read.Error;

        return await ChangeAsync(current,
            new SqlStatement($"url = {read.Value.Url}, description = {read.Value.Description}, event_types = {SqlArray.Of(read.Value.EventTypes.ToArray())}"),
            ct).ConfigureAwait(false);
    }

    /// <summary>Switches the endpoint on, with nothing left of what it did before: the next event is sent at once.</summary>
    public async Task<Result<WebhookEndpointRow>> EnableAsync(WebhookEndpointRow current, CancellationToken ct) {
        if (current.State == WebhookEndpointState.Enabled) return current;

        await using var own = await BeginAsync(ct).ConfigureAwait(false);
        var changed = await ChangeAsync(current,
            new SqlStatement(
                $"state = 'Enabled', state_reason = NULL, state_at = {records.Now}, failing_since = NULL, last_failure_at = NULL, failures = 0"), ct)
            .ConfigureAwait(false);
        if (!changed.IsSuccess) return changed;

        await control.ResumeKeyAsync(WebhookDeliverLayer.Name, current.Id, ct).ConfigureAwait(false);
        if (own is not null) await own.CommitAsync(ct).ConfigureAwait(false);
        return changed;
    }

    /// <summary>Switches the endpoint off, whatever else changes at the same time; <see langword="null"/> when there is none.</summary>
    public async Task<WebhookEndpointRow?> DisableAsync(Guid id, CancellationToken ct) {
        await session.ExecuteAsync(
                $"""
                 UPDATE {WebhookEndpointRow.Table}
                 SET state = 'Disabled', state_reason = {WebhookDisabledReason.Person}, state_at = {records.Now}, version = version + 1
                 WHERE id = {id} AND state = 'Enabled'{TenantLabel.Matches(TenantLabel.Read(services))}
                 """, ct)
            .ConfigureAwait(false);
        return await FindAsync(id, ct).ConfigureAwait(false);
    }

    /// <summary>Gives the endpoint a new secret. The one it had signs as well for a day, and the one before that no more (FR-011).</summary>
    public async Task<Result<WebhookEndpointWithSecret>> RotateSecretAsync(WebhookEndpointRow current, CancellationToken ct) {
        var secret = WebhookSecrets.Create();
        var changed = await ChangeAsync(current,
            new SqlStatement(
                $"previous_secret = secret, previous_until = {records.Now + WebhookSecrets.PreviousLasts}, secret = {Protect(current.Id, secret).Stored}"),
            ct).ConfigureAwait(false);
        return changed.IsSuccess ? new WebhookEndpointWithSecret(changed.Value, secret) : changed.Error;
    }

    /// <summary>
    /// Deletes the endpoint and its deliveries; false when there is none. Their messages find nothing and end, as one does that a publish
    /// writes at this moment.
    /// </summary>
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct) {
        await using var own = await BeginAsync(ct).ConfigureAwait(false);
        var deleted = await session.ExecuteAsync(
            $"DELETE FROM {WebhookEndpointRow.Table} WHERE id = {id}{TenantLabel.Matches(TenantLabel.Read(services))}", ct).ConfigureAwait(false);
        if (deleted == 0) return false;

        await session.ExecuteAsync($"DELETE FROM {WebhookDeliveryRow.Table} WHERE endpoint_id = {id}", ct).ConfigureAwait(false);
        await control.ResumeKeyAsync(WebhookDeliverLayer.Name, id, ct).ConfigureAwait(false);
        if (own is not null) await own.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Sends <c>webhook.test</c> in this call and records nothing (FR-037): a test that waited behind a thousand deliveries, or for a server to
    /// rest, would say nothing to the person who waits for it.
    /// </summary>
    public async Task<GuardedAnswer> TestAsync(WebhookEndpointRow endpoint, CancellationToken ct) {
        var now = records.Now;
        var body = Encoding.UTF8.GetBytes(WebhookBody.Write(TestEvent, now, null, null));
        var secrets = WebhookSecrets.Open(services.GetRequiredService<IColumnProtector>(), endpoint.Id, endpoint.Secret, endpoint.PreviousSecret,
            endpoint.PreviousUntil, now);
        var answer = await client.PostAsync(new Uri(endpoint.Url), body, WebhookSecrets.Headers(Guid.CreateVersion7(), now, body, secrets), ct)
            .ConfigureAwait(false);
        if (answer.Problem is not null)
            logger.LogInformation("The webhook endpoint {EndpointId} gave no answer to a test ({Problem}): {Detail}", endpoint.Id, answer.Problem, answer.Detail);
        return answer;
    }

    // The version is what the caller was allowed to change.
    private async Task<Result<WebhookEndpointRow>> ChangeAsync(WebhookEndpointRow current, SqlStatement change, CancellationToken ct) {
        var row = await session.QueryFirstOrDefaultAsync<WebhookEndpointRow>(
                $"""
                 UPDATE {WebhookEndpointRow.Table} SET {change}, version = version + 1
                 WHERE id = {current.Id} AND version = {current.Version}
                 RETURNING {SqlStatement.Verbatim(WebhookEndpointRowSqlMapper.Columns.All)}
                 """, ct)
            .ConfigureAwait(false);
        return row is not null
            ? row
            : AppError.Conflict("The endpoint was changed at the same time. Look at it again.", WebhookErrorCodes.Changed);
    }

    private async Task<Result<WebhookEndpointInput>> ReadAsync(WebhookEndpointInput input, string? currentUrl, CancellationToken ct) {
        var description = input.Description.Trim();
        if (description.Length is 0 or > MaxDescriptionLength)
            return AppError.Validation($"A description has 1 to {MaxDescriptionLength} characters.", WebhookErrorCodes.InvalidDescription);

        var types = input.EventTypes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (types.Length == 0) return AppError.Validation("Choose at least one event type.", WebhookErrorCodes.InvalidEventType);
        if (types.FirstOrDefault(type => catalog.Find(type) is null) is { } unknown)
            return AppError.Validation($"There is no event type '{unknown}'.", WebhookErrorCodes.InvalidEventType);

        if (rules.Read(input.Url.Trim(), out var url) is { } problem) return AppError.Validation(problem, WebhookErrorCodes.InvalidUrl);
        var address = url!.AbsoluteUri;
        // Whoever only renames an endpoint need not wait until its server is found.
        if (address != currentUrl && !await IsPublicAsync(url, ct).ConfigureAwait(false))
            return AppError.Validation("The name of the URL has no public address.", WebhookErrorCodes.Address);

        return new WebhookEndpointInput(address, description, types);
    }

    // Every call checks it again. Here it tells the person who enters it.
    private async Task<bool> IsPublicAsync(Uri url, CancellationToken ct) {
        if (rules.Proxy is not null) return true;

        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var either = CancellationTokenSource.CreateLinkedTokenSource(time.Token, ct);
        try {
            await connector.ResolveAsync(url.IdnHost, either.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception refused) when (refused is AddressRefusedException || (refused is OperationCanceledException && !ct.IsCancellationRequested)) {
            logger.LogInformation("The webhook URL with the name {Host} was refused: {Reason}", url.IdnHost, refused.Message);
            return false;
        }
    }

    private ProtectedValue Protect(Guid id, string secret) {
        return services.GetRequiredService<IColumnProtector>().Protect(WebhookSecrets.PurposeOf(id), secret);
    }

    private async Task<IUnitOfWorkScope?> BeginAsync(CancellationToken ct) {
        return session.CurrentTransaction is null
            ? await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false)
            : null;
    }
}
