using Elarion.Abstractions.Mail;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Webhooks;
using Elarion.Mail;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.WebhookReceivers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Mail;

/// <summary>What Resend's webhooks tell of the mails (spec 0158, FR-031 to FR-035; spec 0160, FR-021).</summary>
[Trait("Category", "Integration")]
public sealed class MailWebhookTests(ReceiverFixture fixture) : IClassFixture<ReceiverFixture> {
    private const string Url = "/webhooks/resend";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- The states -------------------------------------------------------------------------------

    [Theory]
    [InlineData("scheduled", "", MailState.Accepted, null, null)]
    [InlineData("sent", "", MailState.Sent, null, null)]
    [InlineData("delivery_delayed", "", MailState.Sent, null, null)]
    [InlineData("delivered", "", MailState.Delivered, null, null)]
    [InlineData("opened", "", MailState.Delivered, null, null)]
    [InlineData("clicked", "", MailState.Delivered, null, null)]
    [InlineData("bounced", ""","bounce":{"message":"The mailbox\nis full.","subType":"Suppressed","type":"Permanent"}""", MailState.Bounced, "bounced",
        "Permanent, Suppressed: The mailbox is full.")]
    [InlineData("failed", ""","failed":{"reason":"reached_daily_quota"}""", MailState.Failed, "failed", "reached_daily_quota")]
    [InlineData("suppressed", ""","suppressed":{"message":"It is on the list.","type":"OnAccountSuppressionList"}""", MailState.Failed, "suppressed",
        "OnAccountSuppressionList: It is on the list.")]
    // Text that is cut in the middle of a character, and one PostgreSQL cannot store: the bounce counts.
    [InlineData("bounced", ""","bounce":{"message":"Full \ud83d","type":"Permanent"}""", MailState.Bounced, "bounced", "Permanent")]
    [InlineData("bounced", ""","bounce":{"message":"Mailbox\u0000full\u0007","type":"Permanent"}""", MailState.Bounced, "bounced", "Permanent: Mailbox full")]
    public async Task Spec0158_FR031_AWebhook_GivesTheStateOfThePoll_AndNobodyAsks(string word, string details, MailState state, string? code, string? says) {
        await using var test = await StartAsync();
        var id = await test.Mail.SendAsync(options: new MailSendOptions { OnceKey = "invoice/17" });
        await test.Mail.RunAsync();
        Assert.Equal(200, await test.TellAsync(word, details: details));
        Assert.Equal(MailState.Accepted, await test.Mail.StateAsync(id));
        await test.Mail.RunAsync();

        var info = await test.Mail.InfoAsync(id);
        Assert.Equal((state, code, says), (info.State, info.FailureCode, info.FailureMessage));
        // The word means the same to a poll, which is what makes the two ways agree.
        Assert.Equal(state, MailReceiptReader.OfResend(word)!.Value.State);
        Assert.Empty(test.Mail.Service.Polls);
        Assert.Empty(test.Mail.Complaints);
        if (code is null) Assert.Empty(test.Mail.Undelivered);
        else Assert.Equal((id, state, code, "invoice/17"), Assert.Single(test.Mail.Undelivered) is var told ? (told.MailId, told.State, told.FailureCode, told.OnceKey) : default);
        // The files stay with a mail whose end is open, and with one that can be sent again.
        Assert.Equal(state == MailState.Delivered, Assert.Single(await test.Mail.FilesAsync(id)).Content is null);
    }

    [Fact]
    public async Task Spec0158_FR031_FR047_AMailNobodyTellsOf_IsFollowedForEightDays_WithoutOnePoll() {
        await using var test = await StartAsync();
        var silent = await test.Mail.SendAsync(MailTestHost.Invoice("1"));
        var told = await test.Mail.SendAsync(MailTestHost.Invoice("2"));
        await test.Mail.RunAsync();
        await test.TellAsync("delivered", subject: "Invoice 2");
        await test.Mail.PassAsync(TimeSpan.FromDays(7.75), TimeSpan.FromHours(6));
        Assert.Null((await test.Mail.RowAsync(silent))!.FollowEndedAt);
        await test.Mail.PassAsync(TimeSpan.FromDays(1), TimeSpan.FromHours(6));

        var row = (await test.Mail.RowAsync(silent))!;
        Assert.Equal((MailState.Accepted, true), (row.State, row.FollowEndedAt is not null));
        Assert.Contains("No webhook", row.FollowProblem);
        Assert.Null(Assert.Single(await test.Mail.FilesAsync(silent)).Content);
        row = (await test.Mail.RowAsync(told))!;
        Assert.Equal((MailState.Delivered, (string?)null), (row.State, row.FollowProblem));
        Assert.True(row.FollowEndedAt < test.Mail.Now.AddDays(-7));
        Assert.Empty(test.Mail.Service.Polls);
        Assert.Equal(0, await test.Mail.CountAsync("SELECT count(*) FROM elarion_queue_messages"));
    }

