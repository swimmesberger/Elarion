using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Mail;
using Elarion.Mail.Operations;
using Elarion.MultiTenancy;
using Elarion.Sql;
using Elarion.Tests.Authorization;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using MailSets = Elarion.Mail.ElarionPermissionSets.Mail;

namespace Elarion.Tests.Mail;

[Trait("Category", "Integration")]
public sealed class PostgreSqlMailOperationTests(MailFixture fixture) : MailOperationScenarios, IClassFixture<MailFixture> {
    [Fact]
    public async Task Spec0158_FR051_WhoeverComesWhileTheFilesOfTheFirstAreDeleted_GetsTheMailThatExists() {
        var ct = TestContext.Current.CancellationToken;
        await using var test = await StartAsync(new MailTestSetup());
        test.Service.Next(Fault.Error(422, "validation_error"));
        var first = await test.SendAsync();
        await test.RunAsync();

        await using var winner = test.Host.CreateScope();
        await using var work = await winner.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct);
        await winner.Session.ExecuteAsync($"LOCK TABLE elarion_mail_attachments IN ACCESS EXCLUSIVE MODE", ct);
        // It saw that nobody sent the mail again, and now wants to read the files.
        var second = test.InScopeAsync(services => services.GetRequiredService<MailRepairs>().SendAgainAsync(first, ct).AsTask());
        while (await test.CountAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") == 0)
            await Task.Delay(20, ct);
        var again = (await winner.Get<MailRepairs>().SendAgainAsync(first, ct)).Value;
        await work.CommitAsync(ct);

        var other = await second;
        Assert.True(other.IsSuccess, other.IsSuccess ? null : other.Error.Code);
        Assert.Equal((again.Id, EnqueuedMailOutcome.AlreadyEnqueued), (other.Value.Id, other.Value.Outcome));
    }

    private protected override async Task<MailTestHost> StartAsync(MailTestSetup setup) {
        var plan = MailTestHost.Plan(setup);
        var host = await fixture.CreateHostAsync(StoreHost.Sql, plan.Configure);
        return new MailTestHost(StoreHostView.Of(host), host, plan.Clock, plan.Service, plan.Log);
    }
}

public sealed class SqliteMailOperationTests(MailSqliteFixture fixture) : MailOperationScenarios, IClassFixture<MailSqliteFixture> {
    private protected override async Task<MailTestHost> StartAsync(MailTestSetup setup) {
        var plan = MailTestHost.Plan(setup);
        var host = await fixture.CreateHostAsync(StoreHost.Sql, plan.Configure);
        return new MailTestHost(StoreHostView.Of(host), host, plan.Clock, plan.Service, plan.Log);
    }
}

/// <summary>
/// The operations of the module Mail (spec 0158, FR-048 to FR-053), each through its pipeline, so the permission and the audit record are
/// those of a host.
/// </summary>
public abstract class MailOperationScenarios {
    private const string Operator = "operator";
    private const string Viewer = "viewer";

    /// <summary>Operates the mails of every tenant, from none.</summary>
    private const string Application = "application";

    private readonly RecordingAuditTrail _trail = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected abstract Task<MailTestHost> StartAsync(MailTestSetup setup);

