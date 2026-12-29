using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Devices;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>
/// The rules of spec 0111 that hold for every store, run against the one in memory and the one on PostgreSQL (FR-040).
/// </summary>
public abstract class DeviceContractTests {
    protected const string Kind = "greenhouse.valve";

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract Task<IServiceProvider> ServicesAsync();

    private protected async Task<DeviceCaller> CallerAsync(string? tenant = null) {
        return new DeviceCaller(await ServicesAsync(), tenant);
    }

    [Fact]
    public async Task Create_MakesAPendingDevice_ThatCanBeRead() {
        await using var caller = await CallerAsync();

        var created = (await caller.Devices.CreateAsync(new DeviceCreateOptions { Kind = Kind, Name = "North 3" }, Ct)).Value;

        created.State.Should().Be(DeviceState.Pending);
        created.CreatedAt.Should().Be(caller.Now);
        created.PairedAt.Should().BeNull();
        created.HardwareId.Should().BeNull();
        created.NeedsKind.Should().BeFalse();
        (await caller.Devices.FindAsync(created.Id, Ct)).Should().Be(created);
        (await caller.Devices.FindAsync("nobody", Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("a.b-9", true)]
    [InlineData("", false)]
    [InlineData("9a", false)]
    [InlineData("Valve", false)]
    [InlineData("a b", false)]
    [InlineData("a_b", false)]
    public async Task AKind_HasOneForm(string kind, bool valid) {
        await using var caller = await CallerAsync();

        var created = await caller.Devices.CreateAsync(new DeviceCreateOptions { Kind = kind, Name = "x" }, Ct);

        Code(created).Should().Be(valid ? null : DeviceErrorCodes.KindInvalid);
    }

    [Fact]
    public async Task Lengths_AreBounded() {
        await using var caller = await CallerAsync();
        var prefix = Guid.CreateVersion7().ToString("N");

        Code(await CreateAsync(kind: new string('a', 64))).Should().BeNull();
        Code(await CreateAsync(kind: new string('a', 65))).Should().Be(DeviceErrorCodes.KindInvalid);
        Code(await CreateAsync(name: new string('n', 200))).Should().BeNull();
        Code(await CreateAsync(name: new string('n', 201))).Should().Be(DeviceErrorCodes.NameInvalid);
        Code(await CreateAsync(name: " ")).Should().Be(DeviceErrorCodes.NameInvalid);
        Code(await CreateAsync(name: "a\0b")).Should().Be(DeviceErrorCodes.NameInvalid);
        Code(await CreateAsync(id: prefix.PadRight(128, '_'))).Should().BeNull();
        Code(await CreateAsync(id: prefix.PadRight(129, '_'))).Should().Be(DeviceErrorCodes.IdInvalid);
        Code(await CreateAsync(id: "")).Should().Be(DeviceErrorCodes.IdInvalid);
        Code(await CreateAsync(id: "a.b")).Should().Be(DeviceErrorCodes.IdInvalid);
        Code(await CreateAsync(id: "ä")).Should().Be(DeviceErrorCodes.IdInvalid);
        Code(await CreateAsync(id: prefix + ":A-z_9")).Should().BeNull();

        ValueTask<Result<Device>> CreateAsync(string kind = Kind, string name = "x", string? id = null) {
            return caller.Devices.CreateAsync(new DeviceCreateOptions { Kind = kind, Name = name, Id = id }, Ct);
        }
    }

    [Fact]
    public async Task ASecondDeviceWithOneId_IsRefused() {
        await using var caller = await CallerAsync();
        var first = await caller.CreateAsync();

        var second = await caller.Devices.CreateAsync(
            new DeviceCreateOptions { Kind = "other", Name = "other", Id = first.Id }, Ct);

        Code(second).Should().Be(DeviceErrorCodes.IdTaken);
        (await caller.Devices.FindAsync(first.Id, Ct)).Should().Be(first);
    }

    [Fact]
    public async Task List_PagesInAStableOrder_AndNarrowsByKindAndState() {
        await using var caller = await CallerAsync();
        var kind = "list-" + Guid.CreateVersion7().ToString("N");
        var devices = new List<Device>();
        for (var index = 0; index < 5; index++) devices.Add(await caller.CreateAsync(kind));
        await caller.CreateAsync();
        await caller.PairAsync(devices[1].Id);
        await caller.PairAsync(devices[3].Id);

        var pages = new List<IReadOnlyList<string>>();
        string? after = null;
        do {
            var page = await caller.Devices.ListAsync(new DeviceQuery { Kind = kind, Limit = 2, After = after }, Ct);
            pages.Add([.. page.Items.Select(static device => device.Id)]);
            after = page.Next;
        } while (after is not null);

        pages.Select(static page => page.Count).Should().Equal(2, 2, 1);
        pages.SelectMany(static page => page).Should().Equal(
            devices.Select(static device => device.Id).Order(StringComparer.Ordinal));
        var active = await caller.Devices.ListAsync(new DeviceQuery { Kind = kind, State = DeviceState.Active }, Ct);
        active.Items.Select(static device => device.Id).Should().BeEquivalentTo(devices[1].Id, devices[3].Id);
        active.Next.Should().BeNull();
    }

    // What an operator's client sends is no error of the server.
    [Fact]
    public async Task List_FindsNothingForATextNoDeviceCanHave() {
        await using var caller = await CallerAsync();
        await caller.CreateAsync();
        foreach (var query in new DeviceQuery[] {
                     new() { Kind = "a\0" }, new() { SoftwareVersion = "a\0" }, new() { Search = "\0" }, new() { After = "\0" }
                 })
            (await caller.Devices.ListAsync(query, Ct)).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Rename_ChangesTheName() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();

        (await caller.Devices.RenameAsync(device.Id, "South 1", Ct)).Value.Name.Should().Be("South 1");

        (await caller.Devices.FindAsync(device.Id, Ct)).Should().Be(device with { Name = "South 1" });
        Code(await caller.Devices.RenameAsync(device.Id, "", Ct)).Should().Be(DeviceErrorCodes.NameInvalid);
        Code(await caller.Devices.RenameAsync("nobody", "x", Ct)).Should().Be(DeviceErrorCodes.NotFound);
    }

    // FR-004. A call that finds the device where it would bring it changes nothing and succeeds.
    [Theory]
    [InlineData(DeviceState.Pending, "block", null)]
    [InlineData(DeviceState.Pending, "unblock", null)]
    [InlineData(DeviceState.Pending, "retire", DeviceState.Retired)]
    [InlineData(DeviceState.Pending, "code", DeviceState.Pending)]
    [InlineData(DeviceState.Pending, "token", null)]
    [InlineData(DeviceState.Active, "block", DeviceState.Blocked)]
    [InlineData(DeviceState.Active, "unblock", DeviceState.Active)]
    [InlineData(DeviceState.Active, "retire", DeviceState.Retired)]
    [InlineData(DeviceState.Active, "code", DeviceState.Active)]
    [InlineData(DeviceState.Active, "token", DeviceState.Active)]
    [InlineData(DeviceState.Blocked, "block", DeviceState.Blocked)]
    [InlineData(DeviceState.Blocked, "unblock", DeviceState.Active)]
    [InlineData(DeviceState.Blocked, "retire", DeviceState.Retired)]
    [InlineData(DeviceState.Blocked, "code", null)]
    [InlineData(DeviceState.Blocked, "token", null)]
    [InlineData(DeviceState.Retired, "block", null)]
    [InlineData(DeviceState.Retired, "unblock", null)]
    [InlineData(DeviceState.Retired, "retire", DeviceState.Retired)]
    [InlineData(DeviceState.Retired, "code", null)]
    [InlineData(DeviceState.Retired, "token", null)]
    public async Task EveryStateAndOperation(DeviceState from, string operation, DeviceState? to) {
        await using var caller = await CallerAsync();
        var device = await caller.InStateAsync(from);

        var code = operation switch {
            "block" => Code(await caller.Devices.BlockAsync(device.Id, Ct)),
            "unblock" => Code(await caller.Devices.UnblockAsync(device.Id, Ct)),
            "retire" => Code(await caller.Devices.RetireAsync(device.Id, Ct)),
            "code" => Code(await caller.Devices.IssueCodeAsync(device.Id, cancellationToken: Ct)),
            _ => Code(await caller.Devices.ReplaceTokenAsync(device.Id, cancellationToken: Ct))
        };

        code.Should().Be(to is null ? DeviceErrorCodes.State : null);
        (await caller.Devices.FindAsync(device.Id, Ct))!.State.Should().Be(to ?? from);
    }

    [Fact]
    public async Task AnUnknownDevice_IsNotFound() {
        await using var caller = await CallerAsync();

        Code(await caller.Devices.BlockAsync("nobody", Ct)).Should().Be(DeviceErrorCodes.NotFound);
        Code(await caller.Devices.RetireAsync("nobody", Ct)).Should().Be(DeviceErrorCodes.NotFound);
        Code(await caller.Devices.IssueCodeAsync("nobody", cancellationToken: Ct)).Should().Be(DeviceErrorCodes.NotFound);
        Code(await caller.Devices.ReplaceTokenAsync("nobody", cancellationToken: Ct)).Should().Be(DeviceErrorCodes.NotFound);
        (await caller.Devices.RevokeCodesAsync("nobody", Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task Pairing_WithTheDevicesToken_MakesItActive_AndTheTokenSignsItIn() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var token = DeviceToken.Create();
        var code = await caller.IssueAsync(device.Id);

        var paired = (await caller.Devices.PairAsync(new DevicePairingRequest {
            Code = code.Code, Token = token, HardwareId = "7C:DF:A1:00:11:22 " + device.Id[..8]
        }, Ct)).Value;

        paired.Token.Should().BeNull("the device has it");
        paired.Key.Should().BeNull();
        paired.Adopted.Should().BeFalse();
        paired.IssuedForDeviceId.Should().Be(device.Id);
        paired.Device.Should().Be(device with {
            State = DeviceState.Active, PairedAt = caller.Now, HardwareId = "7C:DF:A1:00:11:22 " + device.Id[..8],
            LastSeenAt = paired.Device.LastSeenAt // spec 0120, FR-006: pairing is a contact
        });
        paired.Device.LastSeenAt.Should().Be(caller.Now);
        (await caller.Devices.FindAsync(device.Id, Ct)).Should().Be(paired.Device);
        var match = await caller.Credentials.VerifyTokenAsync(device.Id, token, Ct);
        match!.IsBlocked.Should().BeFalse();
        match.Device.Should().Be(new DeviceIdentity { Id = device.Id, Kind = Kind, Name = device.Name, Generation = 1 });
        (await caller.Credentials.VerifyTokenAsync(device.Id, DeviceToken.Create(), Ct)).Should().BeNull();
        (await caller.Credentials.VerifyTokenAsync("nobody", token, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Pairing_WithoutAToken_AnswersOneElarionMade() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();

        var paired = await caller.PairAsync(device.Id, sendToken: false);

        paired.Token.Should().HaveLength(43);
        (await caller.SignsInAsync(device.Id, paired.Token!)).Should().BeTrue();
    }

    [Fact]
    public async Task ACode_IsTakenAsAPersonTypesIt() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var code = await caller.IssueAsync(device.Id);
        code.Code.Should().HaveLength(8);
        code.Code.ToCharArray().Should().OnlyContain(static ch => DeviceOptions.DefaultCodeAlphabet.Contains(ch));
        code.ExpiresAt.Should().Be(caller.Now + TimeSpan.FromMinutes(10));

        var typed = $" {code.Code[..4].ToLowerInvariant()}-{code.Code[4..]}. ";

        (await caller.Devices.PairAsync(new DevicePairingRequest { Code = typed }, Ct)).IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" - ")]
    [InlineData("NOPE2345")]
    public async Task AnUnknownCode_IsInvalid(string code) {
        await using var caller = await CallerAsync();

        Code(await caller.Devices.PairAsync(new DevicePairingRequest { Code = code }, Ct))
            .Should().Be(DeviceErrorCodes.CodeInvalid);
    }

    [Fact]
    public async Task ExpiredReplacedRevokedAndUsedCodes_AreAllTheSameError() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var token = DeviceToken.Create();
        var errors = new List<AppError>();

        var replaced = await caller.IssueAsync(device.Id);
        var used = await caller.IssueAsync(device.Id, TimeSpan.FromMinutes(1));
        errors.Add((await TryAsync(replaced)).Error);
        (await TryAsync(used)).IsSuccess.Should().BeTrue();
        errors.Add((await caller.Devices.PairAsync(
            new DevicePairingRequest { Code = used.Code, Token = DeviceToken.Create() }, Ct)).Error);
        errors.Add((await caller.Devices.PairAsync(new DevicePairingRequest { Code = used.Code }, Ct)).Error);
        var revoked = await caller.IssueAsync(device.Id);
        (await caller.Devices.RevokeCodesAsync(device.Id, Ct)).Should().BeTrue();
        (await caller.Devices.RevokeCodesAsync(device.Id, Ct)).Should().BeFalse();
        errors.Add((await TryAsync(revoked)).Error);
        var expired = await caller.IssueAsync(device.Id, TimeSpan.FromMinutes(1));
        caller.Time.Advance(TimeSpan.FromMinutes(1));
        errors.Add((await TryAsync(expired)).Error);
        errors.Add((await caller.Devices.PairAsync(new DevicePairingRequest { Code = "NOPE2345" }, Ct)).Error);

        errors.Should().HaveCount(6).And.OnlyContain(error =>
            error.Code == DeviceErrorCodes.CodeInvalid && error.Message == errors[0].Message && error.Data == null);
        (await caller.SignsInAsync(device.Id, token)).Should().BeTrue("the failed attempts changed nothing");

        ValueTask<Result<DevicePairing>> TryAsync(DevicePairingCode code) {
            return caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, Token = token }, Ct);
        }
    }

    [Fact]
    public async Task TheSameRequest_GetsTheSameAnswer_UntilTheCodeWouldHaveExpired() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var code = await caller.IssueAsync(device.Id);
        var request = new DevicePairingRequest { Code = code.Code, Token = DeviceToken.Create() };
        var first = (await caller.Devices.PairAsync(request, Ct)).Value;

        caller.Time.Advance(TimeSpan.FromMinutes(9));
        var second = (await caller.Devices.PairAsync(request, Ct)).Value;

        second.Should().Be(first);
        (await caller.GenerationAsync(device.Id, request.Token)).Should().Be(1, "nothing was paired again");
        caller.Time.Advance(TimeSpan.FromMinutes(1));
        Code(await caller.Devices.PairAsync(request, Ct)).Should().Be(DeviceErrorCodes.CodeInvalid);
    }