    [Fact]
    public async Task Spec0158_FR033_FR034_NewsInTheWrongOrder_ChangesNothing_AndALateBounceIsToldOnce() {
        await using var test = await StartAsync();
        var id = await test.Mail.SendAsync();
        await test.Mail.RunAsync();
        foreach (var (word, state) in new[] {
                     ("delivered", MailState.Delivered), ("sent", MailState.Delivered), ("delivery_delayed", MailState.Delivered),
                     ("bounced", MailState.Bounced), ("delivered", MailState.Bounced), ("bounced", MailState.Bounced)
                 }) {
            await test.TellAsync(word);
            await test.Mail.PassAsync(TimeSpan.FromHours(5));
            Assert.Equal(state, await test.Mail.StateAsync(id));
        }

        Assert.Equal((id, MailState.Bounced), (Assert.Single(test.Mail.Undelivered).MailId, test.Mail.Undelivered[0].State));
    }

    [Fact]
    public async Task Spec0158_FR033_OfTwoWebhooksHandledAtOnce_TheLaterStateStays() {
        await using var test = await StartAsync();
        var id = await test.Mail.SendAsync();
        await test.Mail.RunAsync();
        await using var first = test.Mail.Host.CreateScope();
        await using var second = test.Mail.Host.CreateScope();
        await using var sent = await first.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await using var bounced = await second.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await first.Get<MailRecords>().ApplyReceiptAsync(id, new MailReceipt { State = MailState.Sent, IsFinal = false }, Ct);
        // It read "Accepted", and waits for the row that the other one is changing.
        var waits = second.Get<MailRecords>().ApplyReceiptAsync(id, new MailReceipt { State = MailState.Bounced, IsFinal = true }, Ct);
        await test.WaitForLockAsync();
        await sent.CommitAsync(Ct);
        await waits;
        await bounced.CommitAsync(Ct);
        Assert.Equal(MailState.Bounced, await test.Mail.StateAsync(id));
        Assert.Single(test.Mail.Undelivered);
    }

    // ---- A complaint ------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0158_FR035_AComplaint_IsToldOnce_AndTheMailStaysDelivered() {
        await using var test = await StartAsync();
        var id = await test.Mail.SendAsync(options: new MailSendOptions { OnceKey = "newsletter/7" });
        await test.Mail.RunAsync();
        await test.TellAsync("delivered");
        await test.Mail.RunAsync();
        await test.TellAsync("complained");
        await test.Mail.RunAsync();
        var complainedAt = (await test.Mail.RowAsync(id))!.ComplainedAt;
        Assert.Equal(test.Mail.Now, complainedAt);
        // The same news under another id, as when a person sends it again at Resend.
        await test.TellAsync("complained");
        await test.Mail.PassAsync(TimeSpan.FromHours(1));

