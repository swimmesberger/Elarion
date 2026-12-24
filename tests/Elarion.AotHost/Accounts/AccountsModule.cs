using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Modules;
using Elarion.AppPasswords;

namespace Elarion.AotHost.Accounts;

/// <summary>Who calls, and the credentials of people and service accounts: every way in to the host ends here.</summary>
[AppModule("Accounts")]
public static partial class AccountsModule;

/// <summary>What the caller of a request looks like to a handler.</summary>
[Operation("accounts.whoAmI")]
[HttpEndpoint("whoami")]
public sealed class WhoAmI(ICurrentUser user) : IHandler<WhoAmI.Query, Result<WhoAmI.Caller>> {
    public sealed record Query : IQuery;

    public sealed record Caller(
        string UserId, bool IsServiceAccount, bool HasAppPassword, IReadOnlyList<string> Roles, string? HeldBy);

    public ValueTask<Result<Caller>> HandleAsync(Query query, CancellationToken ct) {
        var holder = user.GetAppPasswordHolder();
        return ValueTask.FromResult<Result<Caller>>(new Caller(
            user.UserId, user.IsServiceAccount(), user.GetClaimValues(AppPasswordClaimTypes.Id).Any(), [.. user.Roles],
            holder is null ? null : $"{holder.Kind}/{holder.Id}"));
    }
}

/// <summary>
/// The caller creates an API token that may ask who it is, and nothing else, for themself or for a session of theirs.
/// </summary>
[Operation("accounts.createToken")]
[HttpEndpoint("tokens")]
public sealed class CreateToken(IAppPasswords appPasswords, ICurrentUser user)
    : IHandler<CreateToken.Command, Result<IssuedToken>> {
    public sealed record Command(string Name, string? Session) : ICommand;

    public async ValueTask<Result<IssuedToken>> HandleAsync(Command command, CancellationToken ct) {
        var issued = await appPasswords.CreateAsync(user.UserId, command.Name,
            AppPasswordScope.Api(ElarionPermissions.Accounts.WhoAmI), new AppPasswordCreateOptions {
                Holder = command.Session is null ? null : new AppPasswordHolder("agent-session", command.Session),
            }, ct);
        return issued.IsSuccess ? IssuedToken.From(issued.Value) : issued.Error;
    }
}

/// <summary>The caller's app passwords.</summary>
[Operation("accounts.listTokens")]
[HttpEndpoint("tokens")]
public sealed class ListTokens(IAppPasswords appPasswords, ICurrentUser user)
    : IHandler<ListTokens.Query, Result<IReadOnlyList<ListTokens.Token>>> {
    public sealed record Query : IQuery;

    public sealed record Token(Guid Id, string Name, bool Used, bool Replaced);

    public async ValueTask<Result<IReadOnlyList<Token>>> HandleAsync(Query query, CancellationToken ct) {
        var list = await appPasswords.ListAsync(user.UserId, ct);
        return list.Select(static info =>
            new Token(info.Id, info.Name, info.LastUsedAt is not null, info.ReplacedAt is not null)).ToArray();
    }
}

/// <summary>The caller replaces a token; the old one stops at once.</summary>
[Operation("accounts.rotateToken")]
[HttpEndpoint("tokens/rotate")]
public sealed class RotateToken(IAppPasswords appPasswords, ICurrentUser user)
    : IHandler<RotateToken.Command, Result<IssuedToken>> {
    public sealed record Command(Guid Id) : ICommand;

    public async ValueTask<Result<IssuedToken>> HandleAsync(Command command, CancellationToken ct) {
        var issued = await appPasswords.RotateAsync(user.UserId, command.Id,
            new AppPasswordRotateOptions { Overlap = TimeSpan.Zero }, ct);
        return issued.IsSuccess ? IssuedToken.From(issued.Value) : issued.Error;
    }
}

/// <summary>The caller ends a session: every token it holds for them stops.</summary>
[Operation("accounts.endSession")]
[HttpEndpoint("sessions/end")]
public sealed class EndSession(IAppPasswords appPasswords, ICurrentUser user) : IHandler<EndSession.Command, Result<int>> {
    public sealed record Command(string Session) : ICommand;

    public async ValueTask<Result<int>> HandleAsync(Command command, CancellationToken ct) {
        return await appPasswords.RevokeAllAsync(user.UserId, new AppPasswordHolder("agent-session", command.Session), ct);
    }
}

/// <summary>Creates a service account with one token.</summary>
[Operation("accounts.createServiceAccount")]
[HttpEndpoint("service-accounts")]
public sealed class CreateServiceAccount(IServiceAccounts accounts, IAppPasswords appPasswords)
    : IHandler<CreateServiceAccount.Command, Result<CreateServiceAccount.Created>> {
    public sealed record Command(string Name, IReadOnlyList<string> Roles) : ICommand;

    public sealed record Created(Guid Id, string Secret);

    public async ValueTask<Result<Created>> HandleAsync(Command command, CancellationToken ct) {
        var account = await accounts.CreateAsync(
            new ServiceAccountDetails { Name = command.Name, Roles = command.Roles }, ct);
        if (!account.IsSuccess) return account.Error;
        var issued = await appPasswords.CreateAsync(AppPasswordOwner.ServiceAccount(account.Value.Id), "Build",
            AppPasswordScope.Api(ElarionPermissions.Accounts.WhoAmI), cancellationToken: ct);
        return issued.IsSuccess ? new Created(account.Value.Id, issued.Value.Secret) : issued.Error;
    }
}

/// <summary>Stops a service account; its token is refused from the next request on.</summary>
[Operation("accounts.disableServiceAccount")]
[HttpEndpoint("service-accounts/disable")]
public sealed class DisableServiceAccount(IServiceAccounts accounts)
    : IHandler<DisableServiceAccount.Command> {
    public sealed record Command(Guid Id) : ICommand;

    public ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        return accounts.DisableAsync(command.Id, ct);
    }
}

/// <summary>An app password and its secret, which only this answer holds.</summary>
public sealed record IssuedToken(Guid Id, string Secret) {
    internal static IssuedToken From(AppPasswordIssued issued) {
        return new IssuedToken(issued.Password.Id, issued.Secret);
    }
}
