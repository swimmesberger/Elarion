using Elarion.Abstractions;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Mail;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Mail;

[Trait("Category", "Integration")]
public sealed class PostgreSqlMailSendTests(MailFixture fixture) : MailSendScenarios, IClassFixture<MailFixture> {
    private protected override async Task<MailTestHost> StartAsync(MailTestSetup? setup = null) {
        var plan = MailTestHost.Plan(setup ?? new MailTestSetup());
        var host = await fixture.CreateHostAsync(StoreHost.Sql, plan.Configure);
        return new MailTestHost(StoreHostView.Of(host), host, plan.Clock, plan.Service, plan.Log);
    }
}

public sealed class SqliteMailSendTests(MailSqliteFixture fixture) : MailSendScenarios, IClassFixture<MailSqliteFixture> {
    private protected override async Task<MailTestHost> StartAsync(MailTestSetup? setup = null) {
        var plan = MailTestHost.Plan(setup ?? new MailTestSetup());
        var host = await fixture.CreateHostAsync(StoreHost.Sql, plan.Configure);
        return new MailTestHost(StoreHostView.Of(host), host, plan.Clock, plan.Service, plan.Log);
    }
}

/// <summary>A mail from its enqueue to the answer of the service (spec 0158), on both databases.</summary>
public abstract class MailSendScenarios {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected abstract Task<MailTestHost> StartAsync(MailTestSetup? setup = null);

    // ---- Enqueue ----------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0158_FR001_AMail_IsWrittenWithTheCommand_AndGoneWithItsRollback() {
        await using var test = await StartAsync();
        var kept = Guid.Empty;
        foreach (var commits in new[] { false, true })
            await test.InScopeAsync(async services => {
                await using var work = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
                kept = (await services.GetRequiredService<IMailer>().EnqueueAsync(MailTestHost.Invoice(), ct: Ct)).Value.Id;
                if (commits) await work.CommitAsync(Ct);
                return true;
            });
        await test.RunAsync();

