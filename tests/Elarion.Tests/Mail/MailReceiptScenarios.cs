using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Pipeline;
using Elarion.Mail;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Mail;

[Trait("Category", "Integration")]
public sealed class PostgreSqlMailReceiptTests(MailFixture fixture) : MailReceiptScenarios, IClassFixture<MailFixture> {
    private protected override async Task<MailTestHost> StartAsync(MailTestSetup? setup = null) {
        var plan = MailTestHost.Plan(setup ?? new MailTestSetup());
        var host = await fixture.CreateHostAsync(StoreHost.Sql, plan.Configure);
        return new MailTestHost(StoreHostView.Of(host), host, plan.Clock, plan.Service, plan.Log);
    }
}

public sealed class SqliteMailReceiptTests(MailSqliteFixture fixture) : MailReceiptScenarios, IClassFixture<MailSqliteFixture> {
    private protected override async Task<MailTestHost> StartAsync(MailTestSetup? setup = null) {
        var plan = MailTestHost.Plan(setup ?? new MailTestSetup());
        var host = await fixture.CreateHostAsync(StoreHost.Sql, plan.Configure);
        return new MailTestHost(StoreHostView.Of(host), host, plan.Clock, plan.Service, plan.Log);
    }
}

/// <summary>What becomes of a mail that a service took (spec 0158, FR-028 to FR-034), on both databases.</summary>
public abstract class MailReceiptScenarios {
    private protected abstract Task<MailTestHost> StartAsync(MailTestSetup? setup = null);

    [Fact]
    public async Task Spec0158_FR029_AReceipt_IsAskedForAfterTenSeconds_ThenLessAndLess_UntilItIsFinal() {
        await using var test = await StartAsync();
        var id = await test.SendAsync();
        await test.RunAsync();
        var taken = test.Now;
        List<int> minutes = [];
        for (var minute = 0; minute < 60 * 18; minute++) {
            var before = test.Service.Polls.Count();
            await test.PassAsync(TimeSpan.FromMinutes(1));
            if (test.Service.Polls.Count() > before) minutes.Add((int)(test.Now - taken).TotalMinutes);
            if (minute == 0) Assert.Equal(MailState.Sent, await test.StateAsync(id));
        }

        Assert.Equal([1, 6, 36, 156, 516, 876], minutes);
        test.Service.Status[test.Service.Taken.Keys.Single()] = "delivered";
        await test.PassAsync(TimeSpan.FromHours(6));
        var info = await test.InfoAsync(id);
        Assert.Equal((MailState.Delivered, test.Now), (info.State, info.EndedAt));
        Assert.Null(Assert.Single(await test.FilesAsync(id)).Content);
        await test.PassAsync(TimeSpan.FromDays(2), TimeSpan.FromHours(6));
        Assert.Equal(minutes.Count + 1, test.Service.Polls.Count());
        Assert.Empty(test.Undelivered);
    }

    [Fact]
    public async Task Spec0158_FR034_ARelayThatFailsLater_EndsTheMail_AndTheApplicationIsToldOnce() {
        await using var test = await StartAsync(new MailTestSetup { IsRelay = true });
        var failed = await test.SendAsync(MailTestHost.Invoice("1"));
        var sent = await test.SendAsync(MailTestHost.Invoice("2"));
        await test.RunAsync();
        Assert.Equal(MailState.Accepted, await test.StateAsync(failed));
        test.Service.Fails(IdOf(test, "Invoice 1"), "failed", "smtp_550");
        test.Service.Status[IdOf(test, "Invoice 2")] = "providerAccepted";
        await test.PassAsync(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));

