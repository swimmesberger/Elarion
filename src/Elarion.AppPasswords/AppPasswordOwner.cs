namespace Elarion.AppPasswords;

/// <summary>What an app password's owner is (ADR-0256).</summary>
public enum AppPasswordPrincipalKind {
    /// <summary>A person: a user of the application.</summary>
    User = 0,

    /// <summary>A <see cref="AppPasswords.ServiceAccount"/>: a machine that calls the application as itself.</summary>
    ServiceAccount = 1,
}

/// <summary>
/// The principal an app password belongs to: a person by user id, or a service account by its id (ADR-0256). A person
/// and a service account are never the same owner, whatever their ids.
/// </summary>
/// <example>
/// <code>
/// await appPasswords.ListAsync(AppPasswordOwner.User(user.UserId), ct);
/// await appPasswords.CreateAsync(AppPasswordOwner.ServiceAccount(account.Id), "Release workflow", scope, cancellationToken: ct);
/// </code>
/// </example>
public sealed record AppPasswordOwner {
    private AppPasswordOwner(AppPasswordPrincipalKind kind, string id) {
        Kind = kind;
        Id = id;
    }

    /// <summary>Whether the owner is a person or a service account.</summary>
    public AppPasswordPrincipalKind Kind { get; }

    /// <summary>The owner's id, which its requests answer as <c>ICurrentUser.UserId</c>.</summary>
    public string Id { get; }

    /// <summary>The person with <paramref name="userId"/>.</summary>
    /// <param name="userId">The user id, as <c>ICurrentUser.UserId</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="userId"/> is empty.</exception>
    public static AppPasswordOwner User(string userId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        return new AppPasswordOwner(AppPasswordPrincipalKind.User, userId);
    }

    /// <summary>The service account with <paramref name="id"/>.</summary>
    /// <param name="id">The id <see cref="IServiceAccounts"/> assigned.</param>
    public static AppPasswordOwner ServiceAccount(Guid id) {
        return new AppPasswordOwner(AppPasswordPrincipalKind.ServiceAccount, id.ToString());
    }

    /// <summary>The owner a listed or stored app password names with its kind and its id.</summary>
    internal static AppPasswordOwner Of(AppPasswordPrincipalKind kind, string id) {
        return kind == AppPasswordPrincipalKind.ServiceAccount ? ServiceAccount(Guid.Parse(id)) : User(id);
    }
}
