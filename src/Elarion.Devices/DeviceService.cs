using System.Buffers;
using System.Security.Cryptography;
using Elarion.Abstractions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.ClientCommands;

namespace Elarion.Devices;

/// <summary>The rules of <see cref="IDevices"/>, over the rows of an <see cref="IDeviceStore"/>.</summary>
internal sealed partial class DeviceService(
    IDeviceStore store,
    DeviceOptions options,
    DeviceKinds kinds,
    DeviceContacts contacts,
    IDeviceOpenWorkStore openWork,
    ICommandLedger<DeviceCommandLayer> commands,
    DeviceOpenWorkReader reader,
    TimeProvider timeProvider,
    IServiceProvider services) : IDevices {
    // Two codes with one hash need the same code twice, so a few attempts are a formality.
    private const int IssueAttempts = 5;

    // What one issued code cleans up, so that none of them takes long.
    private const int ExpiredCodesPerIssue = 100;

    private const int MaxNameLength = 200;
    private const int MaxKindLength = 64;
    private const int MaxHardwareIdLength = 128;

    private static readonly SearchValues<char> KindCharacters =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-.");

    /// <inheritdoc />
    public async ValueTask<Result<Device>> CreateAsync(DeviceCreateOptions create,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(create);
        if (create.Id is { } given && !DeviceIds.IsWellFormed(given)) return DeviceErrors.IdInvalid;
        if (!IsKind(create.Kind)) return DeviceErrors.KindInvalid;
        if (!IsName(create.Name)) return DeviceErrors.NameInvalid;

        var device = new DeviceEntry {
            Id = create.Id ?? Guid.CreateVersion7().ToString(), Kind = create.Kind, Name = create.Name,
            State = DeviceState.Pending, TenantId = CallersTenant(), CreatedAt = Now()
        };
        await using var work = await store.BeginAsync(cancellationToken).ConfigureAwait(false);
        if (!await work.InsertAsync(device, cancellationToken).ConfigureAwait(false)) return DeviceErrors.IdTaken;
        await NoteAsync(work, device.Id, DeviceHistoryKinds.Created, device.CreatedAt, null, cancellationToken)
            .ConfigureAwait(false);
        work.Announce(DeviceChange.Of(device, kinds));
        await work.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToDevice(device);
    }

    /// <inheritdoc />
    public async ValueTask<Device?> FindAsync(string deviceId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        var device = await store.FindAsync(deviceId, cancellationToken).ConfigureAwait(false);
        return device is not null && IsCallers(device) ? ToDevice(device) : null;
    }

    /// <inheritdoc />
    public async ValueTask<DevicePage> ListAsync(DeviceQuery? query = null,
        CancellationToken cancellationToken = default) {
        query ??= new DeviceQuery();
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Limit, DeviceQuery.MaxLimit);
        // PostgreSQL has no such text, so no device matches it.
        if (Array.Exists([query.Kind, query.SoftwareVersion, query.Search, query.After], static text => text?.Contains('\0') == true))
            return new DevicePage { Items = [] };

        // One more than asked for says whether there is a next page.
        var devices = await store.ListAsync(query, CallersTenant(), query.Limit + 1, cancellationToken)
            .ConfigureAwait(false);
        var items = devices.Take(query.Limit).Select(ToDevice).ToArray();
        return new DevicePage { Items = items, Next = devices.Count > query.Limit ? items[^1].Id : null };
    }

    /// <inheritdoc />
    public ValueTask<Result<Device>> RenameAsync(string deviceId, string name,
        CancellationToken cancellationToken = default) {
        return IsName(name)
            ? ChangeAsync(deviceId, device => device with { Name = name }, DeviceHistoryKinds.Renamed, cancellationToken)
            : ValueTask.FromResult<Result<Device>>(DeviceErrors.NameInvalid);
    }

    /// <inheritdoc />
    public ValueTask<Result<Device>> AssignKindAsync(string deviceId, string kind,
        CancellationToken cancellationToken = default) {
        return IsKind(kind)
            ? ChangeAsync(deviceId, device => device.KindAssigned
                ? DeviceErrors.KindAssigned
                : device with { Kind = kind, KindAssigned = true }, null, cancellationToken)
            : ValueTask.FromResult<Result<Device>>(DeviceErrors.KindInvalid);
    }

    /// <inheritdoc />
    public ValueTask<Result<Device>> BlockAsync(string deviceId, CancellationToken cancellationToken = default) {
        return MoveAsync(deviceId, DeviceState.Active, DeviceState.Blocked, DeviceHistoryKinds.Blocked, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<Result<Device>> UnblockAsync(string deviceId, CancellationToken cancellationToken = default) {
        return MoveAsync(deviceId, DeviceState.Blocked, DeviceState.Active, DeviceHistoryKinds.Unblocked, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<Result<Device>> RetireAsync(string deviceId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        await using var work = await store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var device = await LockCallersAsync(work, deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null) return DeviceErrors.NotFound;
        if (device.State == DeviceState.Retired) return ToDevice(device);

        device = device with { State = DeviceState.Retired, TokenHash = null, NextTokenHash = null };
        await work.UpdateAsync(device, cancellationToken).ConfigureAwait(false);
        await work.DeleteKeyAsync(deviceId, cancellationToken).ConfigureAwait(false);
        var now = Now();
        await work.DeleteCodesAsync(deviceId, null, now, cancellationToken).ConfigureAwait(false);
        device = device with {
            Status = await WatchAsync(work, deviceId, now, null, cancellationToken).ConfigureAwait(false)
        };
        await NoteAsync(work, deviceId, DeviceHistoryKinds.Retired, now, null, cancellationToken).ConfigureAwait(false);
        work.Announce(DeviceChange.Of(device, kinds));
        await work.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToDevice(device);
    }

    /// <inheritdoc />
    public async ValueTask<Result<DevicePairingCode>> IssueCodeAsync(string deviceId, DeviceCodeOptions? codeOptions = null,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        var lifetime = codeOptions?.TimeToLive ?? options.CodeTimeToLive;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero, nameof(codeOptions));

        await using var work = await store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var device = await LockCallersAsync(work, deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null) return DeviceErrors.NotFound;
        if (device.State is not (DeviceState.Pending or DeviceState.Active)) return DeviceErrors.State(device.State);

        var now = Now();
        await work.DeleteCodesAsync(deviceId, null, now, cancellationToken).ConfigureAwait(false);
        await work.DeleteExpiredCodesAsync(now, ExpiredCodesPerIssue, cancellationToken).ConfigureAwait(false);
        for (var attempt = 0; attempt < IssueAttempts; attempt++) {
            var code = PairingCodes.Generate(options.CodeAlphabet, options.CodeLength);
            var entry = new DeviceCodeEntry {
                CodeHash = PairingCodes.Hash(PairingCodes.Normalize(code)), DeviceId = deviceId,
                ExpiresAt = now + lifetime, CreatedAt = now, Adopt = codeOptions?.AdoptKnownHardware == true
            };
            if (!await work.InsertCodeAsync(entry, cancellationToken).ConfigureAwait(false)) continue;

            await work.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new DevicePairingCode { Code = code, DeviceId = deviceId, ExpiresAt = entry.ExpiresAt };
        }

        throw new InvalidOperationException(
            $"Could not issue a unique pairing code after {IssueAttempts} attempts; there are too few codes for "
            + "DeviceOptions.CodeLength and DeviceOptions.CodeAlphabet.");
    }

    /// <inheritdoc />
    public async ValueTask<bool> RevokeCodesAsync(string deviceId, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        await using var work = await store.BeginAsync(cancellationToken).ConfigureAwait(false);
        if (await LockCallersAsync(work, deviceId, cancellationToken).ConfigureAwait(false) is null) return false;

        var revoked = await work.DeleteCodesAsync(deviceId, null, Now(), cancellationToken).ConfigureAwait(false);
        await work.CommitAsync(cancellationToken).ConfigureAwait(false);
        return revoked > 0;
    }

    /// <inheritdoc />
    public async ValueTask<Result<DevicePairing>> PairAsync(DevicePairingRequest request,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Code);
        var withKey = request.Credential == DeviceCredentialKind.Key;
        if (withKey && !options.AllowDeviceKeys)
            throw new InvalidOperationException(DeviceOptions.DeviceKeysNotAllowed);
        // A device that is to have a key and sends a token would believe it can sign in with the token.
        if (request.Token is { } sent && (withKey || !DeviceToken.IsWellFormed(sent))) return DeviceErrors.TokenInvalid;
        if (request.HardwareId is { } chip && !IsHardwareId(chip)) return DeviceErrors.HardwareInvalid;

        var normalized = PairingCodes.Normalize(request.Code);
        if (normalized.Length == 0) return DeviceErrors.CodeInvalid;

        var sentHash = request.Token is null ? null : DeviceToken.Hash(request.Token);
        var outcome = await PairAsync(request, PairingCodes.Hash(normalized), sentHash, cancellationToken)
            .ConfigureAwait(false);
        if (outcome.Refusal is not { } refusal) return outcome.Result;

        // Only now, with no lock of this call held any more.
        await store.RecordRefusalAsync(refusal.DeviceId, refusal.KnownDeviceId, Now(), cancellationToken)
            .ConfigureAwait(false);
        return DeviceErrors.HardwareKnown;
    }

    /// <inheritdoc />
    public async ValueTask<Result<DeviceTokenReplacement>> ReplaceTokenAsync(string deviceId, string? token = null,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        if (token is not null && !DeviceToken.IsWellFormed(token)) return DeviceErrors.TokenInvalid;

        await using var work = await store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var device = await LockCallersAsync(work, deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null) return DeviceErrors.NotFound;
        if (device.State != DeviceState.Active) return DeviceErrors.State(device.State);
        if (device.TokenHash is null) return DeviceErrors.NoToken;

        var made = token is null ? DeviceToken.Create() : null;
        var hash = DeviceToken.Hash(token ?? made!);
        // The current token as the new one: a request repeated after the new token took over.
        device = device with { NextTokenHash = hash == device.TokenHash ? null : hash };
        await work.UpdateAsync(device, cancellationToken).ConfigureAwait(false);
        await work.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new DeviceTokenReplacement { Device = ToDevice(device), Token = made };
    }

    /// <inheritdoc />
    public async ValueTask<Result<Device>> ImportAsync(DeviceImport device, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(device);
        if (!DeviceIds.IsWellFormed(device.Id)) return DeviceErrors.IdInvalid;
        if (!IsKind(device.Kind)) return DeviceErrors.KindInvalid;
        if (!IsName(device.Name)) return DeviceErrors.NameInvalid;
        if (!IsTokenHash(device.TokenHash)) return DeviceErrors.TokenHashInvalid;
        if (device.HardwareId is { } chip && !IsHardwareId(chip)) return DeviceErrors.HardwareInvalid;

        var tenant = CallersTenant();
        await using var work = await store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var holder = device.HardwareId is null
            ? null
            : await work.LockHardwareAsync(tenant, device.HardwareId, cancellationToken).ConfigureAwait(false);
        var now = Now();
        var imported = new DeviceEntry {
            Id = device.Id, Kind = device.Kind, Name = device.Name, State = DeviceState.Active, TenantId = tenant,
            HardwareId = device.HardwareId, TokenHash = device.TokenHash, Generation = 1, CreatedAt = now, PairedAt = now
        };
        if (holder is null && await work.InsertAsync(imported, cancellationToken).ConfigureAwait(false)) {
            await NoteAsync(work, imported.Id, DeviceHistoryKinds.Created, now, null, cancellationToken).ConfigureAwait(false);
            work.Announce(DeviceChange.Of(imported, kinds));
            await work.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ToDevice(imported);
        }

        var locked = await work.LockAsync([device.Id], cancellationToken).ConfigureAwait(false);
        if (!locked.TryGetValue(device.Id, out var existing)) return DeviceErrors.HardwareKnown;
        if (existing.TenantId != tenant || existing.Kind != device.Kind) return DeviceErrors.IdTaken;
        if (existing.State != DeviceState.Pending) return ToDevice(existing);
        if (holder is not null) return DeviceErrors.HardwareKnown;

        existing = existing with {
            Name = device.Name, State = DeviceState.Active, HardwareId = device.HardwareId, TokenHash = device.TokenHash,
            Generation = existing.Generation + 1, PairedAt = now, RefusedAt = null, RefusedFor = null
        };
        await NoteAsync(work, existing.Id, DeviceHistoryKinds.Created, now, null, cancellationToken).ConfigureAwait(false);
        await work.UpdateAsync(existing, cancellationToken).ConfigureAwait(false);
        await work.DeleteCodesAsync(existing.Id, null, now, cancellationToken).ConfigureAwait(false);
        work.Announce(DeviceChange.Of(existing, kinds));
        await work.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToDevice(existing);
    }

    private async ValueTask<PairingOutcome> PairAsync(DevicePairingRequest request, string codeHash, string? sentHash,
        CancellationToken cancellationToken) {
        await using var work = await store.BeginAsync(cancellationToken).ConfigureAwait(false);
        // Read without a lock first: the code names the device, and devices are locked before codes.
        var code = await work.FindCodeAsync(codeHash, cancellationToken).ConfigureAwait(false);
        if (code is null) return DeviceErrors.CodeInvalid;

        DeviceEntry? known = null;
        if (request.HardwareId is { } hardwareId && !code.IsUsed) {
            var target = await work.FindAsync(code.DeviceId, cancellationToken).ConfigureAwait(false);
            if (!CanPair(code, target)) return DeviceErrors.CodeInvalid;

            known = await work.LockHardwareAsync(target!.TenantId, hardwareId, cancellationToken).ConfigureAwait(false);
            if (known?.Id == target.Id) known = null;
            if (known is not null && !CanAdopt(code, target, known)) return new DeviceHardwareRefusal(target.Id, known.Id);
        }

        var locked = await work.LockAsync(known is null ? [code.DeviceId] : [code.DeviceId, known.Id], cancellationToken)
            .ConfigureAwait(false);
        code = await work.LockCodeAsync(codeHash, cancellationToken).ConfigureAwait(false);
        if (code is null) return DeviceErrors.CodeInvalid;
        if (code.IsUsed) return await RepeatAsync(work, code, sentHash, cancellationToken).ConfigureAwait(false);

        var issuedFor = locked.GetValueOrDefault(code.DeviceId);
        if (!CanPair(code, issuedFor)) return DeviceErrors.CodeInvalid;

        var device = issuedFor!;
        if (known is not null) {
            // It may have been blocked or retired while this call waited for its lock.
            if (!locked.TryGetValue(known.Id, out var adopted) || adopted.HardwareId != request.HardwareId
                                                              || !CanAdopt(code, device, adopted))
                return new DeviceHardwareRefusal(device.Id, known.Id);
            device = adopted;
        }

        var withKey = request.Credential == DeviceCredentialKind.Key;
        if (!withKey && !DeviceIds.IsWellFormed(device.Id)) return DeviceErrors.IdUnsupported;

        var now = Now();
        var madeToken = withKey || sentHash is not null ? null : DeviceToken.Create();
        var madeKey = withKey ? RandomNumberGenerator.GetBytes(options.KeySizeBytes) : null;
        device = device with {
            State = DeviceState.Active, HardwareId = request.HardwareId ?? device.HardwareId,
            TokenHash = withKey ? null : sentHash ?? DeviceToken.Hash(madeToken!), NextTokenHash = null,
            Generation = device.Generation + 1, PairedAt = now, RefusedAt = null, RefusedFor = null
        };
        await work.UpdateAsync(device, cancellationToken).ConfigureAwait(false);
        if (madeKey is not null) await work.PutKeyAsync(device.Id, madeKey, now, cancellationToken).ConfigureAwait(false);
        else await work.DeleteKeyAsync(device.Id, cancellationToken).ConfigureAwait(false);
        if (device.Id != code.DeviceId) await LeaveAsync(work, issuedFor!, cancellationToken).ConfigureAwait(false);

        // An earlier code of the device could otherwise still be repeated and answer with a token that ended here.
        await work.DeleteCodesAsync(device.Id, codeHash, now, cancellationToken).ConfigureAwait(false);
        device = device with {
            Status = await WatchAsync(work, device.Id, now, now, cancellationToken, isBack: true).ConfigureAwait(false)
        };
        await NoteAsync(work, device.Id, DeviceHistoryKinds.Paired, now, null, cancellationToken).ConfigureAwait(false);
        await work.UseCodeAsync(code with {
            ExpiresAt = now, PairedDeviceId = device.Id, UsedTokenHash = sentHash, RepeatUntil = code.ExpiresAt
        }, cancellationToken).ConfigureAwait(false);
        work.Announce(DeviceChange.Of(device, kinds));
        await work.CommitAsync(cancellationToken).ConfigureAwait(false);
        // One that was offline is back, and its return is noted and published where the contact is written. The only node judges a
        // device by what it heard.
        if (device.Status.OfflineSince is not null || contacts.IsOnlyNode) contacts.Heard(device.Id);
        return new DevicePairing {
            Device = ToDevice(device), IssuedForDeviceId = code.DeviceId, Token = madeToken,
            // Without the cast null converts to an empty key instead of none.
            Key = madeKey is null ? (ReadOnlyMemory<byte>?)null : madeKey
        };
    }

    // The device the code was issued for, when the chip turned out to be another one.
    private static async ValueTask LeaveAsync(IDeviceWork work, DeviceEntry issuedFor,
        CancellationToken cancellationToken) {
        if (issuedFor.State == DeviceState.Pending)
            await work.DeleteAsync(issuedFor.Id, cancellationToken).ConfigureAwait(false);
        else if (issuedFor.RefusedAt is not null)
            await work.UpdateAsync(issuedFor with { RefusedAt = null, RefusedFor = null }, cancellationToken)
                .ConfigureAwait(false);
    }

    private async ValueTask<PairingOutcome> RepeatAsync(IDeviceWork work, DeviceCodeEntry code, string? sentHash,
        CancellationToken cancellationToken) {
        if (sentHash is null || code.UsedTokenHash is null || !SameHash(sentHash, code.UsedTokenHash)
            || code.RepeatUntil <= Now())
            return DeviceErrors.CodeInvalid;

        var device = await work.FindAsync(code.PairedDeviceId!, cancellationToken).ConfigureAwait(false);
        return device is { State: DeviceState.Active } && IsCallers(device)
            ? new DevicePairing { Device = ToDevice(device), IssuedForDeviceId = code.DeviceId }
            : DeviceErrors.CodeInvalid;
    }

    private bool CanPair(DeviceCodeEntry code, DeviceEntry? device) {
        return !code.IsUsed && code.ExpiresAt > Now() && device is not null && IsCallers(device)
               && device.State is DeviceState.Pending or DeviceState.Active;
    }

    private static bool CanAdopt(DeviceCodeEntry code, DeviceEntry issuedFor, DeviceEntry known) {
        return code.Adopt && known.State == DeviceState.Active && known.Kind == issuedFor.Kind;
    }

    private ValueTask<Result<Device>> MoveAsync(string deviceId, DeviceState from, DeviceState to, string noted,
        CancellationToken cancellationToken) {
        return ChangeAsync(deviceId, device => device.State == to ? device
            : device.State == from ? device with { State = to }
            : DeviceErrors.State(device.State), noted, cancellationToken);
    }

    private async ValueTask<Result<Device>> ChangeAsync(string deviceId, Func<DeviceEntry, Result<DeviceEntry>> change,
        string? noted, CancellationToken cancellationToken) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        await using var work = await store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var device = await LockCallersAsync(work, deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null) return DeviceErrors.NotFound;

        var changed = change(device);
        if (!changed.IsSuccess) return changed.Error;
        if (changed.Value == device) return ToDevice(device);

        var now = Now();
        var result = changed.Value;
        await work.UpdateAsync(result, cancellationToken).ConfigureAwait(false);
        // Its time in the old state says nothing about whether it is there now.
        if (result.State != device.State)
            result = result with {
                Status = await WatchAsync(work, deviceId, now, null, cancellationToken).ConfigureAwait(false)
            };
        if (noted is not null)
            await NoteAsync(work, deviceId, noted, now, noted == DeviceHistoryKinds.Renamed ? device.Name : null,
                cancellationToken).ConfigureAwait(false);
        work.Announce(DeviceChange.Of(result, kinds));
        await work.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToDevice(result);
    }

    // Its silence counts from now on, and it is not offline until that was too long. The mark of a device that is back stays
    // for the one who tells of its return; that of a device in another state ends here.
    private async ValueTask<DeviceStatusEntry> WatchAsync(IDeviceWork work, string deviceId, DateTimeOffset now,
        DateTimeOffset? heard, CancellationToken cancellationToken, bool isBack = false) {
        var status = await work.LockStatusAsync(deviceId, cancellationToken).ConfigureAwait(false);
        status = status with { WatchedFrom = now, OfflineSince = isBack ? status.OfflineSince : null, LastSeenAt = heard ?? status.LastSeenAt };
        await work.PutStatusAsync(status, null, now, cancellationToken).ConfigureAwait(false);
        contacts.WatchFrom(deviceId, now);
        return status;
    }

    private static ValueTask NoteAsync(IDeviceWork work, string deviceId, string kind, DateTimeOffset now, string? message,
        CancellationToken cancellationToken) {
        return work.AddHistoryAsync([new DeviceHistoryDraft { DeviceId = deviceId, Kind = kind, At = now, Message = message }],
            cancellationToken);
    }

    private async ValueTask<DeviceEntry?> LockCallersAsync(IDeviceWork work, string deviceId,
        CancellationToken cancellationToken) {
        var locked = await work.LockAsync([deviceId], cancellationToken).ConfigureAwait(false);
        return locked.TryGetValue(deviceId, out var device) && IsCallers(device) ? device : null;
    }

    // A contact this node heard may not be written yet.
    private Device ToDevice(DeviceEntry device) {
        return device.ToDevice(kinds, contacts.LastHeard(device.Id));
    }

    // The tenant the caller is in: none in the system scope, in no tenant, or without tenancy (ADR-0224, point 7).
    private string? CallersTenant() {
        return services.GetService(typeof(ITenantContext)) is ITenantContext { IsSystemScope: false } tenant
            ? tenant.TenantId
            : null;
    }

    private bool IsCallers(DeviceEntry device) {
        return CallersTenant() is not { } tenant || device.TenantId == tenant;
    }

    private DateTimeOffset Now() {
        return DeviceTimes.Now(timeProvider);
    }

    private static bool SameHash(string left, string right) {
        return DeviceCredentialService.SameHash(left, right);
    }

    private static bool IsKind(string? kind) {
        return kind is { Length: > 0 and <= MaxKindLength } && kind[0] is >= 'a' and <= 'z'
                                                            && !kind.AsSpan().ContainsAnyExcept(KindCharacters);
    }

    private static bool IsName(string? name) {
        return Fits(name, MaxNameLength) && !string.IsNullOrWhiteSpace(name);
    }

    private static bool IsHardwareId(string hardwareId) {
        return hardwareId.Length is > 0 and <= MaxHardwareIdLength
               && !hardwareId.AsSpan().ContainsAnyExceptInRange(' ', '~');
    }

    private static bool IsTokenHash(string? hash) {
        return hash is { Length: 64 } && !hash.AsSpan().ContainsAnyExcept("0123456789abcdef");
    }

    private sealed record DeviceHardwareRefusal(string DeviceId, string KnownDeviceId);

    // What one attempt says: a result, or a refusal that is written once the attempt let go of its locks.
    private readonly record struct PairingOutcome(Result<DevicePairing> Result, DeviceHardwareRefusal? Refusal) {
        public static implicit operator PairingOutcome(AppError error) => new(error, null);

        public static implicit operator PairingOutcome(DevicePairing pairing) => new(pairing, null);

        public static implicit operator PairingOutcome(DeviceHardwareRefusal refusal) =>
            new(DeviceErrors.HardwareKnown, refusal);
    }
}
