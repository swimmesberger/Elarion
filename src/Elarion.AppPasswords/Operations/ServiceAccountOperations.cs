using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Pipeline;

namespace Elarion.AppPasswords.Operations;

/// <summary>A service account, as the list shows it.</summary>
public sealed record ServiceAccountSummary {
    /// <summary>Its id, which is also the user id of its requests.</summary>
    public required Guid Id { get; init; }

    /// <summary>Its name.</summary>
    public required string Name { get; init; }

    /// <summary>What it is for.</summary>
    public string? Description { get; init; }

    /// <summary>Whether it signs in with app passwords.</summary>
    public required bool AllowsAppPasswords { get; init; }

    /// <summary>When it was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Since when it is disabled; <see langword="null"/> while it is enabled.</summary>
    public DateTimeOffset? DisabledAt { get; init; }

    internal static ServiceAccountSummary Of(ServiceAccount account) {
        return new ServiceAccountSummary {
            Id = account.Id, Name = account.Name, Description = account.Description, AllowsAppPasswords = account.AllowsAppPasswords,
            CreatedAt = account.CreatedAt, DisabledAt = account.DisabledAt
        };
    }
}

/// <summary>Lists the service accounts that match, by name. Every part is optional, and the parts narrow each other.</summary>
public sealed record ListServiceAccounts : IQuery {
    /// <summary>A part of the name.</summary>
    [Description("A part of the name, without regard to case.")]
    public string? Name { get; init; }

    /// <summary>The disabled ones, or the enabled ones.</summary>
    [Description("true for the disabled ones, false for the enabled ones.")]
    public bool? IsDisabled { get; init; }

    /// <summary>Those that allow app passwords, or those that refuse them.</summary>
    [Description("true for those that sign in with app passwords, false for those that refuse them.")]
    public bool? AllowsAppPasswords { get; init; }
}

/// <summary>The answer of <c>serviceAccounts.list</c>.</summary>
public sealed record ServiceAccountList {
    /// <summary>Every account that matches, by name.</summary>
    public required IReadOnlyList<ServiceAccountSummary> Accounts { get; init; }
}

/// <summary>Lists the service accounts: machines and agents that call the application as themselves.</summary>
[Operation(AppPasswordsModule.List, Transports = AppPasswordsModule.Transports)]
[Description("Lists the service accounts of the application by name: machines and agents that call it as themselves.")]
[ProducesError(ServiceAccountOperationErrors.OwnStoreRequired, ErrorKind.Forbidden)]
internal sealed class ListServiceAccountsHandler(IServiceAccounts accounts, IServiceProvider services)
    : IHandler<ListServiceAccounts, Result<ServiceAccountList>> {
    /// <inheritdoc />
    public async ValueTask<Result<ServiceAccountList>> HandleAsync(ListServiceAccounts query, CancellationToken ct) {
        if (AppPasswordsModule.Refuse(services) is { } refused) return refused;

        var name = query.Name?.Trim() ?? "";
        var found = await accounts.ListAsync(ct).ConfigureAwait(false);
        return new ServiceAccountList {
            Accounts = [
                .. found.Where(account =>
                        account.Name.Contains(name, StringComparison.OrdinalIgnoreCase)
                        && (query.IsDisabled is not { } disabled || disabled == account.DisabledAt is not null)
                        && (query.AllowsAppPasswords is not { } allowed || allowed == account.AllowsAppPasswords))
                    .Select(ServiceAccountSummary.Of)
            ]
        };
    }
}

/// <summary>Reads one service account.</summary>
public sealed record GetServiceAccount : IQuery {
    /// <summary>The account's id.</summary>
    [Description("The service account's id.")]
    public required Guid Id { get; init; }
}

/// <summary>One service account with what it may do.</summary>
public sealed record ServiceAccountView {
    /// <summary>The account, as the list shows it.</summary>
    public required ServiceAccountSummary Account { get; init; }

    /// <summary>Its version, which an update names.</summary>
    public required long Version { get; init; }

    /// <summary>The permissions it was given.</summary>
    public required IReadOnlyList<string> Permissions { get; init; }

    /// <summary>The roles it was given.</summary>
    public required IReadOnlyList<string> Roles { get; init; }

    /// <summary>How many app passwords it owns; they go with it when it is deleted.</summary>
    public required int AppPasswords { get; init; }

    /// <summary>What it may do in effect, by permission, and where each right comes from.</summary>
    public required IReadOnlyList<ServiceAccountRight> Rights { get; init; }
}

/// <summary>A permission a service account holds, and every way by which it does.</summary>
public sealed record ServiceAccountRight {
    /// <summary>The permission.</summary>
    public required string Permission { get; init; }

    /// <summary>Whether it was given to the account itself.</summary>
    public required bool IsGiven { get; init; }