        Assert.Equal(("smtp_550", MailState.Failed), ((await test.InfoAsync(failed)).FailureCode, await test.StateAsync(failed)));
        Assert.Equal(MailState.Sent, await test.StateAsync(sent));
        Assert.Equal((failed, MailState.Failed, "smtp_550"), (test.Undelivered.Single().MailId, test.Undelivered[0].State, test.Undelivered[0].FailureCode));
        // The files stay with the one that can be sent again.
        Assert.NotNull(Assert.Single(await test.FilesAsync(failed)).Content);
        Assert.Null(Assert.Single(await test.FilesAsync(sent)).Content);
    }

    [Fact]
    public async Task Spec0158_FR033_FR034_ARelayThatDoesNotKnow_IsAskedAgain_AndWhatItFindsOutIsNoSecondEvent() {
        await using var test = await StartAsync(new MailTestSetup { IsRelay = true });
        var id = await test.SendAsync();
        await test.RunAsync();
        test.Service.Fails(IdOf(test, "Invoice 17"), "uncertain", "no_final_reply");
        await test.PassAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((MailState.Uncertain, "no_final_reply"), (await test.StateAsync(id), (await test.InfoAsync(id)).FailureCode));
        await test.PassAsync(TimeSpan.FromDays(1), TimeSpan.FromHours(6));
        Assert.Single(test.Undelivered);

        test.Service.Status[IdOf(test, "Invoice 17")] = "providerAccepted";
        await test.PassAsync(TimeSpan.FromHours(6));
        Assert.Equal(MailState.Sent, await test.StateAsync(id));
        Assert.Single(test.Undelivered);
        Assert.Single(test.Service.Taken);
    }

    [Fact]
    public async Task Spec0158_FR033_OldNews_ChangesNothing() {
        await using var test = await StartAsync();
        var id = await test.SendAsync();
        await test.RunAsync();
        foreach (var (state, expected) in new[] {
                     (MailState.Delivered, MailState.Delivered), (MailState.Sent, MailState.Delivered), (MailState.Accepted, MailState.Delivered),
                     (MailState.Bounced, MailState.Bounced), (MailState.Failed, MailState.Bounced), (MailState.Delivered, MailState.Bounced)
                 }) {
            await test.InScopeAsync(async services => {
                await using var work = await services.GetRequiredService<IUnitOfWork>()
                    .BeginAsync(UnitOfWorkOptions.Default, TestContext.Current.CancellationToken);
                await services.GetRequiredService<MailRecords>()
                    .ApplyReceiptAsync(id, new MailReceipt { State = state, IsFinal = false }, TestContext.Current.CancellationToken);
                await work.CommitAsync(TestContext.Current.CancellationToken);
                return true;
            });
            Assert.Equal(expected, await test.StateAsync(id));
        }

        Assert.Equal(MailState.Bounced, Assert.Single(test.Undelivered).State);
    }

    [Fact]
    public async Task Spec0158_FR030_ReceiptsThatCannotBeRead_ChangeNoMail_AndAfterEightDaysTheRecordSaysWhy() {
        await using var test = await StartAsync();
        test.Service.During = request => {
            if (request.Method == HttpMethod.Post) return Task.CompletedTask;
            test.Service.Always = Fault.Error(401, "restricted_api_key");
            return Task.CompletedTask;
        };
        var id = await test.SendAsync();
        await test.RunAsync();
        test.Service.Always = Fault.Error(401, "restricted_api_key");
        await test.PassAsync(TimeSpan.FromDays(9), TimeSpan.FromHours(2));

        var row = (await test.RowAsync(id))!;
        Assert.Equal((MailState.Accepted, true), (row.State, row.FollowEndedAt is not null));
        Assert.Contains("restricted_api_key", row.FollowProblem);
        Assert.InRange((row.FollowEndedAt!.Value - row.AcceptedAt!.Value).TotalDays, 7.9, 8.2);
        // Once a day at most would do; what matters is that it names the setting.
        Assert.Contains(test.Warnings, static line => line.Contains("Receipts") && line.Contains("None"));
        Assert.Empty(test.Undelivered);
        // Another mail is sent while the receipts of the account rest.
        test.Service.Always = null;
        var other = await test.SendAsync(MailTestHost.Invoice("18"));
        await test.RunAsync();
        Assert.Equal(MailState.Accepted, await test.StateAsync(other));
    }

    [Fact]
    public async Task Spec0158_FR028_WithoutReceipts_NobodyAsks_AndTheMailStaysAccepted() {
        await using var test = await StartAsync(new MailTestSetup { Settings = { ["Receipts"] = "None" } });
        var id = await test.SendAsync();
        await test.PassAsync(TimeSpan.FromDays(1), TimeSpan.FromHours(6));

        Assert.Empty(test.Service.Polls);
        Assert.Equal(MailState.Accepted, await test.StateAsync(id));
        Assert.Null(Assert.Single(await test.FilesAsync(id)).Content);
    }

    [Fact]
    public async Task Spec0158_FR031_AnAccountWithWebhooks_InAHostThatTakesNone_IsAskedInstead_AndTheLogSaysIt() {
        await using var test = await StartAsync(new MailTestSetup { Services = static services => services.AddScoped<IMailAccounts, AccountWithWebhooks>() });
        var id = await test.SendAsync();
        await test.SendAsync(MailTestHost.Invoice("18"));
        await test.RunAsync();
        test.Service.Status[IdOf(test, "Invoice 17")] = "bounced";
        await test.PassAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(MailState.Bounced, await test.StateAsync(id));
        // Once, and not for each mail.
        Assert.Contains("Receipts to Webhook", Assert.Single(test.Warnings, static line => line.Contains("takes none from Resend")));
    }

    [Fact]
    public async Task Spec0158_FR035_APollThatSeesAComplaint_NotesIt_AndTellsNobody() {
        await using var test = await StartAsync();
        var id = await test.SendAsync();
        await test.RunAsync();
        test.Service.Status[test.Service.Taken.Keys.Single()] = "complained";
        await test.PassAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((MailState.Delivered, test.Now), (await test.StateAsync(id), (await test.RowAsync(id))!.ComplainedAt));
        // An application that waited for the event would miss nearly all of them: a poll ends with the delivery.
        Assert.Empty(test.Complaints);
    }

    private sealed class AccountWithWebhooks : IMailAccounts {
        public ValueTask<MailAccount?> GetAsync(CancellationToken ct = default) {
            return new ValueTask<MailAccount?>(new MailAccount {
                Service = MailService.Resend, Name = "acme", ApiKey = MailServiceStandIn.ApiKey, From = "a@acme.example", Receipts = MailReceipts.Webhook
            });
        }
    }

    private static string IdOf(MailTestHost test, string subject) {
        return test.Service.Taken.Single(taken => taken.Value.Text("subject") == subject).Key;
    }
}