        Assert.Equal(new MailComplained { MailId = id, OnceKey = "newsletter/7" }, Assert.Single(test.Mail.Complaints));
        Assert.Equal((MailState.Delivered, complainedAt), (await test.Mail.StateAsync(id), (await test.Mail.RowAsync(id))!.ComplainedAt));
        Assert.Empty(test.Mail.Undelivered);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0158_FR035_AComplaintAboutAMailFromBeforeTheWebhooks_IsToldOnce_WhoeverSeesItFirst(bool isPollFirst) {
        await using var test = await StartAsync();
        SetReceipts(test, "Poll");
        var id = await test.Mail.SendAsync();
        await test.Mail.RunAsync();
        SetReceipts(test, "Webhook");
        test.Mail.Service.Status[test.Mail.Service.Taken.Keys.Single()] = "complained";
        if (!isPollFirst) await test.TellAsync("complained");
        await test.Mail.PassAsync(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        if (isPollFirst) {
            Assert.NotEmpty(test.Mail.Service.Polls);
            await test.TellAsync("complained");
            await test.Mail.RunAsync();
        }

        Assert.Equal(id, Assert.Single(test.Mail.Complaints).MailId);
        Assert.Equal(MailState.Delivered, await test.Mail.StateAsync(id));
    }

    private static void SetReceipts(MailWebhookHost test, string receipts) {
        var configuration = test.Web.App.Services.GetServices<IConfigurationRoot>().Single(static root => root["Elarion:Mail:Receipts"] is not null);
        configuration["Elarion:Mail:Receipts"] = receipts;
        configuration.Reload();
    }

    // ---- A mail whose id is not known -------------------------------------------------------------

    [Fact]
    public async Task Spec0158_FR032_ABounceBeforeTheIdIsKnown_IsKept_UntilItIs() {
        await using var test = await StartAsync();
        test.Mail.Service.Next(Fault.AnswerLost);
        var id = await test.Mail.SendAsync();
        await test.Mail.RunAsync();
        await test.TellAsync("bounced");
        // The account rests after a call without an answer, so the news is looked at before the mail is.
        await test.Mail.RunAsync();
        Assert.Equal((MailState.Waiting, 1), (await test.Mail.StateAsync(id), await test.WaitingNewsAsync()));

        await test.Mail.PassAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(20));
        Assert.Equal((MailState.Bounced, 0), (await test.Mail.StateAsync(id), await test.WaitingNewsAsync()));
        Assert.Single(test.Mail.Undelivered);
        Assert.Single(test.Mail.Service.Taken);
        Assert.Empty(test.Mail.Service.Polls);
    }

    [Fact]
    public async Task Spec0158_FR032_NewsOfAMailNobodyKnows_IsKeptWhileOneFromBeforeIsInDoubt_AndNotLonger() {
        await using var test = await StartAsync();
        var stranger = Guid.NewGuid().ToString();
        // Nothing is in doubt: it is of another application with the same account at Resend.
        await test.TellAsync("bounced", stranger);
        await test.Mail.RunAsync();
        Assert.Equal(0, await test.WaitingNewsAsync());

        test.Mail.Service.Always = Fault.Lost;
        var id = await test.Mail.SendAsync();
        await test.Mail.RunAsync();
        await test.TellAsync("bounced", stranger);
        await test.Mail.PassAsync(TimeSpan.FromHours(22), TimeSpan.FromMinutes(30));
        Assert.Equal((MailState.Waiting, 1), (await test.Mail.StateAsync(id), await test.WaitingNewsAsync()));

        // The next mail is in doubt as well, from a call after the webhook arrived, so it is not the one.
        await test.Mail.SendAsync(MailTestHost.Invoice("18"));
        await test.Mail.PassAsync(TimeSpan.FromHours(6), TimeSpan.FromMinutes(30));
        Assert.Equal((MailState.Uncertain, 0), (await test.Mail.StateAsync(id), await test.WaitingNewsAsync()));
        Assert.Equal(1, await test.Mail.CountAsync("SELECT count(*) FROM elarion_mails WHERE in_doubt_since IS NOT NULL"));
    }

    // ---- What is no news --------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"type":"domain.created","data":{"id":"d_1"}}""")]
    [InlineData("""{"type":"email.received","data":{"email_id":"e_1"}}""")]
    [InlineData("""{"type":"email.exploded","data":{"email_id":"e_1"}}""")]
    [InlineData("""{"type":"email.bounced","data":{}}""")]
    [InlineData("""{"type":"email.bounced","data":[]}""")]
    [InlineData("""{"type":"email.bounced"}""")]
    [InlineData("""{"type":7}""")]
    [InlineData("no JSON")]
    public async Task Spec0160_FR021_AWebhookThatSaysNothingOfAMail_IsTaken_AndForgotten(string body) {
        await using var test = await StartAsync();
        Assert.Equal(200, await test.Web.SendAsync(test.Web.Signed(body, url: Url, prefix: "svix-")));
        Assert.Equal(0, await test.WaitingNewsAsync());
    }

    [Fact]
    public async Task Spec0158_TheQueueKeepsNoRecipient_AndNoSubject() {
        await using var test = await StartAsync();
        await test.Mail.SendAsync();
        await test.Mail.RunAsync();
        await test.TellAsync("delivered");
        Assert.Equal((1, 0), (await test.WaitingNewsAsync(), await test.Mail.CountAsync(
            "SELECT count(*) FROM elarion_queue_messages WHERE body LIKE '%ada@example.com%' OR body LIKE '%Invoice%'")));
    }

