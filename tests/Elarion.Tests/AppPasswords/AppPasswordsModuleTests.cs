using System.Collections.Concurrent;
using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Stores;
using Elarion.AppPasswords;
using Elarion.AppPasswords.Operations;
using Elarion.Tests.Authorization;
using Elarion.Tests.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Unit = Elarion.Abstractions.Results.Unit;
using AccountSets = Elarion.AppPasswords.Operations.ElarionPermissionSets.AppPasswords;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// The module AppPasswords (spec 0168) through the generated pipelines, so that the permission and the audit record are those of a
/// host. The application beside it declares the module Mail, with a permission set and a role.
/// </summary>
public sealed class AppPasswordsModuleTests : IAsyncDisposable {
    private const string Read = "mail.read";
    private const string Draft = "mail.draft";
    private const string Send = "mail.send";
    private const string Everybody = "profile.read";

    private static readonly string[] Declared = [Read, Draft, Send, Everybody];

    private readonly ServiceProvider _services;
    private readonly RecordingTrail _trail = new();
    private FakeCurrentUser _user;
    private StoreScope _store = StoreScope.Only;

    public AppPasswordsModuleTests() {
        _user = Caller(Declared);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionAppPasswords();
        services.AddElarionInMemoryAppPasswordStore();
        AppPasswordsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddSingleton(new PermissionCatalogModule {
            Module = "Mail",
            Permissions = [.. Declared.Select(static name => new PermissionCatalogEntry {
                Permission = name, Resource = name.Split('.')[0], Verb = name.Split('.')[1]
            })],
            Roles = ["auditor"],
            PermissionSets = [
                new PermissionSetEntry {
                    Id = "mail:drafts", Module = "Mail", Name = "drafts", Label = "Write drafts", Description = "Read mails and draft answers.",
                    Permissions = [Draft, Read]
                }
            ]
        });
        services.AddElarionAuthorization(static options => options
            .Grant("writer", Read, Draft).GrantToAuthenticated(Everybody).Grant("manager", AccountSets.Operate).GrantAll("admin"));
        services.AddElarionAuditing();
        services.AddSingleton<IAuditTrail>(_trail);
        services.AddScoped<ICurrentUser>(provider => new FakeCurrentUser {
            UserId = _user.UserId, IsAuthenticated = _user.IsAuthenticated, Roles = _user.Roles, Claims = _user.Claims,
            Grants = provider.GetRequiredService<IPermissionGrants>()
        });
        services.AddSingleton<IScopeStore>(new ScopeStore(() => _store));
        _services = services.BuildServiceProvider();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() {
        return _services.DisposeAsync();
    }

    [Fact]
    public void Spec0168_FR001_FR002_FR003_TheModule_HasAPermissionPerOperation_TwoSets_AndNothingForAnAgent() {
        var module = _services.GetRequiredService<IPermissionCatalog>().Modules.Single(static module => module.Module == "AppPasswords");

        string[] reading = ["serviceAccounts.get", "serviceAccounts.list", "serviceAccounts.permissions.list"];
        string[] all = [
            .. reading, "serviceAccounts.create", "serviceAccounts.update", "serviceAccounts.disable", "serviceAccounts.enable",
            "serviceAccounts.delete"
        ];
        module.Permissions.Select(static entry => entry.Permission).Should().BeEquivalentTo(all);
        AccountSets.Read.Should().Be("appPasswords:read");
        module.PermissionSets.Single(static set => set.Id == AccountSets.Read).Permissions.Should().BeEquivalentTo(reading);
        module.PermissionSets.Single(static set => set.Id == AccountSets.Operate).Permissions.Should().BeEquivalentTo(all);

        var handlers = typeof(AppPasswordsModule).Assembly.GetTypes()
            .Where(static type => type.GetCustomAttribute<OperationAttribute>() is not null).ToArray();
        handlers.Should().HaveCount(all.Length);
        foreach (var handler in handlers) {
            var operation = handler.GetCustomAttribute<OperationAttribute>()!;
            operation.Transports.Should().Be(OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp);
            var audited = handler.GetCustomAttribute<AuditableAttribute>();
            if (reading.Contains(operation.Name)) audited.Should().BeNull();
            else audited.Should().BeEquivalentTo(new { Resource = "serviceAccounts", RequiresTrail = false });
        }
    }

    [Fact]
    public async Task Spec0168_FR008_AnAccountForAnAgent_IsMade_AndRefusesAppPasswords() {
        var made = await OkAsync<CreateServiceAccount, ServiceAccountView>(New("Complaints agent", [Read, Draft]));

        made.Account.Should().BeEquivalentTo(new { Name = "Complaints agent", AllowsAppPasswords = false, DisabledAt = (DateTimeOffset?)null });
        made.Permissions.Should().Equal(Read, Draft);
        made.Version.Should().Be(1);
        (await ErrorAsync<CreateServiceAccount, ServiceAccountView>(New("complaints AGENT"))).Should().Be(ServiceAccountErrorCodes.NameTaken);
        (await ErrorAsync<CreateServiceAccount, ServiceAccountView>(New(" "))).Should().Be(ServiceAccountOperationErrors.InvalidRequest);
        (await ErrorAsync<GetServiceAccount, ServiceAccountView>(new GetServiceAccount { Id = Guid.CreateVersion7() }))
            .Should().Be(ServiceAccountErrorCodes.NotFound);
    }

    [Fact]
    public async Task Spec0168_FR005_TheList_IsFilteredByNameByDisabledAndByAppPasswords() {
        var agent = await OkAsync<CreateServiceAccount, ServiceAccountView>(New("Complaints agent"));
        await OkAsync<CreateServiceAccount, ServiceAccountView>(New("build") with { AllowsAppPasswords = true });
        await OkAsync<DisableServiceAccount, ServiceAccountView>(new DisableServiceAccount { Id = agent.Account.Id });

        (await NamesAsync(new ListServiceAccounts())).Should().Equal("build", "Complaints agent");
        (await NamesAsync(new ListServiceAccounts { Name = " AGENT" })).Should().Equal("Complaints agent");
        (await NamesAsync(new ListServiceAccounts { IsDisabled = false })).Should().Equal("build");
        (await NamesAsync(new ListServiceAccounts { IsDisabled = true })).Should().Equal("Complaints agent");
        (await NamesAsync(new ListServiceAccounts { AllowsAppPasswords = true })).Should().Equal("build");
        (await NamesAsync(new ListServiceAccounts { AllowsAppPasswords = true, IsDisabled = true })).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0168_FR009_SC002_ForEveryPermission_WhoHoldsAllOthers_CannotGiveIt() {
        var all = _services.GetRequiredService<IPermissionCatalog>().Permissions;
        var account = await OkAsync<CreateServiceAccount, ServiceAccountView>(New("target"));

        foreach (var permission in all.Where(static name => name != Everybody && !name.StartsWith("serviceAccounts.", StringComparison.Ordinal))) {
            _user = Caller([.. all.Where(name => name != permission)]);

            var create = await CallAsync<CreateServiceAccount, ServiceAccountView>(New("sneaky", [permission]));
            create.Error.Kind.Should().Be(ErrorKind.Forbidden);
            create.Error.Code.Should().Be(ServiceAccountOperationErrors.RightNotHeld);
            create.Error.Message.Should().Contain($"'{permission}'");
            (await ErrorAsync<UpdateServiceAccount, ServiceAccountView>(Change(account) with { Name = "renamed", Permissions = [permission] }))
                .Should().Be(ServiceAccountOperationErrors.RightNotHeld);
        }

        // Nothing of a refused call is stored.
        (await NamesAsync(new ListServiceAccounts())).Should().Equal("target");
        (await GetAsync(account.Account.Id)).Permissions.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0168_FR009_APermission_CountsAsHeld_FromAClaim_FromARole_AndAsEverybodys() {
        _user = Caller([Send], "writer");

        var made = await OkAsync<CreateServiceAccount, ServiceAccountView>(New("agent", [Send, Read, Everybody]));

        made.Permissions.Should().Equal(Send, Read, Everybody);
    }

    [Fact]
    public async Task Spec0168_FR009_ATokenThatAdmitsLess_GivesNoMoreThanItAdmits_AndNoRole() {
        _user = Caller([Send, Read], "writer");
        _user = new FakeCurrentUser {
            IsAuthenticated = true, Roles = _user.Roles,
            Claims = [
                .. _user.Claims, (PermissionCeiling.ClaimType, AccountSets.Operate), (PermissionCeiling.ClaimType, Read)
            ]
        };

        (await OkAsync<CreateServiceAccount, ServiceAccountView>(New("reader", [Read]))).Permissions.Should().Equal(Read);
        (await ErrorAsync<CreateServiceAccount, ServiceAccountView>(New("sender", [Send]))).Should().Be(ServiceAccountOperationErrors.RightNotHeld);
        // The role would give the permission to write drafts, which the token does not admit.
        (await ErrorAsync<CreateServiceAccount, ServiceAccountView>(New("writer", roles: ["writer"])))
            .Should().Be(ServiceAccountOperationErrors.RightNotHeld);
    }

    [Fact]
    public async Task Spec0168_FR009_ARole_IsGivenOnlyByWhoHasIt() {
        var refused = await CallAsync<CreateServiceAccount, ServiceAccountView>(New("agent", [Read], ["auditor"]));
        refused.Error.Code.Should().Be(ServiceAccountOperationErrors.RightNotHeld);
        refused.Error.Message.Should().Contain("'auditor'").And.NotContain(Read);

        _user = Caller([Read], "auditor");
        (await OkAsync<CreateServiceAccount, ServiceAccountView>(New("agent", [Read], ["auditor"]))).Roles.Should().Equal("auditor");
    }

    [Fact]
    public async Task Spec0168_FR009_WhatTheAccountHasAlready_Stays_CanBeTakenAway_AndDoesNotComeBack() {
        var account = await OkAsync<CreateServiceAccount, ServiceAccountView>(New("sender", [Send, Read]));
        _user = Caller([Read]);

        var renamed = await OkAsync<UpdateServiceAccount, ServiceAccountView>(Change(account) with { Name = "mailer" });
        renamed.Permissions.Should().Equal(Send, Read);
        var taken = await OkAsync<UpdateServiceAccount, ServiceAccountView>(Change(renamed) with { Permissions = [Read] });
        taken.Permissions.Should().Equal(Read);
        (await ErrorAsync<UpdateServiceAccount, ServiceAccountView>(Change(taken) with { Permissions = [Read, Send] }))
            .Should().Be(ServiceAccountOperationErrors.RightNotHeld);
    }

    [Fact]
    public async Task Spec0168_FR010_FR011_AnUnknownPermission_AndASet_AreRefused_AndAnOldOneStaysUntilItIsTaken() {
        (await ErrorAsync<CreateServiceAccount, ServiceAccountView>(New("agent", ["mail.fax"])))
            .Should().Be(ServiceAccountOperationErrors.UnknownPermission);
        (await ErrorAsync<CreateServiceAccount, ServiceAccountView>(New("agent", ["mail:drafts"])))
            .Should().Be(ServiceAccountOperationErrors.UnknownPermission);

        await using var scope = _services.CreateAsyncScope();
        var stored = (await scope.ServiceProvider.GetRequiredService<IServiceAccounts>()
            .CreateAsync(new ServiceAccountDetails { Name = "old", Permissions = ["mail.fax"] }, Ct)).Value;

        var old = await GetAsync(stored.Id);
        old.Rights.Single(static right => right.Permission == "mail.fax").Should().BeEquivalentTo(
            new { IsGiven = true, IsDeclared = false, IsOfEverybody = false, Roles = Array.Empty<string>() });
        var renamed = await OkAsync<UpdateServiceAccount, ServiceAccountView>(Change(old) with { Name = "older" });
        renamed.Permissions.Should().Equal("mail.fax");
        (await OkAsync<UpdateServiceAccount, ServiceAccountView>(Change(renamed) with { Permissions = [] })).Permissions.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0168_FR008_TwoAtOnce_TheSecondIsRefused_AndTheRightDoesNotComeBack() {
        var account = await OkAsync<CreateServiceAccount, ServiceAccountView>(New("sender", [Send, Read]));

        await OkAsync<UpdateServiceAccount, ServiceAccountView>(Change(account) with { Permissions = [Read] });
        (await ErrorAsync<UpdateServiceAccount, ServiceAccountView>(Change(account) with { Description = "Sends mails" }))
            .Should().Be(ServiceAccountErrorCodes.Changed);

        (await GetAsync(account.Account.Id)).Permissions.Should().Equal(Read);
        // Disabling is a change as well, and doing it twice is one.
        await OkAsync<DisableServiceAccount, ServiceAccountView>(new DisableServiceAccount { Id = account.Account.Id });
        (await OkAsync<DisableServiceAccount, ServiceAccountView>(new DisableServiceAccount { Id = account.Account.Id })).Version.Should().Be(3);
        (await OkAsync<EnableServiceAccount, ServiceAccountView>(new EnableServiceAccount { Id = account.Account.Id })).Version.Should().Be(4);
    }

    [Fact]
    public async Task Spec0168_FR006_SC003_AnAccount_SaysWhatItMayDo_AndWhy() {
        _user = Caller([Send], "writer", "admin");
        var account = await OkAsync<CreateServiceAccount, ServiceAccountView>(New("agent", [Send, Read], ["writer"]));

        account.Rights.Select(static right => (right.Permission, right.IsGiven, string.Join(",", right.Roles), right.IsOfEverybody))
            .Should().Equal((Draft, false, "writer", false), (Read, true, "writer", false), (Send, true, "", false), (Everybody, false, "", true));

        var admin = await OkAsync<CreateServiceAccount, ServiceAccountView>(New("all", roles: ["admin"]));
        admin.Rights.Select(static right => right.Permission).Should().Equal(_services.GetRequiredService<IPermissionCatalog>().Permissions);
        admin.Rights.Should().OnlyContain(static right => right.Roles.Contains("admin"));
    }

    [Fact]
    public async Task Spec0168_FR007_TheOffer_SaysWhatTheCallerMayGive() {
        _user = Caller([Read], "writer");

        var offer = await OkAsync<ListServiceAccountPermissions, ServiceAccountPermissionList>(new ListServiceAccountPermissions());

        var mail = offer.Modules.Single(static module => module.Module == "Mail");
        mail.Sets.Single().Should().BeEquivalentTo(new { Id = "mail:drafts", Label = "Write drafts", Permissions = new[] { Draft, Read }, CanGive = true });
        mail.Permissions.Select(static entry => (entry.Permission, entry.CanGive, entry.IsOfEverybody)).Should().BeEquivalentTo(
            [(Read, true, false), (Draft, true, false), (Send, false, false), (Everybody, true, true)]);
        mail.Permissions.Single(static entry => entry.Permission == Draft).Roles.Should().Equal("admin", "writer");
        offer.Roles.Select(static role => (role.Role, role.CanGive))
            .Should().Equal(("admin", false), ("auditor", false), ("manager", true), ("writer", true));
    }

    [Fact]
    public async Task Spec0168_FR006_ADeletion_TakesTheAppPasswords_ThatTheAccountCounted() {
        var account = await OkAsync<CreateServiceAccount, ServiceAccountView>(New("build") with { AllowsAppPasswords = true });
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAppPasswords>().CreateAsync(
            AppPasswordOwner.ServiceAccount(account.Account.Id), "CI", AppPasswordScope.Dav, cancellationToken: Ct);

        (await GetAsync(account.Account.Id)).AppPasswords.Should().Be(1);
        (await CallAsync<DeleteServiceAccount, Unit>(new DeleteServiceAccount { Id = account.Account.Id })).IsSuccess.Should().BeTrue();

        (await NamesAsync(new ListServiceAccounts())).Should().BeEmpty();
        (await ErrorAsync<DeleteServiceAccount, Unit>(new DeleteServiceAccount { Id = account.Account.Id }))
            .Should().Be(ServiceAccountErrorCodes.NotFound);
    }

    [Fact]
    public async Task Spec0168_FR012_EachChange_IsRecorded_WithTheRightsBeforeAndAfter() {
        var account = await OkAsync<CreateServiceAccount, ServiceAccountView>(New("agent", [Read, Draft]));
        var changed = await OkAsync<UpdateServiceAccount, ServiceAccountView>(Change(account) with { Permissions = [Read, Send] });
        await OkAsync<DisableServiceAccount, ServiceAccountView>(new DisableServiceAccount { Id = account.Account.Id });
        await CallAsync<DeleteServiceAccount, Unit>(new DeleteServiceAccount { Id = changed.Account.Id });

        var records = _trail.Records.ToArray();
        records.Select(static record => record.Action).Should().Equal(
            "serviceAccounts.create", "serviceAccounts.update", "serviceAccounts.disable", "serviceAccounts.delete");
        records.Should().OnlyContain(record => record.ResourceId == account.Account.Id.ToString() && record.ResourceType == "serviceAccounts");
        Rights(records[0]).Should().Be((null, "mail.draft, mail.read"));
        Rights(records[1]).Should().Be(("mail.draft, mail.read", "mail.read, mail.send"));
        records[1].Changes.Should().ContainSingle("nothing else changed");
        Rights(records[3]).Should().Be(("mail.read, mail.send", null));

        static (string?, string?) Rights(AuditRecord record) {
            var change = record.Changes.Single(static change => change.Property == "permissions");
            return (change.OldValue, change.NewValue);
        }
    }

    [Fact]
    public async Task Spec0168_FR016_OutsideTheApplicationsOwnStore_EveryOperationIsRefused() {
        foreach (var store in new[] { StoreScope.None, StoreScope.Of("acme") }) {
            _store = store;
            await using var scope = _services.CreateAsyncScope();
            (await OperationsInNoStore.RefusedAsync(scope.ServiceProvider, typeof(AppPasswordsModule),
                ServiceAccountOperationErrors.OwnStoreRequired, Ct)).Should().Equal(OperationsInNoStore.Of(typeof(AppPasswordsModule)));
        }

        _store = StoreScope.Own;
        (await OkAsync<CreateServiceAccount, ServiceAccountView>(New("agent", [Read]))).Permissions.Should().Equal(Read);
    }

    private static CreateServiceAccount New(string name, string[]? permissions = null, string[]? roles = null) {
        return new CreateServiceAccount { Name = name, Permissions = permissions ?? [], Roles = roles ?? [], AllowsAppPasswords = false };
    }

    private static UpdateServiceAccount Change(ServiceAccountView account) {
        return new UpdateServiceAccount {
            Id = account.Account.Id, Version = account.Version, Name = account.Account.Name, Description = account.Account.Description,
            Permissions = account.Permissions, Roles = account.Roles, AllowsAppPasswords = account.Account.AllowsAppPasswords
        };
    }

    // Everybody here may use the module; what they may give is what a test names.
    private static FakeCurrentUser Caller(IEnumerable<string> permissions, params string[] roles) {
        return new FakeCurrentUser {
            IsAuthenticated = true, Roles = ["manager", .. roles],
            Claims = [.. permissions.Select(static name => (AuthorizationOptions.DefaultPermissionClaimType, name))]
        };
    }

    private Task<ServiceAccountView> GetAsync(Guid id) {
        return OkAsync<GetServiceAccount, ServiceAccountView>(new GetServiceAccount { Id = id });
    }

    private async Task<string[]> NamesAsync(ListServiceAccounts query) {
        return [.. (await OkAsync<ListServiceAccounts, ServiceAccountList>(query)).Accounts.Select(static account => account.Name)];
    }

    private async Task<TResponse> OkAsync<TRequest, TResponse>(TRequest request) {
        var result = await CallAsync<TRequest, TResponse>(request);
        result.IsSuccess.Should().BeTrue(result.IsSuccess ? "" : result.Error.Message);
        return result.Value;
    }

    private async Task<string> ErrorAsync<TRequest, TResponse>(TRequest request) {
        var result = await CallAsync<TRequest, TResponse>(request);
        result.IsSuccess.Should().BeFalse();
        return result.Error.Code;
    }

    private async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(TRequest request) {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IHandler<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
    }

    private sealed class ScopeStore(Func<StoreScope> current) : IScopeStore {
        public StoreScope Current => current();
    }

    private sealed class RecordingTrail : IAuditTrail {
        public ConcurrentQueue<AuditRecord> Records { get; } = [];

        public ValueTask<AuditRecordDurability> RecordAsync(Func<AuditRecord> buildRecord, CancellationToken cancellationToken) {
            Records.Enqueue(buildRecord());
            return ValueTask.FromResult(AuditRecordDurability.Durable);
        }

        public ValueTask RecordDetachedAsync(AuditRecord record, CancellationToken cancellationToken) {
            Records.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }
}