        Assert.Equal(kept.ToString("D"), Assert.Single(test.Service.Sends).Key);
        Assert.Equal(1, await test.CountAsync("SELECT count(*) FROM elarion_mails"));
        var info = await test.InfoAsync(kept);
        Assert.Equal((MailState.Accepted, test.Now, test.Now.AddDays(6)), (info.State, info.AcceptedAt, info.ExpiresAt));
    }

    [Fact]
    public async Task Spec0158_FR002_FR004_FR013_WhatIsSent_IsWhatWasEnqueued() {
        await using var test = await StartAsync();
        var pdf = "%PDF-1.7"u8.ToArray();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1];
        await test.SendAsync(new OutgoingMail {
            To = "ada@example.com", Subject = "Grüße", Text = "Hello", Html = "<p>Hello <img src=\"cid:logo\"></p>", ReplyTo = "sales@acme.example",
            Unsubscribe = new Uri("https://acme.example/u?t=1&x=2"),
            Attachments = [new ElarionFile(pdf, "application/pdf") { FileName = "a.pdf" }],
            InlineImages = [new InlineImage("logo", new ElarionFile(png, "image/png"))]
        });
        pdf[0] = 0;
        png[0] = 0;
        await test.RunAsync();

        var send = Assert.Single(test.Service.Sends);
        Assert.Equal(("https://api.resend.com/emails", "Bearer test_mail_key"), (send.Address, send.Authorization));
        Assert.Equal(
            """
            {"from":"Acme <billing@acme.example>","to":"ada@example.com","subject":"Grüße","reply_to":"sales@acme.example","text":"Hello","html":"<p>Hello <img src=\"cid:logo\"></p>","attachments":[{"filename":"a.pdf","content":"JVBERi0xLjc=","content_type":"application/pdf"},{"filename":"image-1.png","content":"iVBORw0KGgoB","content_type":"image/png","content_id":"logo"}],"headers":{"List-Unsubscribe":"<https://acme.example/u?t=1&x=2>","List-Unsubscribe-Post":"List-Unsubscribe=One-Click"}}
            """, System.Text.Encoding.UTF8.GetString(send.Body));
    }

    [Fact]
    public async Task Spec0158_FR003_WhatAServiceWouldRefuse_IsRefusedAtOnce_AndNothingIsStored() {
        await using var test = await StartAsync();
        var refused = await test.EnqueueAsync(MailTestHost.Invoice() with { To = "Ada <ada@example.com>" });

        Assert.Equal((ErrorKind.Validation, MailErrorCodes.InvalidRecipient), (refused.Error.Kind, refused.Error.Code));
        Assert.Equal(0, await test.CountAsync("SELECT count(*) FROM elarion_mails") + await test.CountAsync("SELECT count(*) FROM elarion_queue_messages"));
    }

    [Fact]
    public async Task Spec0158_FR007_FR008_AOnceKey_GivesTheMailThatIsThere_UntilOneEndedWithoutArriving() {
        await using var test = await StartAsync();
        var options = new MailSendOptions { OnceKey = "invoice/17" };
        var first = (await test.EnqueueAsync(MailTestHost.Invoice(), options)).Value;
        Assert.Equal((first.Id, MailState.Waiting, EnqueuedMailOutcome.AlreadyEnqueued), Parts(await test.EnqueueAsync(MailTestHost.Invoice("18"), options)));
        await test.RunAsync();
        Assert.Equal((first.Id, MailState.Accepted, EnqueuedMailOutcome.AlreadyEnqueued), Parts(await test.EnqueueAsync(MailTestHost.Invoice(), options)));

        test.Service.Fails(test.Service.Taken.Keys.Single(), "bounced", "mailbox_full");
        await test.PassAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(MailState.Bounced, await test.StateAsync(first.Id));
        var second = (await test.EnqueueAsync(MailTestHost.Invoice() with { To = "ada@home.example" }, options)).Value;
        Assert.Equal((EnqueuedMailOutcome.Added, true), (second.Outcome, second.Id != first.Id));
        await test.RunAsync();
        Assert.Equal(["ada@example.com", "ada@home.example"], test.Service.Sends.Select(static send => send.Text("to")));

        static (Guid, MailState, EnqueuedMailOutcome) Parts(Result<EnqueuedMail> mail) {
            return (mail.Value.Id, mail.Value.State, mail.Value.Outcome);
        }
    }

    [Fact]
    public async Task Spec0158_FR005_FR010_AMail_WaitsForItsTime_AndCanBeCancelledUntilAServiceMayHaveIt() {
        await using var test = await StartAsync();
        var later = await test.SendAsync(options: new MailSendOptions { DueAt = test.Now.AddHours(2) });
        var never = await test.SendAsync(options: new MailSendOptions { DueAt = test.Now.AddHours(2) });
        await test.RunAsync();
        Assert.Empty(test.Service.Requests);

        Assert.True(await CancelAsync(never));
        Assert.False(await CancelAsync(never));
        Assert.Equal((MailState.Cancelled, 0), (await test.StateAsync(never), (await test.FilesAsync(never)).Count(static file => file.Content is not null)));

        test.Service.Next(Fault.AnswerLost);
        await test.PassAsync(TimeSpan.FromHours(2));
        Assert.False(await CancelAsync(later));
        Assert.Equal(MailState.Waiting, await test.StateAsync(later));
        await test.PassAsync(TimeSpan.FromMinutes(1));
        Assert.NotNull((await test.InfoAsync(later)).AcceptedAt);
        Assert.Single(test.Service.Taken);
        Assert.Empty(test.Undelivered);

        Task<bool> CancelAsync(Guid id) {
            return test.InScopeAsync(services => services.GetRequiredService<IMailer>().CancelAsync(id, Ct).AsTask());
        }
    }

    // ---- One mail, whatever happens ---------------------------------------------------------------

    [Fact]
    public async Task AServiceThatGivesTwoMailsTheSameId_GetsEachOnce() {
        await using var test = await StartAsync(new MailTestSetup());
        test.Service.OnlyId = "the-only-one";
        var first = await test.SendAsync();
        var second = await test.SendAsync(MailTestHost.Invoice("18"));

        await test.RunAsync();
        await test.RunAsync();

        Assert.Equal([first.ToString("D"), second.ToString("D")], test.Service.Sends.Select(static request => request.Key).Order());
        Assert.Equal(MailState.Accepted, await test.StateAsync(first));
        Assert.Equal(MailState.Accepted, await test.StateAsync(second));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0158_SC001_SC002_AProcessThatDiesDuringTheCall_SendsTheSameBytesAgain_AndThePersonGetsOneMail(bool answered) {
        await using var test = await StartAsync();
        var id = await test.SendAsync();
        // The worker is gone before it stored anything: another one has the message now.
        test.Service.During = async _ => {
            test.Service.During = null;
            await test.InScopeAsync(services => services.GetRequiredService<ISqlSession>()
                .ExecuteAsync($"UPDATE elarion_queue_messages SET state = 'waiting', worker_id = NULL, losses = losses + 1 WHERE id = {id}", Ct));
        };
        if (!answered) test.Service.Next(Fault.AnswerLost);
        await test.RunAsync();

        Assert.Equal(2, test.Service.Sends.Count());
        Assert.Equal(test.Service.Sends.First().Body, test.Service.Sends.Last().Body);
        Assert.Single(test.Service.Sends.Select(static send => send.Key).Distinct());
        Assert.Single(test.Service.Taken);
        Assert.Equal(MailState.Accepted, await test.StateAsync(id));
    }

    [Fact]
    public async Task Spec0158_FR015_FR039_AServiceThatIsAway_RestsForAllMailsOfTheAccount_AndGetsEachOnceWhenItIsBack() {
        await using var test = await StartAsync();
        test.Service.Always = Fault.NotReached with { Takes = TimeSpan.FromSeconds(10) };
        for (var number = 0; number < 5; number++) await test.SendAsync(MailTestHost.Invoice($"{number}"));
        await test.RunAsync();
        // One call finds out for the four others.
        Assert.Single(test.Service.Requests);
        Assert.Contains(test.Warnings, static line => line.Contains("Connection refused"));

        await test.PassAsync(TimeSpan.FromHours(1), TimeSpan.FromSeconds(15));
        test.Service.Always = null;
        await test.PassAsync(TimeSpan.FromHours(2), TimeSpan.FromMinutes(5));

        Assert.Equal(5, test.Service.Taken.Count);
        Assert.Equal(5, await test.CountAsync("SELECT count(*) FROM elarion_mails WHERE accepted_at IS NOT NULL"));
        Assert.Empty(test.Undelivered);
    }

    [Fact]
    public async Task Spec0158_FR015_FR020_TwentyFailedAttempts_EndAMailThatNeverLeft_AsFailed() {
        await using var test = await StartAsync();
        test.Service.Always = Fault.NotReached;
        var id = await test.SendAsync();
        await test.PassAsync(TimeSpan.FromHours(80), TimeSpan.FromMinutes(20));

        Assert.Equal(20, test.Service.Requests.Count);
        var info = await test.InfoAsync(id);
        Assert.Equal((MailState.Failed, MailErrorCodes.NotReached), (info.State, info.FailureCode));
        Assert.Contains("Connection refused", info.FailureMessage);
        Assert.Equal((id, MailState.Failed), (Assert.Single(test.Undelivered).MailId, test.Undelivered[0].State));
    }

    [Fact]
    public async Task Spec0158_FR016_AWrongApiKey_HoldsEveryMail_CallsEveryFiveMinutes_AndFailsNone() {
        await using var test = await StartAsync();
        test.Service.AcceptedKey = "another_key";
        for (var number = 0; number < 10; number++) await test.SendAsync(MailTestHost.Invoice($"{number}"));
        await test.PassAsync(TimeSpan.FromHours(1), TimeSpan.FromMinutes(1));

        Assert.InRange(test.Service.Requests.Count, 11, 13);
        var warning = Assert.Single(test.Warnings, static line => line.Contains("invalid_api_key"));
        Assert.DoesNotContain(MailServiceStandIn.ApiKey, warning);
        // No attempt was used up, and none is in doubt.
        Assert.Equal(10, await test.CountAsync("SELECT count(*) FROM elarion_mails WHERE state = 'Waiting' AND in_doubt_since IS NULL"));

        test.Service.AcceptedKey = MailServiceStandIn.ApiKey;
        await test.PassAsync(TimeSpan.FromMinutes(12), TimeSpan.FromMinutes(1));
        Assert.Equal(10, test.Service.Taken.Count);
    }

    [Fact]
    public async Task Spec0158_FR016_ALimit_HoldsTheAccount_AsLongAsTheServiceSays() {
        await using var test = await StartAsync();
        test.Service.Next(Fault.Error(429, "rate_limit_exceeded", TimeSpan.FromSeconds(30)), Fault.Error(429, "daily_quota_exceeded", TimeSpan.FromDays(1)));
        await test.SendAsync(MailTestHost.Invoice("1"));
        await test.SendAsync(MailTestHost.Invoice("2"));
        await test.RunAsync();
        await test.PassAsync(TimeSpan.FromSeconds(29));
        Assert.Single(test.Service.Requests);
        await test.PassAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(2, test.Service.Requests.Count);

        // An hour at most, whatever it asks for.
        await test.PassAsync(TimeSpan.FromMinutes(59));
        Assert.Equal(2, test.Service.Requests.Count);
        await test.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(2, test.Service.Taken.Count);
    }

    [Fact]
    public async Task Spec0158_FR017_AForbiddenMail_WaitsAlone() {
        await using var test = await StartAsync();
        test.Service.Next(Fault.Error(403, "validation_error"));
        var alone = await test.SendAsync(MailTestHost.Invoice("1"));
        var other = await test.SendAsync(MailTestHost.Invoice("2"));
        await test.RunAsync();
        Assert.Equal((MailState.Waiting, MailState.Accepted), (await test.StateAsync(alone), await test.StateAsync(other)));

        await test.PassAsync(TimeSpan.FromMinutes(15));
        Assert.Equal(MailState.Accepted, await test.StateAsync(alone));
    }

    [Fact]
    public async Task Spec0158_FR018_ARefusal_EndsThatMailWithTheServicesCode_AndTheOthersGoOn() {
        await using var test = await StartAsync();
        test.Service.Next(Fault.Error(422, "invalid_attachment"));
        var refused = await test.SendAsync(MailTestHost.Invoice("1"), new MailSendOptions { OnceKey = "invoice/1" });
        var other = await test.SendAsync(MailTestHost.Invoice("2"));
        await test.RunAsync();

        var info = await test.InfoAsync(refused);
        Assert.Equal((MailState.Failed, "invalid_attachment", "The service says invalid_attachment."), (info.State, info.FailureCode, info.FailureMessage));
        Assert.Equal(MailState.Accepted, await test.StateAsync(other));
        var told = Assert.Single(test.Undelivered);
        Assert.Equal((refused, MailState.Failed, "invalid_attachment", "invoice/1"), (told.MailId, told.State, told.FailureCode, told.OnceKey));
        // Someone may send it again.
        Assert.NotNull(Assert.Single(await test.FilesAsync(refused)).Content);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(400)]
    [InlineData(502)]
    [InlineData(302)]
    public async Task Spec0158_FR018_AnAnswerOfSomethingBetween_SaysNothingOfTheMail(int status) {
        await using var test = await StartAsync(new MailTestSetup { IsRelay = true });
        test.Service.Next(Fault.AnswerLost, Fault.Page(status));
        var id = await test.SendAsync();
        await test.RunAsync();
        await test.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal((MailState.Waiting, true), (await test.StateAsync(id), (await test.RowAsync(id))!.InDoubtSince is not null));

        await test.PassAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(MailState.Accepted, await test.StateAsync(id));
        Assert.Single(test.Service.Taken);
    }

    [Fact]
    public async Task Spec0158_FR019_AKeyThatWasUsedForAnotherBody_LeavesTheMailUncertain_AndABusyOneWaits() {
        await using var test = await StartAsync();
        test.Service.Next(Fault.Error(409, "invalid_idempotent_request"), Fault.Error(409, "concurrent_idempotent_requests"));
        var reused = await test.SendAsync(MailTestHost.Invoice("1"));
        var busy = await test.SendAsync(MailTestHost.Invoice("2"));
        await test.RunAsync();
        Assert.Equal((MailState.Uncertain, MailState.Waiting), (await test.StateAsync(reused), await test.StateAsync(busy)));
        Assert.Equal((reused, MailState.Uncertain), (Assert.Single(test.Undelivered).MailId, test.Undelivered[0].State));

        await test.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(MailState.Accepted, await test.StateAsync(busy));
    }

    // ---- Doubt ------------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0158_FR020_ACallWithoutAConnection_LeavesNoDoubt_AndOneThatMayHaveArrivedDoes() {
        await using var test = await StartAsync();
        var id = await test.SendAsync();
        test.Service.Next(Fault.NotReached, Fault.Lost, Fault.NotReached, Fault.Error(429, "rate_limit_exceeded"));
        await test.RunAsync();
        Assert.Null((await test.RowAsync(id))!.InDoubtSince);

        await test.PassAsync(TimeSpan.FromSeconds(30));
        var since = (await test.RowAsync(id))!.InDoubtSince;
        Assert.Equal(test.Now, since);

        // What came before is still open after a call that certainly did not hand it over.
        await test.PassAsync(TimeSpan.FromMinutes(3));
        await test.PassAsync(TimeSpan.FromMinutes(11));
        Assert.Equal((4, since), (test.Service.Requests.Count, (await test.RowAsync(id))!.InDoubtSince));
        await test.PassAsync(TimeSpan.FromMinutes(2));
        Assert.Equal((MailState.Accepted, null), (await test.StateAsync(id), (await test.RowAsync(id))!.InDoubtSince));
    }

    [Fact]
    public async Task Spec0158_FR021_FR024_AtResend_AMailInDoubtFor23Hours_IsUncertain_AndNeverSentAgain() {
        await using var test = await StartAsync();
        test.Service.Always = Fault.AnswerLost;
        var id = await test.SendAsync();
        await test.PassAsync(TimeSpan.FromHours(30), TimeSpan.FromMinutes(10));

        Assert.Equal((MailState.Uncertain, MailErrorCodes.Uncertain), ((await test.InfoAsync(id)).State, (await test.InfoAsync(id)).FailureCode));
        Assert.Single(test.Service.Taken);
        Assert.Equal(MailState.Uncertain, Assert.Single(test.Undelivered).State);
        var calls = test.Service.Requests.Count;
        test.Service.Always = null;
        await test.PassAsync(TimeSpan.FromDays(3), TimeSpan.FromHours(6));
        Assert.Equal(calls, test.Service.Requests.Count);
    }

    [Fact]
    public async Task Spec0158_FR022_ARelayThatIsBackAfterTwoDays_AnswersTheMailItHas() {
        await using var test = await StartAsync(new MailTestSetup { IsRelay = true });
        test.Service.Always = Fault.AnswerLost;
        var id = await test.SendAsync();
        await test.PassAsync(TimeSpan.FromDays(2), TimeSpan.FromMinutes(30));
        Assert.Equal(MailState.Waiting, await test.StateAsync(id));

        test.Service.Always = null;
        await test.PassAsync(TimeSpan.FromHours(6), TimeSpan.FromMinutes(30));
        Assert.Equal(MailState.Accepted, await test.StateAsync(id));
        Assert.Single(test.Service.Taken);
        Assert.Empty(test.Undelivered);
        // FR-014: no sender, and the expiry with every call.
        var send = test.Service.Sends.First();
        Assert.Equal(("https://relay.example/mail/emails", "2026-03-08T08:00:00.000000Z"), (send.Address, send.Text("expires_at")));
        Assert.False(send.Json.TryGetProperty("from", out _));
    }

    [Fact]
    public async Task Spec0158_FR022_ARelay_IsAskedOnceMoreForAMailInDoubt_WhoseTimeIsOver_AndItsRefusalSettlesIt() {
        await using var test = await StartAsync(new MailTestSetup { IsRelay = true });
        var hour = new MailSendOptions { ExpiresAt = test.Now.AddHours(1) };
        test.Service.Next(Fault.AnswerLost);
        var taken = await test.SendAsync(MailTestHost.Invoice("1"), hour);
        await test.RunAsync();
        test.Service.Next(Fault.Lost);
        var lost = await test.SendAsync(MailTestHost.ResetLink(), hour);
        await test.RunAsync();
        test.Service.Always = Fault.NotReached;
        await test.PassAsync(TimeSpan.FromHours(2), TimeSpan.FromMinutes(20));
        Assert.Equal((MailState.Waiting, MailState.Waiting), (await test.StateAsync(taken), await test.StateAsync(lost)));

        test.Service.Always = null;
        await test.PassAsync(TimeSpan.FromHours(3), TimeSpan.FromMinutes(20));
        Assert.Equal((MailState.Accepted, MailState.Expired), (await test.StateAsync(taken), await test.StateAsync(lost)));
        Assert.Equal(lost, Assert.Single(test.Undelivered).MailId);
        Assert.Single(test.Service.Taken);
    }

    [Fact]
    public async Task Spec0158_FR023_FR026_AMailWhoseTimeIsOver_IsExpired_AlsoWhileItsAccountIsHeld_AndTheApplicationIsTold() {
        await using var test = await StartAsync();
        test.Service.Next(Fault.Error(401, "invalid_api_key"));
        await test.SendAsync(MailTestHost.Invoice("1"));
        await test.RunAsync();
        var over = await test.SendAsync(MailTestHost.Invoice("2"), new MailSendOptions { ExpiresAt = test.Now.AddMinutes(2) });
        test.Clock.Advance(TimeSpan.FromMinutes(3));
        await test.Upkeep.ExpireAsync(Ct);

        Assert.Equal((MailState.Expired, MailErrorCodes.Expired), ((await test.InfoAsync(over)).State, (await test.InfoAsync(over)).FailureCode));
        Assert.Equal((over, MailState.Expired), (Assert.Single(test.Undelivered).MailId, test.Undelivered[0].State));
        await test.PassAsync(TimeSpan.FromMinutes(5));
        Assert.Equal("Invoice 1", Assert.Single(test.Service.Taken).Value.Text("subject"));
    }

    [Fact]
    public async Task Spec0158_FR024_AMailInDoubt_IsNotGivenToAnotherAccount() {
        var accounts = new SwitchedAccounts();
        await using var test = await StartAsync(new MailTestSetup { Services = services => services.AddSingleton<IMailAccounts>(accounts) });
        test.Service.Next(Fault.AnswerLost);
        var inDoubt = await test.SendAsync(MailTestHost.Invoice("1"));
        await test.RunAsync();
        // A new key of the same account changes nothing.
        accounts.Current = accounts.Current! with { ApiKey = "rotated" };
        test.Service.AcceptedKey = "rotated";
        await test.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(MailState.Accepted, await test.StateAsync(inDoubt));

        test.Service.Next(Fault.AnswerLost);
        var moved = await test.SendAsync(MailTestHost.Invoice("2"));
        await test.RunAsync();
        accounts.Current = accounts.Current with { Name = "another" };
        await test.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(MailState.Uncertain, await test.StateAsync(moved));
        Assert.Equal(2, test.Service.Taken.Count);
    }

    // ---- Accounts and transports ------------------------------------------------------------------

    [Fact]
    public async Task Spec0158_FR037_FR038_NoAccountRefusesTheEnqueue_AndTheSenderIsThatOfTheEnqueue() {
        var accounts = new SwitchedAccounts();
        await using var test = await StartAsync(new MailTestSetup { Services = services => services.AddSingleton<IMailAccounts>(accounts) });
        var account = accounts.Current!;
        accounts.Current = null;
        Assert.Equal(MailErrorCodes.NoAccount, (await test.EnqueueAsync(MailTestHost.Invoice())).Error.Code);
        accounts.Current = account with { Name = " " };
        Assert.Equal(MailErrorCodes.InvalidAccount, (await test.EnqueueAsync(MailTestHost.Invoice())).Error.Code);

        accounts.Current = account;
        await test.SendAsync();
        // An account that is gone for a while holds its mails back, as a wrong key does.
        accounts.Current = null;
        await test.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Empty(test.Service.Requests);
        accounts.Current = account with { From = "new@acme.example", ReplyTo = "new@acme.example" };
        await test.PassAsync(TimeSpan.FromMinutes(5));
        var send = Assert.Single(test.Service.Sends);
        Assert.Equal(("a@acme.example", null), (send.Text("from"), send.Json.TryGetProperty("reply_to", out _) ? "set" : null));
    }

    [Fact]
    public async Task Spec0158_FR040_ATransportThatKnowsNoKeys_IsNotCalledTwiceForAMailInDoubt() {
        var transport = new KeylessTransport();
        await using var test = await StartAsync(new MailTestSetup {
            Settings = { ["Service"] = null, ["ApiKey"] = null }, Services = services => services.AddSingleton<IMailTransport>(transport)
        });
        var id = await test.SendAsync();
        await test.RunAsync();
        Assert.Equal((MailState.Uncertain, 1), (await test.StateAsync(id), transport.Calls));

        transport.Answers = MailSendResult.Taken(MailReceipt.Final(MailState.Sent));
        var sent = await test.SendAsync();
        await test.RunAsync();
        Assert.Equal((MailState.Sent, 2), (await test.StateAsync(sent), transport.Calls));
        Assert.Null(Assert.Single(await test.FilesAsync(sent)).Content);
    }

    // ---- Privacy ----------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0158_FR045_FR046_SC004_AConfidentialMail_IsStoredEncrypted_AndItsContentIsGoneOnceItWasSent() {
        await using var test = await StartAsync();
        var id = await test.SendAsync(MailTestHost.ResetLink());
        var row = (await test.RowAsync(id))!;
        Assert.Equal((null, null, null), (row.Subject, row.Text, row.Html));
        Assert.DoesNotContain("s3cr3t-l1nk", row.ProtectedContent!.Stored);

        await test.RunAsync();
        Assert.Contains("s3cr3t-l1nk", Assert.Single(test.Service.Sends).Text("text"));
        Assert.Null((await test.RowAsync(id))!.ProtectedContent);
        Assert.DoesNotContain(test.Log, static line => line.Contains("s3cr3t-l1nk"));
        Assert.DoesNotContain(test.Log, static line => line.Contains(MailServiceStandIn.ApiKey));
        Assert.Equal(MailErrorCodes.NotConfidential,
            (await test.EnqueueAsync(MailTestHost.Invoice() with { Confidential = true })).Error.Code);
    }

    [Fact]
    public async Task Spec0158_FR046_AHostThatProtectsNoColumns_KeepsNoConfidentialMail() {
        await using var test = await StartAsync(new MailTestSetup { Protects = false });
        Assert.Equal(MailErrorCodes.NoProtection, (await test.EnqueueAsync(MailTestHost.ResetLink())).Error.Code);
        await test.SendAsync();
    }

    [Fact]
    public async Task Spec0158_FR047_OldMails_AreDeleted_ButNoneThatWaitsOrIsFollowed() {
        await using var test = await StartAsync(new MailTestSetup { Settings = { ["KeepDays"] = "3" } });
        test.Service.Next(Fault.Error(422, "invalid_attachment"));
        var failed = await test.SendAsync(MailTestHost.Invoice("1"));
        var followed = await test.SendAsync(MailTestHost.Invoice("2"));
        var waits = await test.SendAsync(MailTestHost.Invoice("3"), new MailSendOptions { DueAt = test.Now.AddDays(5) });
        await test.RunAsync();
        test.Clock.Advance(TimeSpan.FromDays(4));
        await test.Upkeep.PurgeAsync(Ct);

        Assert.Null(await test.RowAsync(failed));
        Assert.Empty(await test.FilesAsync(failed));
        Assert.Equal((MailState.Accepted, MailState.Waiting), (await test.StateAsync(followed), await test.StateAsync(waits)));
    }

    // ---- Development and tests --------------------------------------------------------------------

    [Fact]
    public async Task Spec0158_FR043_FR044_ACapturedMail_IsKeptForTheTest_WhichSaysWhatTheServiceAnswersNext() {
        await using var test = await StartAsync(new MailTestSetup { Settings = { ["Service"] = "Capture", ["ApiKey"] = null } });
        var support = test.Host.Services.GetRequiredService<IMailTestSupport>();
        var link = await test.SendAsync(MailTestHost.ResetLink());
        await test.RunAsync();
        support.AnswerNext(MailTestAnswer.Bounced("mailbox_full"));
        support.AnswerNext(MailTestAnswer.Complained());
        support.AnswerNext(MailTestAnswer.NoAnswer());
        var bounced = await test.SendAsync();
        await test.RunAsync();
        var spam = await test.SendAsync();
        await test.RunAsync();
        var unanswered = await test.SendAsync();
        await test.RunAsync();

        Assert.Empty(test.Service.Requests);
        var mails = await test.InScopeAsync(services => support.ListAsync(services, Ct));
        Assert.Equal([(link, MailState.Captured), (bounced, MailState.Bounced), (spam, MailState.Delivered), (unanswered, MailState.Waiting)],
            mails.Select(static mail => (mail.Info.Id, mail.Info.State)));
        Assert.Equal(MailTestHost.ResetLink(), mails[0].Mail! with { Attachments = MailTestHost.ResetLink().Attachments, InlineImages = MailTestHost.ResetLink().InlineImages });
        Assert.Equal("%PDF-1.7"u8.ToArray(), Assert.Single(mails[1].Mail!.Attachments).Bytes.ToArray());
        Assert.Equal((bounced, spam), (Assert.Single(test.Undelivered).MailId, Assert.Single(test.Complaints).MailId));
        // Not in Development: the log has no content.
        Assert.DoesNotContain(test.Log, static line => line.Contains("s3cr3t-l1nk"));
    }

    private sealed class SwitchedAccounts : IMailAccounts {
        public MailAccount? Current { get; set; } = new() {
            Service = MailService.Resend, Name = "acme", ApiKey = MailServiceStandIn.ApiKey, From = "a@acme.example"
        };

        public ValueTask<MailAccount?> GetAsync(CancellationToken ct = default) {
            return new ValueTask<MailAccount?>(Current);
        }
    }

    private sealed class KeylessTransport : IMailTransport {
        public int Calls { get; private set; }
        public MailSendResult Answers { get; set; } = MailSendResult.NoAnswer("The connection ended.");
        public TimeSpan? KeyLifetime => TimeSpan.Zero;

        public ValueTask<MailSendResult> SendAsync(MailAccount account, MailToSend mail, CancellationToken ct) {
            Calls++;
            return new ValueTask<MailSendResult>(Answers);
        }
    }
}