    [Fact]
    public async Task Spec0160_FR021_AWrongSignature_IsRefused_AndChangesNoMail() {
        await using var test = await StartAsync();
        await test.Mail.SendAsync();
        await test.Mail.RunAsync();
        var body = MailWebhookHost.BodyOf("bounced", test.Mail.Service.Taken.Keys.Single());
        Assert.Equal(401, await test.Web.SendAsync(test.Web.Signed(body, secret: ReceiverTestHost.OtherSecret, url: Url, prefix: "svix-")));
        Assert.Equal(0, await test.WaitingNewsAsync());
    }

    // ---- Accounts and tenants ---------------------------------------------------------------------

    [Fact]
    public async Task Spec0158_FR031_FR056_WithRowsPerTenant_OneSecretTellsOfAllMails_AndEachEventIsInItsTenant() {
        await using var test = await StartAsync(new MailTestSetup { Services = AddTenants, Settings = { ["Receipts"] = "Webhook" } });
        var ids = await SendForBothAsync(test);
        await test.TellAsync("bounced", subject: "Invoice acme");
        await test.TellAsync("bounced", subject: "Invoice globex");
        await test.Mail.RunAsync();
        Assert.Equal(ids.Order(), test.Mail.Undelivered.Select(static told => told.MailId).Order());
        Assert.Equal(["acme", "globex"], test.Mail.EventTenants.Order());
    }

    [Fact]
    public async Task Spec0158_FR036_FR056_ATenantWithAnAccountOfItsOwn_IsToldOfItsMailsOnly() {
        await using var test = await StartAsync(new MailTestSetup {
            Services = static services => {
                AddTenants(services);
                services.AddSingleton<IWebhookSources, TenantSources>();
            },
            Settings = { ["Receipts"] = "Webhook" }
        });
        var ids = await SendForBothAsync(test);
        // Globex tells of a mail that Acme sent.
        await test.TellAsync("bounced", subject: "Invoice acme", url: Url + "/globex");
        await test.Mail.RunAsync();
        Assert.Empty(test.Mail.Undelivered);
        await test.TellAsync("bounced", subject: "Invoice acme", url: Url + "/acme");
        await test.Mail.RunAsync();
        Assert.Equal((ids[0], "acme"), (Assert.Single(test.Mail.Undelivered).MailId, test.Mail.EventTenants.Single()));
    }

    [Fact]
    public async Task Spec0158_FR056_WithAStorePerTenant_TheNewsGoesToTheStoreOfTheTenant() {
        await using var stores = new TenantStoreHost();
        await stores.InitializeAsync();
        Assert.SkipWhen(stores.UnavailableReason is not null, stores.UnavailableReason ?? "");
        var test = stores.Host;
        await test.Mail.InScopeAsync(services => EnqueueAsync(services, "acme"));
        await stores.QueuesIn("acme").RunDueAsync(cancellationToken: Ct);
        await test.TellAsync("bounced", url: Url + "/acme");
        await stores.QueuesIn("acme").RunDueAsync(cancellationToken: Ct);
        Assert.Equal("acme", Assert.Single(test.Mail.EventTenants));
        Assert.Equal(MailState.Bounced, Assert.Single(await stores.MailIn("acme").ListAsync(Ct)).State);
        Assert.Empty(await stores.MailIn("globex").ListAsync(Ct));
    }

    private Task<MailWebhookHost> StartAsync(MailTestSetup? setup = null) {
        return MailWebhookHost.StartAsync(fixture, setup ?? new MailTestSetup { Settings = { ["Receipts"] = "Webhook" } });
    }

    private static async Task<List<Guid>> SendForBothAsync(MailWebhookHost test) {
        List<Guid> ids = [];
        foreach (var tenant in new[] { "acme", "globex" }) ids.Add(await test.Mail.InScopeAsync(services => EnqueueAsync(services, tenant)));
        await test.Mail.RunAsync();
        return ids;
    }

    private static async Task<Guid> EnqueueAsync(IServiceProvider services, string tenant) {
        using var _ = services.GetRequiredService<ITenantContext>().Scope(tenant);
        return (await services.GetRequiredService<IMailer>().EnqueueAsync(MailTestHost.Invoice(tenant), ct: Ct)).Value.Id;
    }

    private static void AddTenants(IServiceCollection services) {
        services.AddSingleton<ITenantResolver, NoTenantResolver>();
        services.AddElarionTenantScoping();
        services.AddScoped<IMailAccounts, TenantAccounts>();
    }

    private sealed class TenantAccounts(ITenantContext tenant) : IMailAccounts {
        public ValueTask<MailAccount?> GetAsync(CancellationToken ct = default) {
            return new ValueTask<MailAccount?>(new MailAccount {
                Service = MailService.Resend, Name = tenant.TenantId ?? "none", ApiKey = MailServiceStandIn.ApiKey, From = "a@example.com",
                Receipts = MailReceipts.Webhook
            });
        }
    }