    [Fact]
    public async Task ARepeat_NeedsAnActiveDevice() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var code = await caller.IssueAsync(device.Id);
        var request = new DevicePairingRequest { Code = code.Code, Token = DeviceToken.Create() };
        (await caller.Devices.PairAsync(request, Ct)).IsSuccess.Should().BeTrue();

        await caller.Devices.BlockAsync(device.Id, Ct);
        Code(await caller.Devices.PairAsync(request, Ct)).Should().Be(DeviceErrorCodes.CodeInvalid);
        await caller.Devices.UnblockAsync(device.Id, Ct);
        (await caller.Devices.PairAsync(request, Ct)).IsSuccess.Should().BeTrue();

        // A newer code replaces the used one as well: its answer would name a token that is about to end.
        await caller.IssueAsync(device.Id);
        Code(await caller.Devices.PairAsync(request, Ct)).Should().Be(DeviceErrorCodes.CodeInvalid);
    }

    [Fact]
    public async Task ACodeOfADeviceThatWasBlockedOrRetired_DoesNotPair() {
        await using var caller = await CallerAsync();
        foreach (var state in new[] { DeviceState.Blocked, DeviceState.Retired }) {
            var device = await caller.InStateAsync(DeviceState.Active);
            var code = await caller.IssueAsync(device.Id);
            _ = state == DeviceState.Blocked
                ? await caller.Devices.BlockAsync(device.Id, Ct)
                : await caller.Devices.RetireAsync(device.Id, Ct);

            Code(await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code }, Ct))
                .Should().Be(DeviceErrorCodes.CodeInvalid);
            (await caller.Devices.FindAsync(device.Id, Ct))!.State.Should().Be(state);
        }
    }

    [Theory]
    [InlineData(42, false)]
    [InlineData(43, true)]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public async Task AToken_HasOneForm_AndABadOneLeavesTheCode(int length, bool valid) {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var code = await caller.IssueAsync(device.Id);

        var paired = await caller.Devices.PairAsync(
            new DevicePairingRequest { Code = code.Code, Token = Random(length) }, Ct);

        Code(paired).Should().Be(valid ? null : DeviceErrorCodes.TokenInvalid);
        if (valid) return;
        foreach (var bad in new[] { Random(43)[..42] + "=", Random(43)[..42] + ".", Random(43)[..42] + "é", "" })
            Code(await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, Token = bad }, Ct))
                .Should().Be(DeviceErrorCodes.TokenInvalid);
        (await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, Token = Random(43) }, Ct))
            .IsSuccess.Should().BeTrue();

        static string Random(int length) {
            return string.Concat(DeviceToken.Create(), DeviceToken.Create(), DeviceToken.Create(), DeviceToken.Create())[..length];
        }
    }

    [Theory]
    [InlineData(DeviceCredentialKind.Token, DeviceCredentialKind.Token)]
    [InlineData(DeviceCredentialKind.Token, DeviceCredentialKind.Key)]
    [InlineData(DeviceCredentialKind.Key, DeviceCredentialKind.Token)]
    [InlineData(DeviceCredentialKind.Key, DeviceCredentialKind.Key)]
    public async Task PairingAgain_EndsTheEarlierCredential(DeviceCredentialKind first, DeviceCredentialKind second) {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var earlier = await caller.PairAsync(device.Id, first, sendToken: false);
        (await SignsInAsync(earlier)).Should().BeTrue();

        var later = await caller.PairAsync(device.Id, second, sendToken: false);

        (await SignsInAsync(earlier)).Should().BeFalse();
        (await SignsInAsync(later)).Should().BeTrue();

        Task<bool> SignsInAsync(DevicePairing pairing) {
            return pairing.Token is { } token
                ? caller.SignsInAsync(device.Id, token)
                : caller.SignsInWithKeyAsync(device.Id, pairing.Key!.Value.ToArray());
        }
    }

    [Fact]
    public async Task ADeviceKey_IsMadeByElarion_AndSignsInOnlyAnActiveDevice() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var code = await caller.IssueAsync(device.Id);
        Code(await caller.Devices.PairAsync(new DevicePairingRequest {
            Code = code.Code, Token = DeviceToken.Create(), Credential = DeviceCredentialKind.Key
        }, Ct)).Should().Be(DeviceErrorCodes.TokenInvalid, "the device would believe its token works");

        var paired = (await caller.Devices.PairAsync(
            new DevicePairingRequest { Code = code.Code, Credential = DeviceCredentialKind.Key }, Ct)).Value;

        paired.Token.Should().BeNull();
        var key = paired.Key!.Value.ToArray();
        key.Should().HaveCount(32);
        (await caller.SignsInWithKeyAsync(device.Id, key)).Should().BeTrue();
        Code(await caller.Devices.ReplaceTokenAsync(device.Id, cancellationToken: Ct)).Should().Be(DeviceErrorCodes.NoToken);
        await caller.Devices.BlockAsync(device.Id, Ct);
        (await caller.SignsInWithKeyAsync(device.Id, key)).Should().BeFalse();
        await caller.Devices.UnblockAsync(device.Id, Ct);
        (await caller.SignsInWithKeyAsync(device.Id, key)).Should().BeTrue();
        await caller.Devices.RetireAsync(device.Id, Ct);
        (await caller.SignsInWithKeyAsync(device.Id, key)).Should().BeFalse();
    }

    [Fact]
    public async Task ABlockedDevice_ProvesWhoItIs_AndARetiredOneDoesNot() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var token = (await caller.PairAsync(device.Id, sendToken: false)).Token!;

        await caller.Devices.BlockAsync(device.Id, Ct);

        (await caller.Credentials.VerifyTokenAsync(device.Id, token, Ct))!.IsBlocked.Should().BeTrue();
        (await caller.Credentials.VerifyTokenAsync(device.Id, DeviceToken.Create(), Ct)).Should().BeNull();
        await caller.Devices.UnblockAsync(device.Id, Ct);
        (await caller.SignsInAsync(device.Id, token)).Should().BeTrue();
        await caller.Devices.RetireAsync(device.Id, Ct);
        (await caller.Credentials.VerifyTokenAsync(device.Id, token, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task AReplacedToken_Works_UntilTheNewOneWasUsed() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var first = (await caller.PairAsync(device.Id, sendToken: false)).Token!;

        var lost = (await caller.Devices.ReplaceTokenAsync(device.Id, cancellationToken: Ct)).Value.Token!;
        var second = DeviceToken.Create();
        (await caller.Devices.ReplaceTokenAsync(device.Id, second, Ct)).Value.Token.Should().BeNull("the device has it");
        (await caller.Devices.ReplaceTokenAsync(device.Id, second, Ct)).IsSuccess.Should().BeTrue("it may repeat");

        (await caller.SignsInAsync(device.Id, lost)).Should().BeFalse("a second replacement took its place");
        (await caller.SignsInAsync(device.Id, first)).Should().BeTrue();
        (await caller.SignsInAsync(device.Id, first)).Should().BeTrue();
        var both = await Task.WhenAll(caller.SignsInAsync(device.Id, second), caller.SignsInAsync(device.Id, second));
        both.Should().Equal(true, true);
        (await caller.SignsInAsync(device.Id, first)).Should().BeFalse();
        (await caller.Devices.ReplaceTokenAsync(device.Id, second, Ct)).IsSuccess.Should().BeTrue("the answer was lost");
        (await caller.SignsInAsync(device.Id, second)).Should().BeTrue();
        (await caller.GenerationAsync(device.Id, second)).Should().Be(1, "its connections stay");
        Code(await caller.Devices.ReplaceTokenAsync(device.Id, "short", Ct)).Should().Be(DeviceErrorCodes.TokenInvalid);
    }

    [Fact]
    public async Task ABlockedDevice_DoesNotUseUpItsReplacementToken() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var first = (await caller.PairAsync(device.Id, sendToken: false)).Token!;
        var second = (await caller.Devices.ReplaceTokenAsync(device.Id, cancellationToken: Ct)).Value.Token!;
        await caller.Devices.BlockAsync(device.Id, Ct);

        (await caller.Credentials.VerifyTokenAsync(device.Id, second, Ct))!.IsBlocked.Should().BeTrue();

        await caller.Devices.UnblockAsync(device.Id, Ct);
        (await caller.SignsInAsync(device.Id, first)).Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("tab\there")]
    [InlineData("ü")]
    public async Task AHardwareId_IsPrintableAscii(string hardwareId) {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var code = await caller.IssueAsync(device.Id);

        Code(await PairAsync(hardwareId)).Should().Be(DeviceErrorCodes.HardwareInvalid);
        Code(await PairAsync(new string('x', 129))).Should().Be(DeviceErrorCodes.HardwareInvalid);
        Code(await PairAsync(device.Id.PadRight(128, '~'))).Should().BeNull("the code still works");

        ValueTask<Result<DevicePairing>> PairAsync(string sent) {
            return caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, HardwareId = sent }, Ct);
        }
    }

    [Fact]
    public async Task AKnownChip_IsRefused_AndTheOperatorLearnsWhichDeviceItIs() {
        await using var caller = await CallerAsync();
        var chip = NewChip();
        var known = await caller.CreateAsync();
        var knownToken = (await caller.PairAsync(known.Id, sendToken: false, hardwareId: chip)).Token!;
        var created = await caller.CreateAsync();
        var code = await caller.IssueAsync(created.Id);

        var refused = await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, HardwareId = chip }, Ct);

        refused.Error.Code.Should().Be(DeviceErrorCodes.HardwareKnown);
        refused.Error.ToString().Should().NotContain(known.Id).And.NotContain(known.Name);
        (await caller.SignsInAsync(known.Id, knownToken)).Should().BeTrue();
        var read = (await caller.Devices.FindAsync(created.Id, Ct))!;
        read.State.Should().Be(DeviceState.Pending);
        read.Refusal.Should().Be(new DeviceRefusal { At = caller.Now, KnownDeviceId = known.Id });

        var paired = await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, HardwareId = NewChip() }, Ct);
        paired.Value.Device.Refusal.Should().BeNull("the code stayed valid, and the next pairing clears the refusal");
        (await caller.Devices.FindAsync(created.Id, Ct))!.Refusal.Should().BeNull();
    }

    [Fact]
    public async Task ARefusal_NeedsAValidCode() {
        await using var caller = await CallerAsync();
        var chip = NewChip();
        await caller.PairAsync((await caller.CreateAsync()).Id, hardwareId: chip);
        var created = await caller.CreateAsync();
        var code = await caller.IssueAsync(created.Id);
        caller.Time.Advance(TimeSpan.FromMinutes(10));

        Code(await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, HardwareId = chip }, Ct))
            .Should().Be(DeviceErrorCodes.CodeInvalid);
        (await caller.Devices.FindAsync(created.Id, Ct))!.Refusal.Should().BeNull();
    }

    [Fact]
    public async Task AKnownChip_IsAdopted_WithACodeThatSaysSo() {
        await using var caller = await CallerAsync();
        var chip = NewChip();
        var known = await caller.CreateAsync();
        var before = (await caller.PairAsync(known.Id, sendToken: false, hardwareId: chip)).Token!;
        var created = await caller.CreateAsync();
        var code = await caller.IssueAsync(created.Id, adopt: true);
        var request = new DevicePairingRequest { Code = code.Code, HardwareId = chip, Token = DeviceToken.Create() };

        var paired = (await caller.Devices.PairAsync(request, Ct)).Value;

        paired.Device.Id.Should().Be(known.Id);
        paired.Device.Name.Should().Be(known.Name);
        paired.IssuedForDeviceId.Should().Be(created.Id);
        paired.Adopted.Should().BeTrue();
        (await caller.Devices.FindAsync(created.Id, Ct)).Should().BeNull();
        (await caller.SignsInAsync(known.Id, request.Token)).Should().BeTrue();
        (await caller.SignsInAsync(known.Id, before)).Should().BeFalse();
        (await caller.Devices.PairAsync(request, Ct)).Value.Should().Be(paired, "the answer may have been lost");
    }

    [Fact]
    public async Task Adoption_LeavesAnActiveDeviceTheCodeWasIssuedFor() {
        await using var caller = await CallerAsync();
        var chip = NewChip();
        var known = await caller.CreateAsync();
        await caller.PairAsync(known.Id, hardwareId: chip);
        var other = await caller.CreateAsync();
        var token = (await caller.PairAsync(other.Id, sendToken: false)).Token!;
        var code = await caller.IssueAsync(other.Id, adopt: true);

        (await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, HardwareId = chip }, Ct))
            .Value.Device.Id.Should().Be(known.Id);

        (await caller.SignsInAsync(other.Id, token)).Should().BeTrue();
    }

    [Theory]
    [InlineData("blocked")]
    [InlineData("kind")]
    public async Task Adoption_OfABlockedDeviceOrAnotherKind_IsRefused(string reason) {
        await using var caller = await CallerAsync();
        var chip = NewChip();
        var known = await caller.CreateAsync(reason == "kind" ? "other.kind" : Kind);
        await caller.PairAsync(known.Id, hardwareId: chip);
        if (reason == "blocked") await caller.Devices.BlockAsync(known.Id, Ct);
        var created = await caller.CreateAsync();
        var code = await caller.IssueAsync(created.Id, adopt: true);

        Code(await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, HardwareId = chip }, Ct))
            .Should().Be(DeviceErrorCodes.HardwareKnown);

        (await caller.Devices.FindAsync(created.Id, Ct))!.Refusal!.KnownDeviceId.Should().Be(known.Id);
    }

    [Fact]
    public async Task ARetiredDevice_FreesItsHardwareId() {
        await using var caller = await CallerAsync();
        var chip = NewChip();
        var known = await caller.CreateAsync();
        await caller.PairAsync(known.Id, hardwareId: chip);
        await caller.Devices.RetireAsync(known.Id, Ct);

        var paired = await caller.PairAsync((await caller.CreateAsync()).Id, hardwareId: chip);

        paired.Device.HardwareId.Should().Be(chip);
        (await caller.Devices.FindAsync(known.Id, Ct))!.HardwareId.Should().Be(chip, "it says which chip it was");
    }

    [Fact]
    public async Task PairingAgain_KeepsTheHardwareId_UnlessTheDeviceSendsAnother() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var chip = NewChip();
        await caller.PairAsync(device.Id, hardwareId: chip);

        (await caller.PairAsync(device.Id)).Device.HardwareId.Should().Be(chip);
        (await caller.PairAsync(device.Id, hardwareId: chip)).Device.HardwareId.Should().Be(chip);
        var newChip = NewChip();
        (await caller.PairAsync(device.Id, hardwareId: newChip)).Device.HardwareId.Should().Be(newChip);
        (await caller.PairAsync((await caller.CreateAsync()).Id, hardwareId: chip)).Device.HardwareId.Should().Be(chip);
    }

    [Fact]
    public async Task ACallerInATenant_SeesOnlyItsDevices() {
        var tenantA = "a" + Guid.CreateVersion7().ToString("N");
        await using var acme = await CallerAsync(tenantA);
        await using var globex = await CallerAsync("b" + tenantA);
        await using var nobody = await CallerAsync();
        var device = await acme.CreateAsync();
        var code = await acme.IssueAsync(device.Id);

        device.TenantId.Should().Be(tenantA);
        (await acme.Devices.ListAsync(cancellationToken: Ct)).Items.Should().ContainSingle().Which.Should().Be(device);
        (await globex.Devices.ListAsync(cancellationToken: Ct)).Items.Should().BeEmpty();
        (await globex.Devices.FindAsync(device.Id, Ct)).Should().BeNull();
        Code(await globex.Devices.RenameAsync(device.Id, "x", Ct)).Should().Be(DeviceErrorCodes.NotFound);
        Code(await globex.Devices.RetireAsync(device.Id, Ct)).Should().Be(DeviceErrorCodes.NotFound);
        Code(await globex.Devices.IssueCodeAsync(device.Id, cancellationToken: Ct)).Should().Be(DeviceErrorCodes.NotFound);
        (await globex.Devices.RevokeCodesAsync(device.Id, Ct)).Should().BeFalse();
        Code(await globex.Devices.PairAsync(new DevicePairingRequest { Code = code.Code }, Ct))
            .Should().Be(DeviceErrorCodes.CodeInvalid);
        Code(await globex.Devices.CreateAsync(new DeviceCreateOptions { Id = device.Id, Kind = Kind, Name = "x" }, Ct))
            .Should().Be(DeviceErrorCodes.IdTaken);

        // The device that is being paired is in no tenant yet.
        var paired = await nobody.Devices.PairAsync(new DevicePairingRequest { Code = code.Code }, Ct);
        paired.Value.Device.TenantId.Should().Be(tenantA);
        (await nobody.Credentials.VerifyTokenAsync(device.Id, paired.Value.Token!, Ct))!.Device.TenantId.Should().Be(tenantA);
        (await acme.Devices.FindAsync(device.Id, Ct))!.State.Should().Be(DeviceState.Active);
    }

    [Fact]
    public async Task TheSystemScope_SeesEveryTenantsDevices() {
        await using var acme = await CallerAsync("a" + Guid.CreateVersion7().ToString("N"));
        await using var system = await CallerAsync("b" + Guid.CreateVersion7().ToString("N"));
        var device = await acme.CreateAsync();

        using (system.Services.GetRequiredService<ITenantContext>().SystemScope()) {
            (await system.Devices.FindAsync(device.Id, Ct)).Should().Be(device);
        }

        (await system.Devices.FindAsync(device.Id, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task AHardwareId_IsKnownPerTenant() {
        await using var acme = await CallerAsync("a" + Guid.CreateVersion7().ToString("N"));
        await using var globex = await CallerAsync("b" + Guid.CreateVersion7().ToString("N"));
        var chip = NewChip();

        await acme.PairAsync((await acme.CreateAsync()).Id, hardwareId: chip);
        var other = await globex.PairAsync((await globex.CreateAsync()).Id, hardwareId: chip);

        other.Device.HardwareId.Should().Be(chip);
    }

    [Fact]
    public async Task AnImportedDevice_SignsInWithTheTokenItHas_AndImportingAgainChangesNothing() {
        await using var caller = await CallerAsync();
        var token = "legacy-secret-" + DeviceToken.Create();
        var import = new DeviceImport {
            Id = "valve_" + Guid.CreateVersion7().ToString("N"), Kind = Kind, Name = "North 3", HardwareId = NewChip(),
            TokenHash = DeviceToken.Hash(token)
        };

        var imported = (await caller.Devices.ImportAsync(import, Ct)).Value;

        imported.State.Should().Be(DeviceState.Active);
        imported.HardwareId.Should().Be(import.HardwareId);
        (await caller.SignsInAsync(import.Id, token)).Should().BeTrue();
        caller.Time.Advance(TimeSpan.FromMinutes(1));
        // The only node of a host tells the contact of that sign-in at once.
        ((await caller.Devices.ImportAsync(import, Ct)).Value with { LastSeenAt = null }).Should().Be(imported);

        // Whatever happened since, a second run of the import is no change.
        await caller.Devices.RenameAsync(import.Id, "Renamed", Ct);
        await caller.PairAsync(import.Id);
        var blocked = (await caller.Devices.BlockAsync(import.Id, Ct)).Value;
        (await caller.Devices.ImportAsync(import, Ct)).Value.Should().Be(blocked);
        Code(await caller.Devices.ImportAsync(import with { Kind = "other" }, Ct)).Should().Be(DeviceErrorCodes.IdTaken);
    }

    [Fact]
    public async Task Import_ActivatesADeviceThatWasCreatedBefore() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();
        var token = DeviceToken.Create();

        var imported = await caller.Devices.ImportAsync(new DeviceImport {
            Id = device.Id, Kind = device.Kind, Name = "Imported", TokenHash = DeviceToken.Hash(token)
        }, Ct);

        imported.Value.State.Should().Be(DeviceState.Active);
        (await caller.SignsInAsync(device.Id, token)).Should().BeTrue();
    }

    [Fact]
    public async Task Import_ChecksWhatItGets() {
        await using var caller = await CallerAsync();
        var chip = NewChip();
        await caller.PairAsync((await caller.CreateAsync()).Id, hardwareId: chip);
        var import = new DeviceImport {
            Id = Guid.CreateVersion7().ToString(), Kind = Kind, Name = "x", TokenHash = DeviceToken.Hash("x")
        };

        Code(await caller.Devices.ImportAsync(import with { Id = "a b" }, Ct)).Should().Be(DeviceErrorCodes.IdInvalid);
        Code(await caller.Devices.ImportAsync(import with { Kind = "A" }, Ct)).Should().Be(DeviceErrorCodes.KindInvalid);
        Code(await caller.Devices.ImportAsync(import with { Name = "" }, Ct)).Should().Be(DeviceErrorCodes.NameInvalid);
        foreach (var hash in new[] { import.TokenHash.ToUpperInvariant(), import.TokenHash[1..], "" })
            Code(await caller.Devices.ImportAsync(import with { TokenHash = hash }, Ct))
                .Should().Be(DeviceErrorCodes.TokenHashInvalid);
        Code(await caller.Devices.ImportAsync(import with { HardwareId = chip }, Ct))
            .Should().Be(DeviceErrorCodes.HardwareKnown);
        (await caller.Devices.FindAsync(import.Id, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task AKind_IsNotAssignedTwice() {
        await using var caller = await CallerAsync();
        var device = await caller.CreateAsync();

        Code(await caller.Devices.AssignKindAsync(device.Id, "other", Ct)).Should().Be(DeviceErrorCodes.KindAssigned);
        Code(await caller.Devices.AssignKindAsync(device.Id, "Other", Ct)).Should().Be(DeviceErrorCodes.KindInvalid);
    }

    protected static string NewChip() {
        return "chip-" + Guid.CreateVersion7().ToString("N");
    }

    protected static string? Code<T>(Result<T> result) {
        return result.IsSuccess ? null : result.Error.Code;
    }
}

/// <summary>The clock of the device tests.</summary>
internal static class DeviceClock {
    /// <summary>
    /// A clock that never shows whole microseconds, as on Linux and Windows. The system clock of macOS does, so a test
    /// that forgets that a device's times are as exact as PostgreSQL stores them would fail only on the other two.
    /// </summary>
    public static FakeTimeProvider Create() {
        var now = DateTimeOffset.UtcNow;
        return new FakeTimeProvider(now.AddTicks(7 - now.Ticks % TimeSpan.TicksPerMicrosecond));
    }
}

/// <summary>One caller of <see cref="IDevices"/>: a scope, in a tenant or in none.</summary>
internal sealed class DeviceCaller : IAsyncDisposable {
    private readonly AsyncServiceScope _scope;

    public DeviceCaller(IServiceProvider services, string? tenant = null) {
        _scope = services.CreateAsyncScope();
        if (tenant is not null) Services.GetRequiredService<ITenantContext>().Scope(tenant);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public IServiceProvider Services => _scope.ServiceProvider;

    public IDevices Devices => Services.GetRequiredService<IDevices>();

    public IDeviceCredentials Credentials => Services.GetRequiredService<IDeviceCredentials>();

    public FakeTimeProvider Time => (FakeTimeProvider)Services.GetRequiredService<TimeProvider>();

    /// <summary>The time a device call records now: the clock's, in whole microseconds, as PostgreSQL stores it.</summary>
    public DateTimeOffset Now {
        get {
            var now = Time.GetUtcNow();
            return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        }
    }

    public async Task<Device> CreateAsync(string kind = "greenhouse.valve") {
        return (await Devices.CreateAsync(new DeviceCreateOptions { Kind = kind, Name = "North 3" }, Ct)).Value;
    }

    public async Task<DevicePairingCode> IssueAsync(string deviceId, TimeSpan? timeToLive = null, bool adopt = false) {
        return (await Devices.IssueCodeAsync(deviceId,
            new DeviceCodeOptions { TimeToLive = timeToLive, AdoptKnownHardware = adopt }, Ct)).Value;
    }

    public async Task<DevicePairing> PairAsync(string deviceId, DeviceCredentialKind credential = DeviceCredentialKind.Token,
        bool sendToken = true, string? hardwareId = null) {
        var code = await IssueAsync(deviceId);
        var paired = await Devices.PairAsync(new DevicePairingRequest {
            Code = code.Code, Credential = credential, HardwareId = hardwareId,
            Token = sendToken && credential == DeviceCredentialKind.Token ? DeviceToken.Create() : null
        }, Ct);
        paired.IsSuccess.Should().BeTrue();
        return paired.Value;
    }

    public async Task<Device> InStateAsync(DeviceState state) {
        var device = await CreateAsync();
        if (state is DeviceState.Active or DeviceState.Blocked) device = (await PairAsync(device.Id)).Device;
        if (state == DeviceState.Blocked) device = (await Devices.BlockAsync(device.Id, Ct)).Value;
        if (state == DeviceState.Retired) device = (await Devices.RetireAsync(device.Id, Ct)).Value;
        device.State.Should().Be(state);
        return device;
    }

    public async Task<bool> SignsInAsync(string deviceId, string token) {
        return await Credentials.VerifyTokenAsync(deviceId, token, Ct) is { IsBlocked: false };
    }

    public async Task<int?> GenerationAsync(string deviceId, string token) {
        return (await Credentials.VerifyTokenAsync(deviceId, token, Ct))?.Device.Generation;
    }

    public async Task<bool> SignsInWithKeyAsync(string deviceId, byte[] key) {
        var nonce = HmacChallengeVerifier.CreateNonce();
        return await Services.GetRequiredService<HmacChallengeVerifier>()
            .VerifyAsync(deviceId, nonce, HmacChallengeVerifier.ComputeResponse(key, nonce), Ct) is not null;
    }

    public ValueTask DisposeAsync() {
        return _scope.DisposeAsync();
    }
}

/// <summary>The contract in memory.</summary>
public sealed class InMemoryDeviceTests : DeviceContractTests, IAsyncDisposable {
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddSingleton<TimeProvider>(DeviceClock.Create())
        .AddSingleton<ITenantResolver, NoTenantResolver>()
        .AddElarionTenantScoping()
        .AddElarionInMemoryDevices(static options => options.AllowDeviceKeys = true)
        .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    protected override Task<IServiceProvider> ServicesAsync() {
        return Task.FromResult<IServiceProvider>(_services);
    }

    public ValueTask DisposeAsync() {
        return _services.DisposeAsync();
    }
}

/// <summary>The contract on PostgreSQL, in a host without EF Core.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeviceTests(PostgreSqlDevicesFixture fixture)
    : DeviceContractTests, IClassFixture<PostgreSqlDevicesFixture> {
    protected override async Task<IServiceProvider> ServicesAsync() {
        return (await fixture.GetHostAsync(StoreHost.Sql)).Services;
    }
}

/// <summary>The contract on PostgreSQL, in a host with an EF Core context on the session.</summary>
[Trait("Category", "Integration")]
public sealed class EntityFrameworkCoreHostDeviceTests(PostgreSqlDevicesFixture fixture)
    : DeviceContractTests, IClassFixture<PostgreSqlDevicesFixture> {
    protected override async Task<IServiceProvider> ServicesAsync() {
        return (await fixture.GetHostAsync(StoreHost.EntityFrameworkCore)).Services;
    }
}