    /// <summary>The roles of the account that hold it.</summary>
    public required IReadOnlyList<string> Roles { get; init; }

    /// <summary>Whether everybody who is signed in holds it.</summary>
    public required bool IsOfEverybody { get; init; }

    /// <summary>Whether the application declares it. One it does not declare any more gives nothing, and can be taken away.</summary>
    public required bool IsDeclared { get; init; }
}

/// <summary>Reads one service account with the rights it was given, and with every right it holds in effect and where it comes from.</summary>
[Operation(AppPasswordsModule.Get, Transports = AppPasswordsModule.Transports)]
[Description("Reads one service account by its id: what it may do in effect, and whether each right was given to it, comes from a role or is everybody's.")]
[ProducesError(ServiceAccountErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(ServiceAccountOperationErrors.OwnStoreRequired, ErrorKind.Forbidden)]
internal sealed class GetServiceAccountHandler(ServiceAccountOperator accounts, IServiceProvider services)
    : IHandler<GetServiceAccount, Result<ServiceAccountView>> {
    /// <inheritdoc />
    public async ValueTask<Result<ServiceAccountView>> HandleAsync(GetServiceAccount query, CancellationToken ct) {
        if (AppPasswordsModule.Refuse(services) is { } refused) return refused;

        return await accounts.ReadAsync(query.Id, ct).ConfigureAwait(false);
    }
}

/// <summary>Lists what a service account can be given.</summary>
public sealed record ListServiceAccountPermissions : IQuery;

/// <summary>The answer of <c>serviceAccounts.permissions.list</c>.</summary>
public sealed record ServiceAccountPermissionList {
    /// <summary>The sets and the permissions the application declares, by module.</summary>
    public required IReadOnlyList<ServiceAccountPermissionModule> Modules { get; init; }

    /// <summary>The roles the application names in its grants and on its operations.</summary>
    public required IReadOnlyList<ServiceAccountRole> Roles { get; init; }
}

/// <summary>What one module declares.</summary>
public sealed record ServiceAccountPermissionModule {
    /// <summary>The module's name.</summary>
    public required string Module { get; init; }

    /// <summary>Its permission sets. A set is given as the permissions it holds now.</summary>
    public required IReadOnlyList<ServiceAccountPermissionSet> Sets { get; init; }

    /// <summary>Its permissions.</summary>
    public required IReadOnlyList<ServiceAccountPermission> Permissions { get; init; }
}

/// <summary>A permission set.</summary>
public sealed record ServiceAccountPermissionSet {
    /// <summary>Its id, such as <c>mail:read</c>.</summary>
    public required string Id { get; init; }

    /// <summary>What an administrator reads.</summary>
    public required string Label { get; init; }

    /// <summary>What it lets a caller do.</summary>
    public string? Description { get; init; }

    /// <summary>The permissions it holds now.</summary>
    public required IReadOnlyList<string> Permissions { get; init; }

    /// <summary>Whether the caller holds all of them, and so may give the set.</summary>
    public required bool CanGive { get; init; }
}

/// <summary>A permission.</summary>
public sealed record ServiceAccountPermission {
    /// <summary>Its name.</summary>
    public required string Permission { get; init; }

    /// <summary>Whether the caller holds it, and so may give it.</summary>
    public required bool CanGive { get; init; }

    /// <summary>The roles that hold it.</summary>
    public required IReadOnlyList<string> Roles { get; init; }

    /// <summary>Whether everybody who is signed in holds it, every service account included.</summary>
    public required bool IsOfEverybody { get; init; }
}

/// <summary>A role.</summary>
public sealed record ServiceAccountRole {
    /// <summary>Its name.</summary>
    public required string Role { get; init; }

    /// <summary>Whether the caller has it, and so may give it.</summary>
    public required bool CanGive { get; init; }
}

/// <summary>Lists the permission sets, the permissions and the roles of the application, and which of them the caller may give.</summary>
[Operation(AppPasswordsModule.ListPermissions, Transports = AppPasswordsModule.Transports)]
[Description("Lists the permission sets, permissions and roles a service account can be given, by module, and which of them the caller may give.")]
[ProducesError(ServiceAccountOperationErrors.OwnStoreRequired, ErrorKind.Forbidden)]
internal sealed class ListServiceAccountPermissionsHandler(ServiceAccountRights rights, IServiceProvider services)
    : IHandler<ListServiceAccountPermissions, Result<ServiceAccountPermissionList>> {
    /// <inheritdoc />
    public ValueTask<Result<ServiceAccountPermissionList>> HandleAsync(ListServiceAccountPermissions query, CancellationToken ct) {
        Result<ServiceAccountPermissionList> answer = AppPasswordsModule.Refuse(services) is { } refused ? refused : rights.Offer();
        return ValueTask.FromResult(answer);
    }
}

/// <summary>Makes a service account.</summary>
public sealed record CreateServiceAccount : ICommand {
    /// <summary>Its name.</summary>
    [Description("The name, at most 200 characters, which no other service account has.")]
    public required string Name { get; init; }

    /// <summary>What it is for and who runs it.</summary>
    [Description("What it is for and who runs it, at most 1000 characters.")]
    public string? Description { get; init; }

    /// <summary>The permissions it gets, each one the caller holds.</summary>
    [Description("The permissions it gets, each one that you hold yourself. Permissions, not permission sets.")]
    public IReadOnlyList<string> Permissions { get; init; } = [];

    /// <summary>The roles it gets, each one the caller has.</summary>
    [Description("The roles it gets, each one that you have yourself.")]
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>Whether it signs in with app passwords. An account for an agent refuses them.</summary>
    [Description("Whether it signs in with app passwords. An account for an agent refuses them.")]
    public required bool AllowsAppPasswords { get; init; }
}

/// <summary>Makes a service account, enabled and without an app password.</summary>
[Operation(AppPasswordsModule.Create, Transports = AppPasswordsModule.Transports)]
[NoTransaction]
[Auditable(Resource = AppPasswordsModule.Resource, RequiresTrail = false)]
[Description("Makes a service account with rights that the caller holds, enabled and without an app password.")]
[ProducesError(ServiceAccountErrorCodes.NameTaken, ErrorKind.Conflict)]
[ProducesError(ServiceAccountOperationErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(ServiceAccountOperationErrors.UnknownPermission, ErrorKind.Validation)]
[ProducesError(ServiceAccountOperationErrors.RightNotHeld, ErrorKind.Forbidden)]
[ProducesError(ServiceAccountOperationErrors.OwnStoreRequired, ErrorKind.Forbidden)]
internal sealed class CreateServiceAccountHandler(ServiceAccountOperator accounts, IServiceProvider services)
    : IHandler<CreateServiceAccount, Result<ServiceAccountView>> {
    /// <inheritdoc />
    public async ValueTask<Result<ServiceAccountView>> HandleAsync(CreateServiceAccount command, CancellationToken ct) {
        if (AppPasswordsModule.Refuse(services) is { } refused) return refused;

        return await accounts.CreateAsync(new ServiceAccountDetails {
            Name = command.Name, Description = command.Description, Permissions = command.Permissions, Roles = command.Roles,
            AllowsAppPasswords = command.AllowsAppPasswords
        }, ct).ConfigureAwait(false);
    }
}

/// <summary>Replaces what a service account has: every value, so each is named.</summary>
public sealed record UpdateServiceAccount : ICommand {
    /// <summary>The account's id.</summary>
    [Description("The service account's id.")]
    public required Guid Id { get; init; }

    /// <summary>The version the change is based on (<see cref="ServiceAccountView.Version"/>).</summary>
    [Description("The version of the account the change is based on. The call is refused when somebody changed the account since.")]
    public required long Version { get; init; }

    /// <summary>Its name.</summary>
    [Description("The name, at most 200 characters.")]
    public required string Name { get; init; }

    /// <summary>What it is for and who runs it.</summary>
    [Description("What it is for and who runs it. Leaving it out removes it.")]
    public string? Description { get; init; }

    /// <summary>The permissions it has from now on; one that is added is one the caller holds.</summary>
    [Description("All permissions it has from now on. One that it has not yet must be one that you hold yourself.")]
    public required IReadOnlyList<string> Permissions { get; init; }

    /// <summary>The roles it has from now on; one that is added is one the caller has.</summary>
    [Description("All roles it has from now on. One that it has not yet must be one that you have yourself.")]
    public required IReadOnlyList<string> Roles { get; init; }

    /// <summary>Whether it signs in with app passwords.</summary>
    [Description("Whether it signs in with app passwords.")]
    public required bool AllowsAppPasswords { get; init; }
}

/// <summary>Replaces the name, the description and the rights of a service account. What it does next is checked with the new rights.</summary>
[Operation(AppPasswordsModule.Update, Transports = AppPasswordsModule.Transports)]
[NoTransaction]
[Auditable(Resource = AppPasswordsModule.Resource, RequiresTrail = false)]
[Description("Replaces the name, the description, the permissions and the roles of a service account, and whether it signs in with app passwords.")]
[ProducesError(ServiceAccountErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(ServiceAccountErrorCodes.NameTaken, ErrorKind.Conflict)]
[ProducesError(ServiceAccountErrorCodes.Changed, ErrorKind.Conflict)]
[ProducesError(ServiceAccountOperationErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(ServiceAccountOperationErrors.UnknownPermission, ErrorKind.Validation)]
[ProducesError(ServiceAccountOperationErrors.RightNotHeld, ErrorKind.Forbidden)]
[ProducesError(ServiceAccountOperationErrors.OwnStoreRequired, ErrorKind.Forbidden)]
internal sealed class UpdateServiceAccountHandler(ServiceAccountOperator accounts, IServiceProvider services)
    : IHandler<UpdateServiceAccount, Result<ServiceAccountView>> {
    /// <inheritdoc />
    public async ValueTask<Result<ServiceAccountView>> HandleAsync(UpdateServiceAccount command, CancellationToken ct) {
        if (AppPasswordsModule.Refuse(services) is { } refused) return refused;

        return await accounts.UpdateAsync(command.Id, command.Version, new ServiceAccountDetails {
            Name = command.Name, Description = command.Description, Permissions = command.Permissions, Roles = command.Roles,
            AllowsAppPasswords = command.AllowsAppPasswords
        }, ct).ConfigureAwait(false);
    }
}

/// <summary>Stops a service account.</summary>
public sealed record DisableServiceAccount : ICommand {
    /// <summary>The account's id.</summary>
    [Description("The service account's id.")]
    public required Guid Id { get; init; }
}

/// <summary>Stops a service account: its next request is refused and what it has open ends. It keeps everything it has.</summary>
[Operation(AppPasswordsModule.Disable, Transports = AppPasswordsModule.Transports)]
[NoTransaction]
[Auditable(Resource = AppPasswordsModule.Resource, RequiresTrail = false)]
[Description("Stops a service account: its next request is refused and what it has open ends. It keeps its rights and app passwords for when it is enabled again.")]
[ProducesError(ServiceAccountErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(ServiceAccountOperationErrors.OwnStoreRequired, ErrorKind.Forbidden)]
internal sealed class DisableServiceAccountHandler(ServiceAccountOperator accounts, IServiceProvider services)
    : IHandler<DisableServiceAccount, Result<ServiceAccountView>> {
    /// <inheritdoc />
    public async ValueTask<Result<ServiceAccountView>> HandleAsync(DisableServiceAccount command, CancellationToken ct) {
        if (AppPasswordsModule.Refuse(services) is { } refused) return refused;

        return await accounts.SetEnabledAsync(command.Id, false, ct).ConfigureAwait(false);
    }
}

/// <summary>Lets a disabled service account work again.</summary>
public sealed record EnableServiceAccount : ICommand {
    /// <summary>The account's id.</summary>
    [Description("The service account's id.")]
    public required Guid Id { get; init; }
}

/// <summary>Lets a disabled service account work again, with the rights and the app passwords it has.</summary>
[Operation(AppPasswordsModule.Enable, Transports = AppPasswordsModule.Transports)]
[NoTransaction]
[Auditable(Resource = AppPasswordsModule.Resource, RequiresTrail = false)]
[Description("Lets a disabled service account work again, with the rights and the app passwords it has.")]
[ProducesError(ServiceAccountErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(ServiceAccountOperationErrors.OwnStoreRequired, ErrorKind.Forbidden)]
internal sealed class EnableServiceAccountHandler(ServiceAccountOperator accounts, IServiceProvider services)
    : IHandler<EnableServiceAccount, Result<ServiceAccountView>> {
    /// <inheritdoc />
    public async ValueTask<Result<ServiceAccountView>> HandleAsync(EnableServiceAccount command, CancellationToken ct) {
        if (AppPasswordsModule.Refuse(services) is { } refused) return refused;

        return await accounts.SetEnabledAsync(command.Id, true, ct).ConfigureAwait(false);
    }
}

/// <summary>Deletes a service account.</summary>
public sealed record DeleteServiceAccount : ICommand {
    /// <summary>The account's id.</summary>
    [Description("The service account's id.")]
    public required Guid Id { get; init; }
}

/// <summary>Deletes a service account and every app password it owns. It cannot be undone; what was recorded under its id keeps the id.</summary>
[Operation(AppPasswordsModule.Delete, Transports = AppPasswordsModule.Transports)]
[NoTransaction]
[Auditable(Resource = AppPasswordsModule.Resource, RequiresTrail = false)]
[Description("Deletes a service account and every app password it owns. It cannot be undone.")]
[ProducesError(ServiceAccountErrorCodes.NotFound, ErrorKind.NotFound)]
[ProducesError(ServiceAccountOperationErrors.OwnStoreRequired, ErrorKind.Forbidden)]
internal sealed class DeleteServiceAccountHandler(ServiceAccountOperator accounts, IServiceProvider services)
    : IHandler<DeleteServiceAccount> {
    /// <inheritdoc />
    public async ValueTask<Result> HandleAsync(DeleteServiceAccount command, CancellationToken ct) {
        if (AppPasswordsModule.Refuse(services) is { } refused) return refused;

        return await accounts.DeleteAsync(command.Id, ct).ConfigureAwait(false);
    }
}