    [Fact]
    public async Task Spec0158_FR048_TheFailedMailsOfANight_AreListedWithWhoWhenAndWhy_APageAtATime() {
        await using var test = await ComposeAsync();
        List<Guid> failed = [];
        for (var number = 0; number < 3; number++) {
            test.Service.Next(Fault.Error(422, "validation_error"));
            failed.Add(await test.SendAsync(MailTestHost.Invoice($"{number}")));
            await test.RunAsync();
            test.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        var sent = await test.SendAsync(MailTestHost.Invoice("9") with { To = "Grace@Example.com" });
        await test.RunAsync();

        var first = await OkAsync<ListMails, MailPage>(test, new ListMails { Filter = new MailFilter { State = MailState.Failed }, Size = 2 });
        var second = await OkAsync<ListMails, MailPage>(test,
            new ListMails { Filter = new MailFilter { State = MailState.Failed }, Size = 2, After = first.EndCursor });
        Assert.Equal(Enumerable.Reverse(failed), first.Items.Concat(second.Items).Select(static mail => mail.Id));
        Assert.Equal((true, false, true), (first.HasNext, second.HasNext, second.HasPrevious));
        var mail = first.Items[0];
        Assert.Equal(("ada@example.com", "Invoice 2", "validation_error"), (mail.Recipient, mail.Subject, mail.FailureCode));
        Assert.NotNull(mail.EndedAt);
        Assert.Null(mail.Wait);

        Assert.Equal([sent], await IdsAsync(test, new MailFilter { Recipient = "grace@example.com" }));
        Assert.Equal([failed[1]], await IdsAsync(test, new MailFilter {
            State = MailState.Failed, CreatedFrom = first.Items[1].CreatedAt, CreatedBefore = first.Items[0].CreatedAt
        }));
        Assert.Equal(MailOperationErrors.MalformedCursor, (await CallAsync<ListMails, MailPage>(test, new ListMails { After = "nothing" })).Error.Code);
    }

    [Fact]
    public async Task Spec0158_FR025_AMailThatWaits_SaysForWhat() {
        await using var test = await ComposeAsync();
        test.Service.AcceptedKey = "another";
        var waiting = await test.SendAsync();
        var behind = await test.SendAsync(MailTestHost.Invoice("18"));
        var later = await test.SendAsync(MailTestHost.Invoice("19"), new MailSendOptions { DueAt = test.Now.AddDays(1) });
        await test.RunAsync();

        var mails = (await OkAsync<ListMails, MailPage>(test, new ListMails())).Items.ToDictionary(static mail => mail.Id);
        // All of the account wait for the same moment, whichever mail found out.
        Assert.True(mails[waiting].Wait!.OfAccount);
        Assert.True(mails[behind].Wait!.OfAccount);
        Assert.Equal(test.Now + TimeSpan.FromMinutes(5), mails[behind].Wait!.Until);
        Assert.Contains("API key", mails[waiting].Wait!.Reason);
        Assert.Equal(test.Now.AddDays(1), mails[later].Wait!.Until);
        Assert.DoesNotContain(MailServiceStandIn.ApiKey, JsonOf(test, mails[waiting]));
    }

    [Fact]
    public async Task Spec0158_FR045_AConfidentialMail_IsShownWithoutWhatItSays() {
        await using var test = await ComposeAsync();
        var id = await test.SendAsync(MailTestHost.ResetLink());

        var details = await OkAsync<GetMail, MailDetails>(test, new GetMail { Id = id }, Viewer);

        Assert.True(details.Mail.Confidential);
        Assert.Equal("ada@example.com", details.Mail.Recipient);
        var json = JsonOf(test, details);
        Assert.DoesNotContain("s3cr3t", json);
        Assert.DoesNotContain("password", json);
    }

    [Fact]
    public async Task Spec0158_FR050_AFailedMail_IsSentAgain_WithItsContent_AndNamesTheFirst() {
        await using var test = await ComposeAsync();
        test.Service.Next(Fault.Error(422, "validation_error"));
        var first = await test.SendAsync(options: new MailSendOptions { OnceKey = "invoice/17" });
        await test.RunAsync();
        Assert.True((await OkAsync<GetMail, MailDetails>(test, new GetMail { Id = first })).CanBeSentAgain);

        var again = await OkAsync<SendMailAgain, MailSentAgain>(test, new SendMailAgain { Id = first });
        await test.RunAsync();

        Assert.Equal(EnqueuedMailOutcome.Added, again.Outcome);
        Assert.NotEqual(first, again.Id);
        var sent = Assert.Single(test.Service.Taken).Value;
        Assert.Equal((again.Id.ToString("D"), "Invoice 17"), (sent.Key, sent.Text("subject")));
        Assert.Equal("invoice-17.pdf", sent.Json.GetProperty("attachments")[0].GetProperty("filename").GetString());
        Assert.NotEmpty(sent.Json.GetProperty("attachments")[0].GetProperty("content").GetString()!);
        var second = await OkAsync<GetMail, MailDetails>(test, new GetMail { Id = again.Id });
        Assert.Equal((first, "invoice/17", MailState.Accepted), (second.AgainOf, second.OnceKey, second.Mail.State));
        var old = await OkAsync<GetMail, MailDetails>(test, new GetMail { Id = first });
        Assert.Equal((again.Id, false), (old.SentAgainAs, old.CanBeSentAgain));
        Assert.True(Assert.Single(old.Files).IsDeleted);
        // The application's own command answers the mail that went out.
        Assert.Equal(again.Id, (await test.EnqueueAsync(MailTestHost.Invoice(), new MailSendOptions { OnceKey = "invoice/17" })).Value.Id);
        // Who did it, to which mail, and what came of it.
        var record = Assert.Single(_trail.Records, static record => record.Action == MailModule.SendAgain);
        Assert.Equal(first.ToString(), record.ResourceId);
        Assert.Contains(again.Id.ToString(), record.Details!.Values);
    }

    [Fact]
    public async Task Spec0158_FR051_TwoWhoSendTheSameMailAgain_SendOne_AndBothSeeIt() {
        await using var test = await ComposeAsync();
        test.Service.Next(Fault.Error(422, "validation_error"));
        var first = await test.SendAsync();
        await test.RunAsync();

        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => OkAsync<SendMailAgain, MailSentAgain>(test, new SendMailAgain { Id = first })));
        var third = await OkAsync<SendMailAgain, MailSentAgain>(test, new SendMailAgain { Id = first });
        await test.RunAsync();

