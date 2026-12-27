using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Paging;
using Elarion.AppPasswords;
using Elarion.Devices;
using Elarion.Sql;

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
        string UserId, bool IsServiceAccount, bool HasAppPassword, IReadOnlyList<string> Roles, string? HeldBy,
        string? DeviceKind);

    public ValueTask<Result<Caller>> HandleAsync(Query query, CancellationToken ct) {
        var holder = user.GetAppPasswordHolder();
        return ValueTask.FromResult<Result<Caller>>(new Caller(
            user.UserId, user.IsServiceAccount(), user.GetClaimValues(AppPasswordClaimTypes.Id).Any(), [.. user.Roles],
            holder is null ? null : $"{holder.Kind}/{holder.Id}", user.GetDeviceKind()));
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

/// <summary>
/// Reads a page and answers it, so the generated metadata of a generic contract type is read and written without a JIT
/// compiler.
/// </summary>
[Operation("accounts.echoPage")]
[HttpEndpoint("pages/echo")]
public sealed class EchoPage : IHandler<EchoPage.Command, Result<OffsetPage<EchoPage.Row>>> {
    public sealed record Command(OffsetPage<Row> Page) : ICommand;

    public sealed record Row(Guid Id, string Name);

    public ValueTask<Result<OffsetPage<Row>>> HandleAsync(Command command, CancellationToken ct) {
        return ValueTask.FromResult<Result<OffsetPage<Row>>>(command.Page);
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

/// <summary>The devices of this host. The smoke test does not wait for the limit; it marks its device itself.</summary>
[DeviceKind("greenhouse.valve", OfflineAfter = "3m")]
public sealed class Valve : IDeviceKind<ValveStatus>;

/// <summary>How a valve is.</summary>
public sealed record ValveStatus(bool Open, double Battery);

/// <summary>Creates a device and the code it pairs with.</summary>
[Operation("accounts.addDevice")]
[HttpEndpoint("devices")]
public sealed class AddDevice(IDevices devices) : IHandler<AddDevice.Command, Result<AddDevice.Created>> {
    public sealed record Command(string Name) : ICommand;

    public sealed record Created(string Id, string Code);

    public async ValueTask<Result<Created>> HandleAsync(Command command, CancellationToken ct) {
        var device = await devices.CreateAsync(
            new DeviceCreateOptions { Kind = "greenhouse.valve", Name = command.Name }, ct);
        if (!device.IsSuccess) return device.Error;
        var code = await devices.IssueCodeAsync(device.Value.Id, cancellationToken: ct);
        return code.IsSuccess ? new Created(device.Value.Id, code.Value.Code) : code.Error;
    }
}

/// <summary>A device pairs with its code and the token it made.</summary>
[Operation("accounts.pairDevice")]
[HttpEndpoint("devices/pair")]
[AllowAnonymous]
public sealed class PairDevice(IDevices devices) : IHandler<PairDevice.Command, Result<PairDevice.Paired>> {
    public sealed record Command(string Code, string Token) : ICommand;

    public sealed record Paired(string Id);

    public async ValueTask<Result<Paired>> HandleAsync(Command command, CancellationToken ct) {
        var paired = await devices.PairAsync(
            new DevicePairingRequest { Code = command.Code, Token = command.Token }, ct);
        return paired.IsSuccess ? new Paired(paired.Value.Device.Id) : paired.Error;
    }
}

/// <summary>A device says how it is.</summary>
[Operation("accounts.reportDevice")]
[HttpEndpoint("devices/report")]
public sealed class ReportDevice(IDevices devices, ICurrentUser user) : IHandler<ReportDevice.Command, Result<int>> {
    public sealed record Command(string SoftwareVersion, ValveStatus Status, string Entry) : ICommand;

    public async ValueTask<Result<int>> HandleAsync(Command command, CancellationToken ct) {
        var receipt = await devices.ReportAsync(user.GetDeviceId()!, new DeviceReport {
            SoftwareVersion = command.SoftwareVersion, Status = command.Status,
            Entries = [new DeviceReportEntry { Kind = command.Entry }]
        }, ct);
        return receipt.IsSuccess ? receipt.Value.DroppedEntries : receipt.Error;
    }
}

/// <summary>What a device last said, whether it is there, and what happened to it.</summary>
[Operation("accounts.showDevice")]
[HttpEndpoint("devices/show")]
public sealed class ShowDevice(IDevices devices, DeviceReturns returns)
    : IHandler<ShowDevice.Query, Result<ShowDevice.Shown>> {
    public sealed record Query(string Id) : IQuery;

    public sealed record Shown(
        string Presence, string? SoftwareVersion, ValveStatus? Status, IReadOnlyList<string> History, bool CameBack);

    public async ValueTask<Result<Shown>> HandleAsync(Query query, CancellationToken ct) {
        var device = await devices.FindAsync(query.Id, ct);
        if (device is null) return AppError.NotFound("There is no such device.");
        var status = await devices.GetStatusAsync<ValveStatus>(query.Id, ct);
        var history = await devices.ListHistoryAsync(query.Id, new DeviceHistoryQuery(), ct);
        return new Shown(device.Presence.ToString(), device.SoftwareVersion, status?.Value,
            [.. history.Items.Select(static entry => entry.Kind)], returns.Contains(query.Id));
    }
}

/// <summary>Marks a device offline, as the host does after three silent minutes, for which the smoke test does not wait.</summary>
[Operation("accounts.silenceDevice")]
[HttpEndpoint("devices/silence")]
public sealed class SilenceDevice(ISqlSession db) : IHandler<SilenceDevice.Command, Result<int>> {
    public sealed record Command(string Id) : ICommand;

    public async ValueTask<Result<int>> HandleAsync(Command command, CancellationToken ct) {
        return await db.ExecuteAsync(
            $"UPDATE elarion_device_status SET offline_since = now() WHERE device_id = {command.Id}", ct);
    }
}

/// <summary>The devices this process was told came back.</summary>
[Service(Scope = ServiceScope.Singleton)]
public sealed class DeviceReturns {
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _devices = new();

    public bool Contains(string deviceId) {
        return _devices.ContainsKey(deviceId);
    }

    internal void Add(string deviceId) {
        _devices[deviceId] = true;
    }
}

/// <summary>An event a package declares and publishes, delivered over the outbox to a consumer of this host.</summary>
[Service]
public sealed class NoteDeviceReturn(DeviceReturns returns) {
    [ConsumeEvent]
    public ValueTask HandleAsync(DeviceCameBack e, CancellationToken ct) {
        returns.Add(e.DeviceId);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Blocks a device; its token is refused from the next request on.</summary>
[Operation("accounts.blockDevice")]
[HttpEndpoint("devices/block")]
public sealed class BlockDevice(IDevices devices) : IHandler<BlockDevice.Command> {
    public sealed record Command(string Id) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        var blocked = await devices.BlockAsync(command.Id, ct);
        return blocked.IsSuccess ? Result.Success() : blocked.Error;
    }
}

/// <summary>An app password and its secret, which only this answer holds.</summary>
public sealed record IssuedToken(Guid Id, string Secret) {
    internal static IssuedToken From(AppPasswordIssued issued) {
        return new IssuedToken(issued.Password.Id, issued.Secret);
    }
}
