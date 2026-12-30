using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;

namespace Elarion.AppPasswords.Operations;

/// <summary>
/// What the operations do with a service account: the rule on added rights before each write, and the audit record's changes after it
/// (spec 0168, FR-008 to FR-012).
/// </summary>
internal sealed class ServiceAccountOperator(
    IServiceAccounts accounts,
    IAppPasswords appPasswords,
    ServiceAccountRights rights,
    IAuditScope audit) {
    public async ValueTask<Result<ServiceAccountView>> ReadAsync(Guid id, CancellationToken ct) {
        return await accounts.FindAsync(id, ct).ConfigureAwait(false) is { } account
            ? await DescribeAsync(account, ct).ConfigureAwait(false)
            : NotFound(id);
    }

    public async ValueTask<Result<ServiceAccountView>> CreateAsync(ServiceAccountDetails wanted, CancellationToken ct) {
        if (Check(ref wanted) is { } invalid) return invalid;
        if (rights.Refuse(null, wanted) is { } refused) return refused;

        var created = await accounts.CreateAsync(wanted, ct).ConfigureAwait(false);
        if (!created.IsSuccess) return created.Error;

        Record(null, created.Value);
        return await DescribeAsync(created.Value, ct).ConfigureAwait(false);
    }

    public async ValueTask<Result<ServiceAccountView>> UpdateAsync(Guid id, long version, ServiceAccountDetails wanted, CancellationToken ct) {
        audit.SetResourceId(id.ToString());
        if (Check(ref wanted) is { } invalid) return invalid;
        if (await accounts.FindAsync(id, ct).ConfigureAwait(false) is not { } stored) return NotFound(id);
        // What counts as added is judged against the version the write names: a change in between fails the write, not the check.
        if (stored.Version != version)
            return AppError.Conflict("Somebody changed the service account since it was read.", ServiceAccountErrorCodes.Changed);
        if (rights.Refuse(stored, wanted) is { } refused) return refused;

        var updated = await accounts.UpdateAsync(id, version, wanted, ct).ConfigureAwait(false);
        if (!updated.IsSuccess) return updated.Error;

        Record(stored, updated.Value);
        return await DescribeAsync(updated.Value, ct).ConfigureAwait(false);
    }

    public async ValueTask<Result<ServiceAccountView>> SetEnabledAsync(Guid id, bool enabled, CancellationToken ct) {
        audit.SetResourceId(id.ToString());
        var set = enabled
            ? await accounts.EnableAsync(id, ct).ConfigureAwait(false)
            : await accounts.DisableAsync(id, ct).ConfigureAwait(false);
        return set.IsSuccess ? await ReadAsync(id, ct).ConfigureAwait(false) : set.Error;
    }

    public async ValueTask<Result> DeleteAsync(Guid id, CancellationToken ct) {
        audit.SetResourceId(id.ToString());
        if (await accounts.FindAsync(id, ct).ConfigureAwait(false) is not { } stored) return NotFound(id);

        var deleted = await accounts.DeleteAsync(id, ct).ConfigureAwait(false);
        if (deleted.IsSuccess) Record(stored, null);
        return deleted;
    }

    private async ValueTask<ServiceAccountView> DescribeAsync(ServiceAccount account, CancellationToken ct) {
        var owned = await appPasswords.ListAsync(AppPasswordOwner.ServiceAccount(account.Id), ct).ConfigureAwait(false);
        return new ServiceAccountView {
            Account = ServiceAccountSummary.Of(account), Version = account.Version, Permissions = account.Permissions,
            Roles = account.Roles, AppPasswords = owned.Count, Rights = rights.Effective(account)
        };
    }

    private void Record(ServiceAccount? before, ServiceAccount? after) {
        var id = (after ?? before)!.Id.ToString();
        audit.SetResourceId(id);
        if (before is null || after is null)
            audit.AddChange(new AuditChange {
                Entity = nameof(ServiceAccount), EntityId = id, Kind = after is null ? AuditChangeKind.Deleted : AuditChangeKind.Added
            });

        Add("name", before?.Name, after?.Name);
        Add("description", before?.Description, after?.Description);
        Add("permissions", Names(before?.Permissions), Names(after?.Permissions));
        Add("roles", Names(before?.Roles), Names(after?.Roles));
        Add("allowsAppPasswords", Text(before?.AllowsAppPasswords), Text(after?.AllowsAppPasswords));
        return;

        void Add(string property, string? old, string? now) {
            if (old != now)
                audit.AddChange(new AuditChange {
                    Entity = nameof(ServiceAccount), EntityId = id, Property = property, OldValue = old, NewValue = now,
                    Kind = AuditChangeKind.Modified
                });
        }

        static string? Names(IReadOnlyList<string>? names) {
            return names is null ? null : string.Join(", ", names.Order(StringComparer.Ordinal));
        }

        static string? Text(bool? value) {
            return value switch { true => "true", false => "false", null => null };
        }
    }

    private static AppError? Check(ref ServiceAccountDetails details) {
        try {
            details = (details with { Name = details.Name?.Trim() ?? "" }).Checked(nameof(details));
            return null;
        }
        catch (ArgumentException exception) {
            // The first line; the runtime adds the parameter's name after it.
            return AppError.Validation(exception.Message.Split(" (Parameter", 2)[0], ServiceAccountOperationErrors.InvalidRequest);
        }
    }

    private static AppError NotFound(Guid id) {
        return AppError.NotFound($"No service account '{id}' exists.", ServiceAccountErrorCodes.NotFound);
    }
}
