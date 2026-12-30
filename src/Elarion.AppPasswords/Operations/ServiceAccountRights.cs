using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;

namespace Elarion.AppPasswords.Operations;

/// <summary>
/// What the caller may give to a service account, and what an account may do in effect (spec 0168, FR-006, FR-007, FR-009, FR-010).
/// </summary>
/// <param name="catalog">What the enabled modules declare.</param>
/// <param name="grants">Where a right comes from. An application with an <see cref="IPermissionChecker"/> of its own may decide differently.</param>
/// <param name="checker">What the caller holds in this call: the ceiling of the credential they use is in its answer.</param>
/// <param name="user">The caller.</param>
internal sealed class ServiceAccountRights(
    IPermissionCatalog catalog,
    IPermissionGrants grants,
    IPermissionChecker checker,
    ICurrentUser user) {
    private readonly HashSet<string> _declared = new(catalog.Permissions, StringComparer.Ordinal);

    public bool CanGive(string permission) {
        return _declared.Contains(permission) && checker.Holds(permission);
    }

    // A credential with a ceiling admits permissions and says nothing of roles, so what a role would give cannot be checked.
    public bool CanGiveRole(string role) {
        return user.IsInRole(role) && !PermissionCeiling.Applies(user);
    }

    /// <summary>Why the caller may not turn <paramref name="stored"/> into <paramref name="wanted"/>, or null.</summary>
    public AppError? Refuse(ServiceAccount? stored, ServiceAccountDetails wanted) {
        string[] permissions = [.. wanted.Permissions.Except(stored?.Permissions ?? [], StringComparer.Ordinal)];
        string[] roles = [.. wanted.Roles.Except(stored?.Roles ?? [], StringComparer.Ordinal)];

        string[] unknown = [.. permissions.Where(permission => !_declared.Contains(permission))];
        if (unknown.Length > 0)
            return AppError.Validation($"The application has no permission named {Quoted(unknown)}.",
                ServiceAccountOperationErrors.UnknownPermission);

        string[] missing = [.. permissions.Where(permission => !CanGive(permission))];
        string[] missingRoles = [.. roles.Where(role => !CanGiveRole(role))];
        if (missing.Length == 0 && missingRoles.Length == 0) return null;

        var named = string.Join(" and ", new[] {
            missing.Length > 0 ? $"the permission {Quoted(missing)}" : null,
            missingRoles.Length > 0 ? $"the role {Quoted(missingRoles)}" : null,
        }.OfType<string>());
        return AppError.Forbidden($"Nobody gives a right that they do not hold: you do not hold {named}.",
            ServiceAccountOperationErrors.RightNotHeld);
    }

    /// <summary>Every permission the account holds, and each it was given that the application does not declare, by name.</summary>
    public IReadOnlyList<ServiceAccountRight> Effective(ServiceAccount account) {
        var rights = new List<ServiceAccountRight>();
        foreach (var permission in _declared.Union(account.Permissions, StringComparer.Ordinal).Order(StringComparer.Ordinal)) {
            var declared = _declared.Contains(permission);
            var given = account.Permissions.Contains(permission, StringComparer.Ordinal);
            string[] roles = declared ? [.. grants.RolesGranted(permission).Intersect(account.Roles, StringComparer.Ordinal)] : [];
            var everybody = declared && grants.IsGrantedToAuthenticated(permission);
            if (given || roles.Length > 0 || everybody)
                rights.Add(new ServiceAccountRight {
                    Permission = permission, IsGiven = given, Roles = roles, IsOfEverybody = everybody, IsDeclared = declared
                });
        }

        return rights;
    }

    /// <summary>What the application declares, and for each whether the caller may give it.</summary>
    public ServiceAccountPermissionList Offer() {
        return new ServiceAccountPermissionList {
            Modules = [
                .. catalog.Modules.Select(module => new ServiceAccountPermissionModule {
                    Module = module.Module,
                    Sets = [
                        .. module.PermissionSets.Select(set => new ServiceAccountPermissionSet {
                            Id = set.Id, Label = set.Label, Description = set.Description, Permissions = set.Permissions,
                            CanGive = set.Permissions.All(CanGive)
                        })
                    ],
                    Permissions = [
                        .. module.Permissions.Select(entry => new ServiceAccountPermission {
                            Permission = entry.Permission, CanGive = CanGive(entry.Permission),
                            Roles = grants.RolesGranted(entry.Permission),
                            IsOfEverybody = grants.IsGrantedToAuthenticated(entry.Permission)
                        })
                    ]
                })
            ],
            Roles = [
                .. catalog.Permissions.SelectMany(grants.RolesGranted).Union(catalog.Roles, StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .Select(role => new ServiceAccountRole { Role = role, CanGive = CanGiveRole(role) })
            ]
        };
    }

    private static string Quoted(IEnumerable<string> names) {
        return string.Join(", ", names.Select(static name => $"'{name}'"));
    }
}