        Assert.Equal([EnqueuedMailOutcome.Added, EnqueuedMailOutcome.AlreadyEnqueued], both.Select(static mail => mail.Outcome).Order());
        Assert.Single(both.Select(static mail => mail.Id).Append(third.Id).Distinct());
        Assert.Single(test.Service.Taken);
    }

    [Fact]
    public async Task Spec0158_FR051_AMailTheApplicationEnqueuedAgain_IsNotSentAThirdTime() {
        await using var test = await ComposeAsync();
        var options = new MailSendOptions { OnceKey = "invoice/17" };
        test.Service.Next(Fault.Error(422, "validation_error"));
        var first = await test.SendAsync(options: options);
        await test.RunAsync();
        var corrected = await test.SendAsync(MailTestHost.Invoice() with { To = "ada@example.org" }, options);

        var again = await OkAsync<SendMailAgain, MailSentAgain>(test, new SendMailAgain { Id = first });

        Assert.Equal((corrected, EnqueuedMailOutcome.AlreadyEnqueued), (again.Id, again.Outcome));
    }

    [Fact]
    public async Task Spec0158_FR052_AMailTheRelaySentInTheMeantime_IsNotSentAgain() {
        await using var test = await ComposeAsync(isRelay: true);
        var id = await test.SendAsync();
        await test.RunAsync();
        var atRelay = Assert.Single(test.Service.Taken).Key;
        test.Service.Fails(atRelay, "failed", "smtp_550");
        await test.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(MailState.Failed, await test.StateAsync(id));

        test.Service.SentAgainAs[atRelay] = "relay-2";
        Assert.Equal(MailOperationErrors.SentMeanwhile, await RefusedAsync(test, id));
        test.Service.SentAgainAs.Clear();
        test.Service.Status[atRelay] = "providerAccepted";
        Assert.Equal(MailOperationErrors.SentMeanwhile, await RefusedAsync(test, id));
        test.Service.Next(Fault.NotReached);
        Assert.Equal(MailOperationErrors.ReceiptUnknown, await RefusedAsync(test, id));
        test.Service.Fails(atRelay, "failed", "smtp_550");
        Assert.Equal(EnqueuedMailOutcome.Added, (await OkAsync<SendMailAgain, MailSentAgain>(test, new SendMailAgain { Id = id })).Outcome);
    }

    [Fact]
    public async Task Spec0158_FR052_FR053_AnUncertainMail_IsSentAgainOnlyAfterAPersonSettledIt() {
        await using var test = await ComposeAsync();
        test.Service.Always = Fault.AnswerLost;
        var lost = await test.SendAsync();
        var arrived = await test.SendAsync(MailTestHost.Invoice("18"));
        await test.PassAsync(TimeSpan.FromDays(2), TimeSpan.FromHours(4));
        test.Service.Always = null;
        Assert.Equal(MailState.Uncertain, await test.StateAsync(lost));
        Assert.Equal(MailErrorCodes.Uncertain, await RefusedAsync(test, lost));
        var told = test.Undelivered.Count;

        Assert.Equal(MailState.Sent, (await OkAsync<SettleMail, SettledMail>(test, new SettleMail { Id = arrived, WasSent = true })).State);
        Assert.Equal(MailOperationErrors.NotUndelivered, await RefusedAsync(test, arrived));
        Assert.Null(Assert.Single(await test.FilesAsync(arrived)).Content);

        Assert.Equal(MailState.Failed, (await OkAsync<SettleMail, SettledMail>(test, new SettleMail { Id = lost, WasSent = false })).State);
        Assert.Equal(MailErrorCodes.SettledAsNotSent, (await test.InfoAsync(lost)).FailureCode);
        Assert.Equal(MailOperationErrors.NotUncertain,
            (await CallAsync<SettleMail, SettledMail>(test, new SettleMail { Id = lost, WasSent = true })).Error.Code);
        Assert.Equal(EnqueuedMailOutcome.Added, (await OkAsync<SendMailAgain, MailSentAgain>(test, new SendMailAgain { Id = lost })).Outcome);
        // What a person says is no news for the application.
        Assert.Equal(told, test.Undelivered.Count);
    }

    [Fact]
    public async Task Spec0158_FR052_AMailWithoutItsContent_AndOneThatWaits_AreRefused() {
        await using var test = await ComposeAsync();
        test.Service.Next(Fault.Error(422, "validation_error"));
        var confidential = await test.SendAsync(MailTestHost.ResetLink());
        await test.RunAsync();
        var waiting = await test.SendAsync(options: new MailSendOptions { DueAt = test.Now.AddHours(1) });

        Assert.Equal(MailErrorCodes.ContentGone, await RefusedAsync(test, confidential));
        Assert.False((await OkAsync<GetMail, MailDetails>(test, new GetMail { Id = confidential })).CanBeSentAgain);
        Assert.Equal(MailOperationErrors.NotUndelivered, await RefusedAsync(test, waiting));
        Assert.Equal(MailOperationErrors.NotFound, await RefusedAsync(test, Guid.CreateVersion7()));
    }

    [Fact]
    public async Task Spec0158_FR048_AMailThatWaits_IsCancelled_AndOneThatWasSentIsNot() {
        await using var test = await ComposeAsync();
        var sent = await test.SendAsync();
        await test.RunAsync();
        var waiting = await test.SendAsync(options: new MailSendOptions { DueAt = test.Now.AddHours(1) });

        var cancelled = await OkAsync<CancelMail, CancelledMail>(test, new CancelMail { Id = waiting });
        var kept = await OkAsync<CancelMail, CancelledMail>(test, new CancelMail { Id = sent });

        Assert.Equal((true, MailState.Cancelled), (cancelled.WasCancelled, cancelled.State));
        Assert.Equal((false, MailState.Accepted), (kept.WasCancelled, kept.State));
        Assert.Equal(MailOperationErrors.NotFound,
            (await CallAsync<CancelMail, CancelledMail>(test, new CancelMail { Id = Guid.CreateVersion7() })).Error.Code);
    }

    [Fact]
    public async Task Spec0158_FR048_FR049_WhoMayOnlyLook_ChangesNothing_AndWhoHasNoGrantSeesNothing() {
        await using var test = await ComposeAsync();
        var id = await test.SendAsync(options: new MailSendOptions { DueAt = test.Now.AddHours(1) });

        Assert.Equal(ErrorKind.Forbidden, (await CallAsync<CancelMail, CancelledMail>(test, new CancelMail { Id = id }, Viewer)).Error.Kind);
        Assert.Equal(ErrorKind.Forbidden, (await CallAsync<ListMails, MailPage>(test, new ListMails(), "clerk")).Error.Kind);
        Assert.Single((await OkAsync<ListMails, MailPage>(test, new ListMails(), Viewer)).Items);
        Assert.Equal(MailState.Waiting, await test.StateAsync(id));
    }

    [Fact]
    public async Task Spec0158_FR049_ACallerInATenant_ReachesThatTenantsMailsOnly_AndOneInNoneSendsFromTheTenantsAccount() {
        await using var test = await ComposeAsync(services: MailTenantAccounts.Add);
        test.Service.Always = Fault.Error(422, "validation_error");
        var acme = await EnqueueInAsync(test, "acme");
        var globex = await EnqueueInAsync(test, "globex");
        await test.RunAsync();
        test.Service.Always = null;

        Assert.Equal([acme], (await OkAsync<ListMails, MailPage>(test, new ListMails(), tenant: "acme")).Items.Select(static mail => mail.Id));
        Assert.Equal(2, (await OkAsync<ListMails, MailPage>(test, new ListMails(), Application)).Items.Count);
        Assert.Equal(MailOperationErrors.NotFound,
            (await CallAsync<GetMail, MailDetails>(test, new GetMail { Id = globex }, tenant: "acme")).Error.Code);
        Assert.Equal(MailOperationErrors.NotFound,
            (await CallAsync<SendMailAgain, MailSentAgain>(test, new SendMailAgain { Id = globex }, tenant: "acme")).Error.Code);

        var again = await OkAsync<SendMailAgain, MailSentAgain>(test, new SendMailAgain { Id = globex }, Application);
        await test.RunAsync();
        Assert.Equal("globex@example.com", Assert.Single(test.Service.Taken).Value.Text("from"));
        Assert.Equal([again.Id, globex], (await OkAsync<ListMails, MailPage>(test, new ListMails(), tenant: "globex")).Items.Select(static mail => mail.Id));
    }

    [Fact]
    public async Task Spec0158_FR049_InNoTenant_EveryOperation_AsksForThePermissionForAllTenants() {
        await using var test = await ComposeAsync(services: MailTenantAccounts.Add);
        await using var scope = test.Host.CreateScope();
        Assert.Equal(OperationsInNoTenant.Of(typeof(MailModule)),
            await OperationsInNoTenant.RefusedAsync(scope.Services, typeof(MailModule), MailOperationErrors.TenantRequired, Ct));
    }

    [Fact]
    public async Task Spec0158_FR049_ASignInThatNamesNoTenantOrTwo_ReachesNoMail_AndOneThatNamesOneReachesItsOwn() {
        await using var test = await ComposeAsync(services: AddTenantsOfTheSignIn);
        var acme = await EnqueueInAsync(test, "acme");
        foreach (var claims in new string[][] { [], ["acme", "globex"] }) {
            AppError[] refused = [
                (await CallAsync<ListMails, MailPage>(test, new ListMails(), Viewer, claims: claims)).Error,
                (await CallAsync<GetMail, MailDetails>(test, new GetMail { Id = acme }, claims: claims)).Error,
                (await CallAsync<CancelMail, CancelledMail>(test, new CancelMail { Id = acme }, claims: claims)).Error
            ];
            Assert.All(refused, static error => Assert.Equal((ErrorKind.Forbidden, MailOperationErrors.TenantRequired), (error.Kind, error.Code)));
        }

        Assert.Equal(MailState.Waiting, await test.StateAsync(acme));
        Assert.Single((await OkAsync<ListMails, MailPage>(test, new ListMails(), claims: ["acme"])).Items);
        // In a tenant the permission changes nothing.
        Assert.Empty((await OkAsync<ListMails, MailPage>(test, new ListMails(), Application, claims: ["globex"])).Items);
        await OkAsync<CancelMail, CancelledMail>(test, new CancelMail { Id = acme }, Application);
        Assert.Equal(MailState.Cancelled, await test.StateAsync(acme));
    }

    [Fact]
    public async Task Spec0158_FR049_AHostWithoutTenants_AsksNobodyForThePermission() {
        await using var test = await ComposeAsync();
        var id = await test.SendAsync();
        Assert.Single((await OkAsync<ListMails, MailPage>(test, new ListMails(), Viewer)).Items);
        await OkAsync<CancelMail, CancelledMail>(test, new CancelMail { Id = id });
        Assert.Equal(MailState.Cancelled, await test.StateAsync(id));
    }

    [Fact]
    public async Task Spec0158_FR048_FR049_TheModule_DeclaresAPermissionPerOperation_AndOneForAllTenants_InASetOfItsOwn() {
        await using var test = await ComposeAsync();
        var module = test.Host.Services.GetRequiredService<IPermissionCatalog>().Modules.Single(static module => module.Module == "Mail");

        string[] reads = [MailModule.List, MailModule.Get];
        string[] changes = ["mail.sendAgain", "mail.settle", "mail.cancel"];
        Assert.Equal(reads.Concat(changes).Append("mail.allTenants").Order(), module.Permissions.Select(static entry => entry.Permission).Order());
        Assert.Equal(("mail:read", "mail:operate"), (MailSets.Read, MailSets.Operate));
        Assert.Equal(reads.Order(), module.PermissionSets.Single(static set => set.Id == MailSets.Read).Permissions.Order());
        Assert.Equal(reads.Concat(changes).Order(), module.PermissionSets.Single(static set => set.Id == MailSets.Operate).Permissions.Order());
        Assert.Equal([MailModule.AllTenants], module.PermissionSets.Single(static set => set.Id == MailSets.AllTenants).Permissions);
    }

    private Task<MailTestHost> ComposeAsync(bool isRelay = false, Action<IServiceCollection>? services = null) {
        return StartAsync(new MailTestSetup {
            IsRelay = isRelay, Services = added => {
                MailModuleElarionModuleServices.ConfigureDefaultServices(added);
                added.AddElarionAuthorization(static grants => grants.Grant(Operator, MailSets.Operate).Grant(Viewer, MailSets.Read)
                    .Grant(Application, MailSets.Operate, MailSets.AllTenants));
                added.AddScoped<Caller>();
                added.AddScoped<ICurrentUser>(static provider => provider.GetRequiredService<Caller>().User);
                added.AddSingleton<Elarion.Abstractions.Auditing.IAuditTrail>(_trail);
                services?.Invoke(added);
            }
        });
    }

    // Tenants with an account each, and the caller's from the claims of their sign-in, as in a host.
    private static void AddTenantsOfTheSignIn(IServiceCollection services) {
        MailTenantAccounts.Add(services);
        services.AddScoped<ITenantResolver, ClaimsTenantResolver>();
    }

    private static Task<Guid> EnqueueInAsync(MailTestHost test, string tenant) {
        return test.InScopeAsync(async services => {
            services.GetRequiredService<ITenantContext>().Scope(tenant);
            return (await services.GetRequiredService<IMailer>().EnqueueAsync(MailTestHost.Invoice(), ct: Ct)).Value.Id;
        });
    }

    private static async Task<IEnumerable<Guid>> IdsAsync(MailTestHost test, MailFilter filter) {
        return (await OkAsync<ListMails, MailPage>(test, new ListMails { Filter = filter })).Items.Select(static mail => mail.Id);
    }

    private static async Task<string?> RefusedAsync(MailTestHost test, Guid id) {
        var result = await CallAsync<SendMailAgain, MailSentAgain>(test, new SendMailAgain { Id = id });
        Assert.False(result.IsSuccess);
        return result.Error.Code;
    }

    private static string JsonOf<T>(MailTestHost test, T value) {
        return JsonSerializer.Serialize(value, test.Host.Services.GetRequiredService<IElarionJsonSerialization>().GetTypeInfo<T>());
    }

    private static async Task<TResponse> OkAsync<TRequest, TResponse>(MailTestHost test, TRequest request, string role = Operator, string? tenant = null,
        params string[] claims) {
        var result = await CallAsync<TRequest, TResponse>(test, request, role, tenant, claims);
        Assert.True(result.IsSuccess, result.IsSuccess ? null : $"{result.Error.Code}: {result.Error.Message}");
        return result.Value;
    }

    private static Task<Result<TResponse>> CallAsync<TRequest, TResponse>(MailTestHost test, TRequest request, string role = Operator,
        string? tenant = null, params string[] claims) {
        return test.InScopeAsync(async services => {
            var caller = services.GetRequiredService<Caller>();
            caller.Role = role;
            caller.Tenants = claims;
            using var entered = tenant is null ? null : services.GetRequiredService<ITenantContext>().Scope(tenant);
            return await services.GetRequiredService<IOperation<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
        });
    }

    private sealed class Caller(IPermissionGrants grants) {
        public string Role { get; set; } = Operator;

        /// <summary>The tenants the sign-in names.</summary>
        public IReadOnlyList<string> Tenants { get; set; } = [];

        public ICurrentUser User => new FakeCurrentUser {
            UserId = "op-1", IsAuthenticated = true, Roles = [Role], Grants = grants, Claims = [.. Tenants.Select(static tenant => ("tenant", tenant))]
        };
    }
}