    private sealed class TenantSources : IWebhookSources {
        public ValueTask<WebhookSource?> FindAsync(string receiver, string? account, CancellationToken ct) {
            return ValueTask.FromResult(account is null ? null : new WebhookSource([ReceiverTestHost.Secret]) { TenantId = account });
        }
    }

    private sealed class TenantStoreHost() : TenantStoreTestFixture(PostgreSqlTestServer.Default, "acme", "globex") {
        private MailWebhookHost? _host;

        public MailWebhookHost Host => _host!;

        protected override async ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var plan = MailTestHost.Plan(new MailTestSetup {
                Services = static services => {
                    services.AddSingleton<ITenantResolver, NoTenantResolver>();
                    services.AddScoped<IMailAccounts, TenantAccounts>();
                    services.AddSingleton<IWebhookSources, TenantSources>();
                },
                Settings = { ["Receipts"] = "Webhook" }
            });
            var app = ReceiverTestHost.Build(services => {
                services.AddElarionTenantStores(PostgreSqlTenantStores.On(database.ConnectionString));
                plan.Configure(services);
            }, [], clock: plan.Clock, hasModule: false);
            _host = new MailWebhookHost(await ReceiverTestHost.StartAsync(app, database.ConnectionString), plan.Clock, plan.Service, plan.Log);
            return app.Services;
        }

        protected override async ValueTask StopHostAsync() {
            if (_host is not null) await _host.DisposeAsync();
        }
    }
}

/// <summary>A web host that sends mails to a stand-in for Resend and takes its webhooks.</summary>
internal sealed class MailWebhookHost(ReceiverTestHost web, Microsoft.Extensions.Time.Testing.FakeTimeProvider clock, MailServiceStandIn service, LogLines log)
    : IAsyncDisposable {
    private int _sent;

    public ReceiverTestHost Web => web;

    public MailTestHost Mail { get; } = new(new StoreHostView(StoreHost.Sql, web.App.Services,
        () => new StoreTestScope(StoreHost.Sql, web.App.Services.CreateAsyncScope()), static _ => throw new NotSupportedException()), web, clock, service, log);

    public static async Task<MailWebhookHost> StartAsync(ReceiverFixture fixture, MailTestSetup setup) {
        var plan = MailTestHost.Plan(setup);
        var web = await ReceiverTestHost.StartAsync(fixture, plan.Configure,
            new Dictionary<string, string?> { ["Elarion:WebhookReceivers:resend:Secrets"] = ReceiverTestHost.Secret }, clock: plan.Clock, hasModule: false);
        return new MailWebhookHost(web, plan.Clock, plan.Service, plan.Log);
    }

    /// <summary>The body as Resend documents it.</summary>
    public static string BodyOf(string word, string serviceMailId, string subject = "Invoice 17", string details = "") {
        return $$$"""
                 {"type":"email.{{{word}}}","created_at":"2026-11-22T23:41:12.126Z","data":{"created_at":"2026-11-22T23:41:11.894Z",
                 "email_id":"{{{serviceMailId}}}","from":"Acme <billing@acme.example>","to":["ada@example.com"],"subject":"{{{subject}}}"{{{details}}},
                 "tags":{"category":"confirm_email"}
                 }}
                 """;
    }

    /// <summary>Resend tells of a mail it took: of the only one, of the one with a subject, or of one nobody knows.</summary>
    public Task<int> TellAsync(string word, string? serviceMailId = null, string? subject = null, string details = "", string url = "/webhooks/resend") {
        serviceMailId ??= Mail.Service.Taken.Single(taken => subject is null || taken.Value.Text("subject") == subject).Key;
        return web.SendAsync(web.Signed(BodyOf(word, serviceMailId, details: details), $"msg_{++_sent}", url: url, prefix: "svix-"));
    }

    public Task<long> WaitingNewsAsync() {
        return Mail.CountAsync("SELECT count(*) FROM elarion_queue_messages WHERE name = 'webhooks.resend'");
    }

    /// <summary>Until somebody in this database waits for a lock.</summary>
    public async Task WaitForLockAsync() {
        for (var attempt = 0; attempt < 500; attempt++) {
            if (await web.CountAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0) return;
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Fail("Nobody waits for a lock.");
    }

    public ValueTask DisposeAsync() {
        return web.DisposeAsync();
    }
}
