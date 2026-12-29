using System.Text.Json;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Webhooks;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Webhooks;

/// <summary>An event from its publish to the server of the customer (spec 0159), in an application without tenants.</summary>
[Trait("Category", "Integration")]
public sealed class WebhookDeliveryTests(WebhookFixture fixture) : IClassFixture<WebhookFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<WebhookTestHost> StartAsync(Action<IServiceCollection>? configure = null) {
        return WebhookTestHost.StartAsync(fixture, configure);
    }

    // ---- Publish ----------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0159_FR003_FR005_FR012_AnEvent_ReachesEachEndpointThatChoseIt_SignedWithItsSecret() {
        await using var test = await StartAsync();
        var acme = await test.AddAsync("acme.example", "invoice.paid", "client.renamed");
        var globex = await test.AddAsync("globex.example");
        await test.AddAsync("other.example", "client.renamed");

        await test.PublishAsync();
        await test.RunAsync();

        Assert.Empty(test.Servers.At("other.example"));
        var first = Assert.Single(test.Servers.At("acme.example"));
        var second = Assert.Single(test.Servers.At("globex.example"));
        Assert.True(first.IsSignedBy(acme.Secret));
        Assert.False(first.IsSignedBy(globex.Secret));
        Assert.True(second.IsSignedBy(globex.Secret));
        Assert.Equal((first.Id, first.Body), (second.Id, second.Body));
        Assert.Equal(test.Now.ToUnixTimeSeconds(), first.Time);
        Assert.Equal("""
                     {"type":"invoice.paid","timestamp":"2026-03-02T08:00:00Z","data":{"invoiceId":"0193f2c4-7a31-7c55-9d0e-6b1f4f0a2b11","number":"17","paidAt":"2026-03-01T12:00:00+00:00"}}
                     """, first.Body);
        var delivery = Assert.Single(await test.DeliveriesAsync(acme.Endpoint.Id));
        Assert.Equal((WebhookDeliveryState.Delivered, 1, 200, test.Now), (delivery.State, delivery.Attempts, delivery.LastStatus, delivery.DeliveredAt));
        Assert.Equal(test.Now, (await test.EndpointAsync(acme.Endpoint.Id)).LastSuccessAt);
    }

    [Fact]
    public async Task Spec0159_FR003_AnEvent_IsWrittenWithTheCommand_GoneWithItsRollback_AndNotAtAllWithoutAnEndpoint() {
        await using var test = await StartAsync();
        await test.PublishAsync();
        Assert.Equal(0, await test.CountAsync("SELECT count(*) FROM elarion_webhook_events"));

        await test.AddAsync("acme.example");
        await test.InScopeAsync(async services => {
            await using var work = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            await services.GetRequiredService<IWebhookPublisher>().PublishAsync(WebhookTestHost.Paid(), Ct);
        });
        await test.RunAsync();
        Assert.Empty(test.Servers.All);
        Assert.Equal(0, await test.CountAsync("SELECT count(*) FROM elarion_webhook_events"));
    }

    [Fact]
    public async Task Spec0159_FR005_ABodyAbove64KB_IsRefusedAtThePublish_AlsoWithoutAnEndpoint() {
        await using var test = await StartAsync();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => test.PublishAsync(new string('x', 64 * 1024)));
        Assert.Contains("Send the ids", refused.Message);

        await test.AddAsync("acme.example");
        await test.PublishAsync(new string('x', 60 * 1024));
        await test.RunAsync();
        Assert.Single(test.Servers.All);
    }

    [Fact]
    public async Task Spec0159_FR006_AnEventOfNoModule_CannotBePublished() {
        await using var test = await StartAsync();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => test.InScopeAsync(services =>
            services.GetRequiredService<IWebhookPublisher>().PublishAsync(new Undeclared(), Ct).AsTask()));
        Assert.Contains("no webhook event of a module that is switched on", refused.Message);
    }

    private sealed record Undeclared : IWebhookEvent;

    [Fact]
    public async Task Spec0159_FR006_AnEventWhoseModuleIsOff_WaitsAnHourForARollout_AndIsThenSkipped() {
        await using var test = await StartAsync();
        var acme = await test.AddAsync("acme.example");
        await test.PublishAsync();
        await test.ExecuteAsync("UPDATE elarion_webhook_events SET type = 'module.gone'");
        await test.ExecuteAsync("UPDATE elarion_webhook_endpoints SET event_types = '{module.gone}'");

        await test.PassAsync(TimeSpan.FromMinutes(50), TimeSpan.FromMinutes(5));
        Assert.Equal((WebhookDeliveryState.Waiting, 0), await StateAsync(test, acme));
        await test.PassAsync(TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(5));
        Assert.Equal((WebhookDeliveryState.Skipped, 0), await StateAsync(test, acme));
        Assert.Empty(test.Servers.All);
    }

    // ---- Attempts ---------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0159_FR012_FR014_AnEndpointThatRefuses_GetsTenAttemptsWithOneId_OverThreeDays() {
        await using var test = await StartAsync();
        test.Servers.Always("acme.example", new WebhookBehavior(400));
        var acme = await test.AddAsync("acme.example");
        await test.PublishAsync();
        await test.RunAsync();
        await test.PassAsync(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(1));
        await test.PassAsync(TimeSpan.FromHours(100), TimeSpan.FromMinutes(3));

        var calls = test.Servers.All;
        Assert.Equal(10, calls.Count);
        Assert.Single(calls.Select(static call => (call.Id, call.Body)).Distinct());
        Assert.All(calls, call => Assert.True(call.IsSignedBy(acme.Secret)));
        Assert.All(calls, static call => Assert.Equal(call.At.ToUnixTimeSeconds(), call.Time));
        double[] minutes = [5 / 60d, 5, 30, 120, 300, 600, 840, 1200, 1440];
        Assert.All(calls.Zip(calls.Skip(1)).Zip(minutes), static pair => {
            var waited = (pair.First.Second.At - pair.First.First.At).TotalMinutes;
            // Up to a tenth more, and the step of the test's clock.
            Assert.InRange(waited, pair.Second, pair.Second * 1.1 + 3);
        });
        Assert.Equal((WebhookDeliveryState.Failed, 10), await StateAsync(test, acme));
        // It answered, so it did not rest; and three days are no five.
        Assert.Equal((WebhookEndpointState.Enabled, 0), (await test.EndpointAsync(acme.Endpoint.Id)) is var row ? (row.State, row.Failures) : default);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task Spec0159_FR013_OnlyA2xx_IsASuccess(int status) {
        await using var test = await StartAsync();
        test.Servers.Next("acme.example", new WebhookBehavior(status), new WebhookBehavior(204));
        var acme = await test.AddAsync("acme.example");
        await test.PublishAsync();
        await test.RunAsync();
        Assert.Equal((WebhookDeliveryState.Waiting, 1), await StateAsync(test, acme));
        Assert.Equal(status, (await test.DeliveriesAsync(acme.Endpoint.Id))[0].LastStatus);

        await test.PassAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((WebhookDeliveryState.Delivered, 2), await StateAsync(test, acme));
        var row = await test.EndpointAsync(acme.Endpoint.Id);
        Assert.Equal((null, null, 0), (row.FailingSince, row.LastFailureAt, row.Failures));
    }

    [Fact]
    public async Task Spec0159_FR013_FR030_ACallWithoutAnAnswerIn15Seconds_IsAProblemOfTime() {
        await using var test = await StartAsync();
        test.Servers.Next("acme.example", new WebhookBehavior { Takes = TimeSpan.FromSeconds(16) });
        var acme = await test.AddAsync("acme.example");
        await test.PublishAsync();
        await test.RunAsync();

        var delivery = Assert.Single(await test.DeliveriesAsync(acme.Endpoint.Id));
        Assert.Equal((null, WebhookProblem.Time), (delivery.LastStatus, delivery.LastProblem));
        Assert.InRange(delivery.LastDurationMs!.Value, 15_000, 17_000);
        // Nothing an answer says is kept anywhere.
        test.Servers.Always("acme.example", new WebhookBehavior(500));
        await test.PassAsync(TimeSpan.FromHours(1), TimeSpan.FromMinutes(5));
        Assert.DoesNotContain(test.Log, static line => line.Contains("nobody may read"));
    }

    // ---- The rest ---------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0159_FR016_FR017_AnEndpointThatIsAway_RestsLongerEachTime_AndNoDeliveryUsesUpAnAttemptMeanwhile() {
        await using var test = await StartAsync();
        test.Servers.Always("acme.example", WebhookBehavior.NoConnection);
        var acme = await test.AddAsync("acme.example");
        for (var number = 0; number < 200; number++) await test.PublishAsync($"{number}");
        await test.RunAsync();
        await test.PassAsync(TimeSpan.FromHours(1), TimeSpan.FromSeconds(5));

        var calls = test.Servers.All;
        Assert.InRange(calls.Count, 15, 20);
        Assert.Equal([5, 10, 20, 40, 80, 160], calls.Zip(calls.Skip(1)).Take(6).Select(static pair => (int)(pair.Second.At - pair.First.At).TotalSeconds));
        Assert.Equal(calls.Count, (await test.DeliveriesAsync(acme.Endpoint.Id)).Sum(static delivery => delivery.Attempts));

        test.Servers.Always("acme.example", new WebhookBehavior());
        await test.PassAsync(TimeSpan.FromHours(4), TimeSpan.FromMinutes(5));
        Assert.All(await test.DeliveriesAsync(acme.Endpoint.Id), static delivery => Assert.Equal(WebhookDeliveryState.Delivered, delivery.State));
        Assert.Equal(200, test.Servers.All.Select(static call => call.Id).Distinct().Count());
    }

    [Fact]
    public async Task Spec0159_FR014_FR016_A429_RestsAsLongAsTheServerSays_AndUsesUpNoAttempt() {
        await using var test = await StartAsync();
        test.Servers.Next("acme.example", new WebhookBehavior(429) { RetryAfter = TimeSpan.FromSeconds(120) },
            new WebhookBehavior(429) { RetryAfter = TimeSpan.FromDays(2) });
        var acme = await test.AddAsync("acme.example");
        await test.PublishAsync("1");
        await test.PublishAsync("2");
        await test.RunAsync();
        await test.PassAsync(TimeSpan.FromSeconds(119));
        Assert.Single(test.Servers.All);
        Assert.All(await test.DeliveriesAsync(acme.Endpoint.Id), static delivery => Assert.Equal((WebhookDeliveryState.Waiting, 0), (delivery.State, delivery.Attempts)));

        await test.PassAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, test.Servers.All.Count);
        // Two days are an hour.
        await test.PassAsync(TimeSpan.FromMinutes(59));
        Assert.Equal(2, test.Servers.All.Count);
        await test.PassAsync(TimeSpan.FromMinutes(2));
        Assert.All(await test.DeliveriesAsync(acme.Endpoint.Id), static delivery => Assert.Equal((WebhookDeliveryState.Delivered, 1), (delivery.State, delivery.Attempts)));
    }

    [Fact]
    public async Task Spec0159_FR016_ASlowEndpoint_RestsThreeTimesAsLong_AlsoAfterASuccess() {
        await using var test = await StartAsync();
        test.Servers.Always("acme.example", new WebhookBehavior { Takes = TimeSpan.FromSeconds(10) });
        test.Servers.Always("globex.example", new WebhookBehavior { Takes = TimeSpan.FromSeconds(1) });
        await test.AddAsync("acme.example");
        await test.AddAsync("globex.example");
        await test.PublishAsync("1");
        await test.PublishAsync("2");
        await test.RunAsync();
        Assert.Single(test.Servers.At("acme.example"));
        Assert.Equal(2, test.Servers.At("globex.example").Count);

        // The two calls to the other server took two seconds, before or after the slow one.
        await test.PassAsync(TimeSpan.FromSeconds(27));
        Assert.Single(test.Servers.At("acme.example"));
        await test.PassAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(2, test.Servers.At("acme.example").Count);
    }

    // ---- The end of an endpoint -------------------------------------------------------------------

    [Fact]
    public async Task Spec0159_FR019_FR020_FR021_A410_SwitchesTheEndpointOff_TellsItOnce_AndSkipsTheRest() {
        await using var test = await StartAsync();
        test.Servers.Next("acme.example", new WebhookBehavior(410));
        var acme = await test.AddAsync("acme.example");
        await test.PublishAsync("1");
        await test.PublishAsync("2");
        await test.RunAsync();
        await test.PublishAsync("3");
        await test.PassAsync(TimeSpan.FromHours(1), TimeSpan.FromMinutes(5));

        Assert.Single(test.Servers.All);
        var row = await test.EndpointAsync(acme.Endpoint.Id);
        Assert.Equal((WebhookEndpointState.Disabled, WebhookDisabledReason.Gone, 2), (row.State, row.StateReason, row.Version));
        Assert.Equal(new WebhookEndpointDisabled { EndpointId = row.Id, Url = "https://acme.example/hook", Reason = WebhookDisabledReason.Gone },
            Assert.Single(test.Disabled));
        Assert.Equal([WebhookDeliveryState.Failed, WebhookDeliveryState.Skipped, WebhookDeliveryState.Skipped],
            (await test.DeliveriesAsync(acme.Endpoint.Id)).Select(static delivery => delivery.State));
        Assert.Equal(0, await test.CountAsync("SELECT count(*) FROM elarion_queue_messages"));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(404)]
    [InlineData(429)]
    public async Task Spec0159_FR019_FiveDaysWithoutASuccess_SwitchTheEndpointOff_Once(int status) {
        await using var test = await StartAsync();
        test.Servers.Always("acme.example", new WebhookBehavior(status));
        var acme = await test.AddAsync("acme.example");
        // One event a day is enough.
        for (var day = 0; day < 7; day++) {
            await test.PublishAsync($"{day}");
            await test.PassAsync(TimeSpan.FromDays(1), TimeSpan.FromMinutes(30));
        }

        var row = await test.EndpointAsync(acme.Endpoint.Id);
        Assert.Equal((WebhookEndpointState.Disabled, WebhookDisabledReason.Failing), (row.State, row.StateReason));
        Assert.InRange(row.StateAt - acme.Endpoint.CreatedAt, TimeSpan.FromDays(5), TimeSpan.FromDays(6.2));
        Assert.Equal(WebhookDisabledReason.Failing, Assert.Single(test.Disabled).Reason);
        Assert.All(test.Servers.All, call => Assert.True(call.At <= row.StateAt));
    }

    [Fact]
    public async Task Spec0159_FR019_AnEndpointThatFailedLastWeek_AndFailsAgain_StaysOn() {
        await using var test = await StartAsync();
        var acme = await test.AddAsync("acme.example");
        for (var week = 0; week < 3; week++) {
            // The three days of its attempts end without a success, and then it is quiet.
            test.Servers.Always("acme.example", new WebhookBehavior(500));
            await test.PublishAsync($"{week}");
            await test.PassAsync(TimeSpan.FromDays(7), TimeSpan.FromMinutes(30));
        }

        Assert.Equal(WebhookEndpointState.Enabled, (await test.EndpointAsync(acme.Endpoint.Id)).State);
        Assert.Empty(test.Disabled);
        Assert.All(await test.DeliveriesAsync(acme.Endpoint.Id), static delivery => Assert.Equal((WebhookDeliveryState.Failed, 10), (delivery.State, delivery.Attempts)));
    }

    // ---- Changes of an endpoint while deliveries wait ---------------------------------------------

    [Fact]
    public async Task Spec0159_FR011_AfterAChangeOfTheSecret_BothSignForADay_TheNewOneFirst_AndNeverThree() {
        await using var test = await StartAsync();
        var first = await test.AddAsync("acme.example");
        var second = await RotateAsync(test, first.Endpoint.Id);
        Assert.NotEqual(first.Secret, second);
        await SendOneAsync();
        var both = test.Servers.All[^1];
        Assert.Equal(2, both.Signature.Split(' ').Length);
        Assert.Equal(new StandardWebhooks.Webhook(second).Sign(both.Id, DateTimeOffset.FromUnixTimeSeconds(both.Time), both.Body), both.Signature.Split(' ')[0]);
        Assert.True(both.IsSignedBy(first.Secret));

        var third = await RotateAsync(test, first.Endpoint.Id);
        await SendOneAsync();
        Assert.Equal((false, true, true), Signs(test.Servers.All[^1]));

        test.Clock.Advance(TimeSpan.FromHours(24));
        await SendOneAsync();
        Assert.Equal((false, false, true), Signs(test.Servers.All[^1]));

        (bool, bool, bool) Signs(WebhookRequest request) {
            return (request.IsSignedBy(first.Secret), request.IsSignedBy(second), request.IsSignedBy(third));
        }

        async Task SendOneAsync() {
            await test.PublishAsync();
            await test.RunAsync();
        }
    }

    [Fact]
    public async Task Spec0159_FR010_TheSecret_Is32RandomBytes_AndStoredEncrypted() {
        await using var test = await StartAsync();
        var acme = await test.AddAsync("acme.example");
        Assert.StartsWith("whsec_", acme.Secret);
        Assert.Equal(32, Convert.FromBase64String(acme.Secret[6..]).Length);
        await RotateAsync(test, acme.Endpoint.Id);
        Assert.Equal(0, await test.CountAsync("SELECT count(*) FROM elarion_webhook_endpoints WHERE secret LIKE '%whsec_%' OR previous_secret LIKE '%whsec_%'"));
        Assert.DoesNotContain(test.Log, line => line.Contains(acme.Secret[6..]));
    }

    [Fact]
    public async Task Spec0159_FR021_ADeliveryOfATypeTheEndpointGaveUp_IsSkipped_AndDoesNotGoToItsNewUrl() {
        await using var test = await StartAsync();
        var acme = await test.AddAsync("acme.example", "invoice.paid", "client.renamed");
        test.Servers.Always("acme.example", WebhookBehavior.NoConnection);
        await test.PublishAsync();
        await test.RunAsync();
        var changed = await test.InScopeAsync(async services => {
            var endpoints = services.GetRequiredService<WebhookEndpoints>();
            return await endpoints.UpdateAsync((await endpoints.FindAsync(acme.Endpoint.Id, Ct))!,
                new WebhookEndpointInput("https://elsewhere.example/hook", "Elsewhere", ["client.renamed"]), Ct);
        });
        Assert.True(changed.IsSuccess);

        await test.PassAsync(TimeSpan.FromMinutes(1));
        Assert.Empty(test.Servers.At("elsewhere.example"));
        Assert.Equal((WebhookDeliveryState.Skipped, 1), await StateAsync(test, acme));
    }

    [Fact]
    public async Task Spec0159_FR021_AnEndpointThatWasSwitchedOff_GetsNothing_AndOneThatIsOnAgainGetsTheNextAtOnce() {
        await using var test = await StartAsync();
        var acme = await test.AddAsync("acme.example");
        test.Servers.Always("acme.example", new WebhookBehavior(503) { RetryAfter = TimeSpan.FromHours(1) });
        await test.PublishAsync("1");
        await test.RunAsync();
        await test.InScopeAsync(services => services.GetRequiredService<WebhookEndpoints>().DisableAsync(acme.Endpoint.Id, Ct));
        await test.PublishAsync("2");
        var enabled = await test.InScopeAsync(async services => {
            var endpoints = services.GetRequiredService<WebhookEndpoints>();
            return await endpoints.EnableAsync((await endpoints.FindAsync(acme.Endpoint.Id, Ct))!, Ct);
        });
        Assert.Equal((WebhookEndpointState.Enabled, null, 0, null), (enabled.Value.State, enabled.Value.StateReason, enabled.Value.Failures, enabled.Value.FailingSince));

        test.Servers.Always("acme.example", new WebhookBehavior());
        await test.PublishAsync("3");
        await test.RunAsync();
        Assert.Equal([WebhookDeliveryState.Waiting, WebhookDeliveryState.Skipped, WebhookDeliveryState.Delivered],
            (await test.DeliveriesAsync(acme.Endpoint.Id)).Select(static delivery => delivery.State));
        Assert.Empty(test.Disabled);
    }

    [Fact]
    public async Task Spec0159_FR024_ADeletedEndpoint_HasNoDeliveries_AndGetsNothing_AlsoWhenItIsDeletedDuringACall() {
        await using var test = await StartAsync();
        test.Servers.Always("acme.example", WebhookBehavior.NoConnection);
        var acme = await test.AddAsync("acme.example");
        var globex = await test.AddAsync("globex.example");
        await test.PublishAsync("1");
        await test.PublishAsync("2");
        test.Servers.During = async request => {
            if (request.Host == "acme.example") await DeleteAsync(test, acme.Endpoint.Id);
        };
        await test.RunAsync();
        await test.PassAsync(TimeSpan.FromHours(1), TimeSpan.FromMinutes(5));

        Assert.Single(test.Servers.At("acme.example"));
        Assert.Empty(await test.DeliveriesAsync(acme.Endpoint.Id));
        Assert.Equal(2, (await test.DeliveriesAsync(globex.Endpoint.Id)).Count(static delivery => delivery.State == WebhookDeliveryState.Delivered));
        Assert.Equal(0, await test.CountAsync("SELECT count(*) FROM elarion_queue_messages"));
    }

    [Fact]
    public async Task Spec0159_FR024_APublishAtTheMomentOfTheDeletion_DoesNotFail_AndLeavesNothing() {
        await using var test = await StartAsync();
        var acme = await test.AddAsync("acme.example");
        await test.InScopeAsync(async services => {
            await using var work = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            await services.GetRequiredService<IWebhookPublisher>().PublishAsync(WebhookTestHost.Paid(), Ct);
            await DeleteAsync(test, acme.Endpoint.Id);
            await work.CommitAsync(Ct);
        });
        Assert.Single(await test.DeliveriesAsync(acme.Endpoint.Id));

        await test.RunAsync();
        Assert.Empty(await test.DeliveriesAsync(acme.Endpoint.Id));
        Assert.Empty(test.Servers.All);
    }

    // ---- A process that dies ----------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0159_SC005_AProcessThatDiesDuringTheCall_SendsTheEventAgain_UnderOneId(bool answered) {
        await using var test = await StartAsync();
        var acme = await test.AddAsync("acme.example");
        await test.PublishAsync();
        // The worker is gone before it stored anything: another one has the message now.
        test.Servers.During = async _ => {
            test.Servers.During = null;
            await test.ExecuteAsync("UPDATE elarion_queue_messages SET state = 'waiting', worker_id = NULL, losses = losses + 1");
        };
        if (!answered) test.Servers.Next("acme.example", WebhookBehavior.NoConnection);
        await test.RunAsync();

        Assert.Equal(2, test.Servers.All.Count);
        Assert.Single(test.Servers.All.Select(static call => (call.Id, call.Body)).Distinct());
        Assert.Equal(WebhookDeliveryState.Delivered, Assert.Single(await test.DeliveriesAsync(acme.Endpoint.Id)).State);
        // What the run learned that lost its message is nobody's.
        Assert.Equal(0, (await test.EndpointAsync(acme.Endpoint.Id)).Failures);
    }

    [Fact]
    public async Task Spec0159_FR021_AMessageThatAnOperatorTookOut_LeavesNoDeliveryThatWaits() {
        await using var test = await StartAsync();
        var acme = await test.AddAsync("acme.example");
        await test.PublishAsync();
        var id = (await test.DeliveriesAsync(acme.Endpoint.Id))[0].Id;
        await test.InScopeAsync(services => services.GetRequiredService<IQueueStore>().CancelAsync(id, Ct).AsTask());
        Assert.Equal((WebhookDeliveryState.Skipped, 0), await StateAsync(test, acme));
    }

    // ---- Upkeep -----------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0159_FR025_OldEventsAndDeliveries_AreDeleted_ButNoneThatWaits() {
        await using var test = await StartAsync();
        var acme = await test.AddAsync("acme.example");
        await test.PublishAsync("1");
        await test.RunAsync();
        test.Clock.Advance(TimeSpan.FromDays(29));
        await test.PublishAsync("2");
        await RotateAsync(test, acme.Endpoint.Id);
        await UpkeepAsync();
        Assert.Equal(2, await test.CountAsync("SELECT count(*) FROM elarion_webhook_events"));

        test.Clock.Advance(TimeSpan.FromDays(2));
        await UpkeepAsync();
        Assert.Equal(1, await test.CountAsync("SELECT count(*) FROM elarion_webhook_events"));
        Assert.Equal(WebhookDeliveryState.Waiting, Assert.Single(await test.DeliveriesAsync(acme.Endpoint.Id)).State);
        Assert.Null((await test.EndpointAsync(acme.Endpoint.Id)).PreviousSecret);

        // One that waits still, a month after its message is lost.
        test.Clock.Advance(TimeSpan.FromDays(40));
        await UpkeepAsync();
        Assert.Empty(await test.DeliveriesAsync(acme.Endpoint.Id));
        Assert.Equal(0, await test.CountAsync("SELECT count(*) FROM elarion_webhook_events"));

        Task UpkeepAsync() {
            return test.Host.Services.GetRequiredService<WebhookUpkeep>().RunAsync(Ct);
        }
    }

    [Fact]
    public async Task Spec0159_FR024_WhatAPublishWroteForADeletedEndpointThatWasOff_IsRemovedByTheUpkeep() {
        await using var test = await StartAsync();
        var acme = await test.AddAsync("acme.example");
        await test.InScopeAsync(services => services.GetRequiredService<WebhookEndpoints>().DisableAsync(acme.Endpoint.Id, Ct));
        await test.PublishAsync();
        await test.ExecuteAsync("DELETE FROM elarion_webhook_endpoints");
        await test.Host.Services.GetRequiredService<WebhookUpkeep>().RunAsync(Ct);
        Assert.Single(await test.DeliveriesAsync(acme.Endpoint.Id));

        test.Clock.Advance(TimeSpan.FromHours(2));
        await test.Host.Services.GetRequiredService<WebhookUpkeep>().RunAsync(Ct);
        Assert.Empty(await test.DeliveriesAsync(acme.Endpoint.Id));
    }

    // ---- Helpers ----------------------------------------------------------------------------------

    private static async Task<(WebhookDeliveryState, int)> StateAsync(WebhookTestHost test, WebhookEndpointWithSecret endpoint) {
        var delivery = Assert.Single(await test.DeliveriesAsync(endpoint.Endpoint.Id));
        return (delivery.State, delivery.Attempts);
    }

    private static async Task<string> RotateAsync(WebhookTestHost test, Guid id) {
        return await test.InScopeAsync(async services => {
            var endpoints = services.GetRequiredService<WebhookEndpoints>();
            return (await endpoints.RotateSecretAsync((await endpoints.FindAsync(id, Ct))!, Ct)).Value.Secret;
        });
    }

    private static Task<bool> DeleteAsync(WebhookTestHost test, Guid id) {
        return test.InScopeAsync(services => services.GetRequiredService<WebhookEndpoints>().DeleteAsync(id, Ct));
    }
}
