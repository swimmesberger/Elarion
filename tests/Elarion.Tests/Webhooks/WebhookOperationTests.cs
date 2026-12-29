using System.Reflection;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Webhooks;
using Elarion.Tests.Authorization;
using Elarion.Tests.Jobs;
using Elarion.Tests.MultiTenancy;
using Elarion.Webhooks;
using Elarion.Webhooks.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using WebhookSets = Elarion.Webhooks.ElarionPermissionSets.Webhooks;

namespace Elarion.Tests.Webhooks;

/// <summary>
/// The operations of the module Webhooks (spec 0159, FR-007 to FR-009, FR-022, FR-023 and FR-033 to FR-037), each through its pipeline, so the
/// permission and the audit record are those of a host.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WebhookOperationTests(WebhookFixture fixture) : IClassFixture<WebhookFixture> {
    /// <summary>May operate webhooks and read invoices.</summary>
    private const string Office = "office";

    /// <summary>May operate webhooks, and may not read invoices.</summary>
    private const string Technician = "technician";

    /// <summary>May look at webhooks only.</summary>
    private const string Viewer = "viewer";

    /// <summary>The office of the whole application: may do what <see cref="Office"/> may, for every tenant and from none.</summary>
    private const string Application = "application";

    // FR-009: what lets an event out asks for the permissions of the event, and what keeps it in does not.
    private static readonly string[] LetsOut = [
        WebhooksModule.CreateEndpoint, WebhooksModule.UpdateEndpoint, WebhooksModule.EnableEndpoint, WebhooksModule.RotateSecret,
        WebhooksModule.ReplayEndpoint, WebhooksModule.ReplayDelivery
    ];

    private static readonly string[] KeepsIn = [WebhooksModule.DisableEndpoint, WebhooksModule.DeleteEndpoint, WebhooksModule.TestEndpoint];

    private static readonly string[] Reads = [
        WebhooksModule.ListEventTypes, WebhooksModule.ListEndpoints, WebhooksModule.GetEndpoint, WebhooksModule.ListDeliveries, WebhooksModule.GetDelivery
    ];

    private readonly RecordingAuditTrail _trail = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0159_FR033_FR034_EveryOperation_HasAPermission_AndIsSaidToLetAnEventOutOrNot() {
        await using var test = await ComposeAsync();
        var module = test.Host.Services.GetRequiredService<IPermissionCatalog>().Modules.Single(static module => module.Module == "Webhooks");
        var operations = typeof(WebhooksModule).Assembly.GetTypes().Select(static type => (Type: type, Operation: type.GetCustomAttribute<OperationAttribute>()))
            .Where(static found => found.Operation is not null).ToArray();

        // A new operation fails here until somebody says which of the three it is.
        Assert.Equal(Reads.Concat(LetsOut).Concat(KeepsIn).Order(), operations.Select(static found => found.Operation!.Name).Order());
        Assert.Equal(Reads.Concat(LetsOut).Concat(KeepsIn).Append("webhooks.allTenants").Order(),
            module.Permissions.Select(static entry => entry.Permission).Order());
        Assert.Equal([WebhooksModule.AllTenants], module.PermissionSets.Single(static set => set.Id == WebhookSets.AllTenants).Permissions);
        Assert.Equal(Reads.Order(), module.PermissionSets.Single(static set => set.Id == WebhookSets.Read).Permissions.Order());
        Assert.Equal(14, module.PermissionSets.Single(static set => set.Id == WebhookSets.Operate).Permissions.Count);
        foreach (var (type, operation) in operations) {
            Assert.Equal(!Reads.Contains(operation!.Name), type.GetCustomAttribute<AuditableAttribute>() is not null);
            var answersSecret = operation.Name is WebhooksModule.CreateEndpoint or WebhooksModule.RotateSecret;
            Assert.Equal(!answersSecret, operation.Transports.HasFlag(OperationTransports.Mcp));
        }
    }

    [Fact]
    public async Task Spec0159_FR010_FR033_FR034_AnEndpoint_IsCreated_AndItsSecretIsInNoLaterAnswerAndNoAuditRecord() {
        await using var test = await ComposeAsync();
        var created = await OkAsync<CreateWebhookEndpoint, WebhookEndpointSecret>(test, New("https://acme.example/hooks/t0ken"));
        Assert.Matches("^whsec_[A-Za-z0-9+/]{43}=$", created.Secret);

        var got = await OkAsync<GetWebhookEndpoint, WebhookEndpointSummary>(test, new GetWebhookEndpoint { Id = created.Endpoint.Id }, Viewer);
        var listed = Assert.Single((await OkAsync<ListWebhookEndpoints, WebhookEndpointPage>(test, new ListWebhookEndpoints(), Viewer)).Items);
        Assert.Equal(JsonOf(test, got), JsonOf(test, listed));
        Assert.Equal(("https://acme.example/hooks/t0ken", "Acme", WebhookEndpointState.Enabled), (got.Url, got.Description, got.State));
        Assert.DoesNotContain("whsec_", JsonOf(test, got));

        var record = Assert.Single(_trail.Records);
        Assert.Equal((WebhooksModule.CreateEndpoint, created.Endpoint.Id.ToString()), (record.Action, record.ResourceId));
        Assert.Equal(("acme.example", "invoice.paid"), (record.Details!["server"], record.Details["eventTypes"]));
        Assert.DoesNotContain(record.Details.Values, value => value!.Contains("t0ken") || value.Contains("whsec_"));

        Assert.Equal(ErrorKind.Forbidden, (await CallAsync<CreateWebhookEndpoint, WebhookEndpointSecret>(test, New(), Viewer)).Error.Kind);
    }

    [Fact]
    public async Task Spec0159_FR006_FR033_TheEventTypes_AreListed_AndSayWhichTheCallerMayChoose() {
        await using var test = await ComposeAsync();
        var office = (await OkAsync<ListWebhookEventTypes, WebhookEventTypeList>(test, new ListWebhookEventTypes())).Items;
        var technician = (await OkAsync<ListWebhookEventTypes, WebhookEventTypeList>(test, new ListWebhookEventTypes(), Technician)).Items;
        Assert.Equal([("client.renamed", true), ("invoice.paid", true)], office.Select(static type => (type.Name, type.CanBeChosen)));
        Assert.Equal([("client.renamed", true), ("invoice.paid", false)], technician.Select(static type => (type.Name, type.CanBeChosen)));
        Assert.All(office, static type => Assert.Equal("WebhookTests", type.Module));
        Assert.Contains(office, static type => type.Description is { Length: > 0 });
    }

    [Fact]
    public async Task Spec0159_FR009_WhoMayNotReadAnEvent_LetsNoEndpointGetIt_AndMaySwitchItOffTestItAndDeleteIt() {
        await using var test = await ComposeAsync();
        var id = (await OkAsync<CreateWebhookEndpoint, WebhookEndpointSecret>(test, New())).Endpoint.Id;
        await test.PublishAsync();
        await test.RunAsync();
        var delivery = Assert.Single(await test.DeliveriesAsync(id)).Id;
        var before = await test.EndpointAsync(id);

        var refused = new Dictionary<string, AppError> {
            [WebhooksModule.CreateEndpoint] = (await CallAsync<CreateWebhookEndpoint, WebhookEndpointSecret>(test, New(), Technician)).Error,
            [WebhooksModule.UpdateEndpoint] = (await CallAsync<UpdateWebhookEndpoint, WebhookEndpointSummary>(test,
                Change(id, "https://elsewhere.example/", "invoice.paid"), Technician)).Error,
            [WebhooksModule.EnableEndpoint] = (await CallAsync<EnableWebhookEndpoint, WebhookEndpointSummary>(test, new EnableWebhookEndpoint { Id = id },
                Technician)).Error,
            [WebhooksModule.RotateSecret] = (await CallAsync<RotateWebhookSecret, WebhookEndpointSecret>(test, new RotateWebhookSecret { Id = id },
                Technician)).Error,
            [WebhooksModule.ReplayEndpoint] = (await CallAsync<ReplayWebhookEndpoint, ReplayedWebhookEndpoint>(test,
                new ReplayWebhookEndpoint { Id = id, Since = test.Now.AddDays(-1) }, Technician)).Error,
            [WebhooksModule.ReplayDelivery] = (await CallAsync<ReplayWebhookDelivery, ReplayedWebhookDelivery>(test,
                new ReplayWebhookDelivery { Id = delivery }, Technician)).Error
        };
        Assert.Equal(LetsOut.Order(), refused.Keys.Order());
        Assert.All(refused.Values, static error => Assert.Equal((ErrorKind.Forbidden, WebhookErrorCodes.EventTypeForbidden), (error.Kind, error.Code)));

        // Not by taking the event off and changing the URL in one call either: what waits would go there.
        Assert.Equal(WebhookErrorCodes.EventTypeForbidden, (await CallAsync<UpdateWebhookEndpoint, WebhookEndpointSummary>(test,
            Change(id, "https://elsewhere.example/", "client.renamed"), Technician)).Error.Code);
        Assert.Equal((before.Url, before.Version), ((await test.EndpointAsync(id)).Url, (await test.EndpointAsync(id)).Version));

        Assert.True((await OkAsync<TestWebhookEndpoint, WebhookTestResult>(test, new TestWebhookEndpoint { Id = id }, Technician)).WasTaken);
        Assert.Equal(WebhookEndpointState.Disabled, (await OkAsync<DisableWebhookEndpoint, WebhookEndpointSummary>(test,
            new DisableWebhookEndpoint { Id = id }, Technician)).State);
        await OkAsync<DeleteWebhookEndpoint, Unit>(test, new DeleteWebhookEndpoint { Id = id }, Technician);
        Assert.Equal(WebhookErrorCodes.EndpointNotFound, (await CallAsync<GetWebhookEndpoint, WebhookEndpointSummary>(test,
            new GetWebhookEndpoint { Id = id })).Error.Code);
    }

    [Fact]
    public async Task Spec0159_FR036_TheBodyOfADelivery_IsShownToWhoMayReadTheEvent() {
        await using var test = await ComposeAsync();
        var id = (await test.AddAsync("acme.example")).Endpoint.Id;
        await test.PublishAsync();
        await test.RunAsync();
        var delivery = Assert.Single(await test.DeliveriesAsync(id));

        var office = await OkAsync<GetWebhookDelivery, WebhookDeliveryDetails>(test, new GetWebhookDelivery { Id = delivery.Id });
        Assert.Equal((test.Servers.All[0].Body, false), (office.Body, office.IsBodyHidden));
        Assert.Equal((WebhookDeliveryState.Delivered, 200, 1), (office.Delivery.State, office.Delivery.LastStatus, office.Delivery.Attempts));
        Assert.Equal(test.Servers.All[0].Id, office.Delivery.EventId.ToString());

        var technician = await OkAsync<GetWebhookDelivery, WebhookDeliveryDetails>(test, new GetWebhookDelivery { Id = delivery.Id }, Technician);
        Assert.Equal((null, true), (technician.Body, technician.IsBodyHidden));
        Assert.Equal(JsonOf(test, office.Delivery), JsonOf(test, technician.Delivery));

        // An event of a module that is gone: nobody can say who may read it.
        await test.ExecuteAsync("UPDATE elarion_webhook_events SET type = 'invoice.gone'");
        Assert.True((await OkAsync<GetWebhookDelivery, WebhookDeliveryDetails>(test, new GetWebhookDelivery { Id = delivery.Id })).IsBodyHidden);
    }

    [Fact]
    public async Task Spec0159_FR033_WhatAnEndpointGot_IsListedByStateTypeAndTime_WithTheNextAttempt_APageAtATime() {
        await using var test = await ComposeAsync();
        var acme = (await test.AddAsync("acme.example", "invoice.paid", "client.renamed")).Endpoint.Id;
        await test.AddAsync("other.example");
        await test.PublishAsync("1");
        await test.RunAsync();
        test.Servers.Always("acme.example", new WebhookBehavior(503));
        test.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = test.Now;
        await test.PublishAsync("2");
        await test.RunAsync();
        await test.InScopeAsync(services => services.GetRequiredService<IWebhookPublisher>().PublishAsync(new ClientRenamedWebhook("Grace"), Ct).AsTask());

        var all = await ListAsync(new WebhookDeliveryFilter { EndpointId = acme });
        Assert.Equal(["client.renamed", "invoice.paid", "invoice.paid"], all.Select(static delivery => delivery.EventType));
        Assert.Equal([WebhookDeliveryState.Waiting, WebhookDeliveryState.Waiting, WebhookDeliveryState.Delivered], all.Select(static delivery => delivery.State));
        Assert.Equal((503, 1), (all[1].LastStatus, all[1].Attempts));
        // The whole endpoint rests, also for the event that was not tried yet.
        Assert.Equal(test.Now.AddSeconds(5), all[0].NextAttemptAt);
        Assert.InRange(all[1].NextAttemptAt!.Value, test.Now.AddSeconds(5), test.Now.AddSeconds(5.5));
        Assert.Null(all[2].NextAttemptAt);
        var endpoint = await OkAsync<GetWebhookEndpoint, WebhookEndpointSummary>(test, new GetWebhookEndpoint { Id = acme });
        Assert.Equal((test.Now.AddSeconds(5), test.Now), (endpoint.RestsUntil, endpoint.FailingSince));
        Assert.Contains("away", endpoint.RestReason);

        Assert.Equal([all[0].Id], (await ListAsync(new WebhookDeliveryFilter { EventType = "client.renamed" })).Select(static delivery => delivery.Id));
        Assert.Equal([all[2].Id], (await ListAsync(new WebhookDeliveryFilter { EndpointId = acme, State = WebhookDeliveryState.Delivered }))
            .Select(static delivery => delivery.Id));
        Assert.Equal([all[2].Id], (await ListAsync(new WebhookDeliveryFilter { EndpointId = acme, CreatedBefore = second })).Select(static delivery => delivery.Id));
        Assert.Equal(2, (await ListAsync(new WebhookDeliveryFilter { EndpointId = acme, CreatedFrom = second })).Count);

        var first = await OkAsync<ListWebhookDeliveries, WebhookDeliveryPage>(test, new ListWebhookDeliveries {
            Filter = new WebhookDeliveryFilter { EndpointId = acme }, Size = 2
        });
        var next = await OkAsync<ListWebhookDeliveries, WebhookDeliveryPage>(test, new ListWebhookDeliveries {
            Filter = new WebhookDeliveryFilter { EndpointId = acme }, Size = 2, After = first.EndCursor
        });
        Assert.Equal(all.Select(static delivery => delivery.Id), first.Items.Concat(next.Items).Select(static delivery => delivery.Id));
        Assert.Equal((true, false), (first.HasNext, next.HasNext));
        Assert.Equal(WebhookErrorCodes.MalformedCursor, (await CallAsync<ListWebhookDeliveries, WebhookDeliveryPage>(test,
            new ListWebhookDeliveries { After = "nothing" })).Error.Code);
        Assert.Equal(WebhookErrorCodes.MalformedCursor, (await CallAsync<ListWebhookEndpoints, WebhookEndpointPage>(test,
            new ListWebhookEndpoints { After = "nothing" })).Error.Code);

        async Task<IReadOnlyList<WebhookDeliverySummary>> ListAsync(WebhookDeliveryFilter filter) {
            return (await OkAsync<ListWebhookDeliveries, WebhookDeliveryPage>(test, new ListWebhookDeliveries { Filter = filter }, Viewer)).Items;
        }
    }

    [Fact]
    public async Task Spec0159_FR022_AnEndpointThatWasOff_GetsWhatItMissedSinceATime_AndNothingItHad() {
        await using var test = await ComposeAsync();
        var created = await test.AddAsync("acme.example");
        var id = created.Endpoint.Id;
        await test.PublishAsync("before");
        test.Clock.Advance(TimeSpan.FromHours(1));
        await test.RunAsync();
        await OkAsync<DisableWebhookEndpoint, WebhookEndpointSummary>(test, new DisableWebhookEndpoint { Id = id });
        await test.PublishAsync("too early");
        test.Clock.Advance(TimeSpan.FromHours(1));
        var since = test.Now;
        for (var number = 1; number <= 3; number++) await test.PublishAsync($"missed {number}");

        Assert.Equal(WebhookErrorCodes.EndpointOff, (await CallAsync<ReplayWebhookEndpoint, ReplayedWebhookEndpoint>(test, Since(since))).Error.Code);
        await OkAsync<EnableWebhookEndpoint, WebhookEndpointSummary>(test, new EnableWebhookEndpoint { Id = id });
        await test.PublishAsync("after");
        var replayed = await OkAsync<ReplayWebhookEndpoint, ReplayedWebhookEndpoint>(test, Since(since));
        var again = await OkAsync<ReplayWebhookEndpoint, ReplayedWebhookEndpoint>(test, Since(since));
        await test.RunAsync();

        Assert.Equal((3, 0L, 0), (replayed.Count, replayed.Remaining, again.Count));
        var numbers = test.Servers.All.Select(static request => JsonDocument.Parse(request.Body).RootElement.GetProperty("data").GetProperty("number").GetString());
        Assert.Equal(["after", "before", "missed 1", "missed 2", "missed 3"], numbers.Order(StringComparer.Ordinal));
        Assert.All(test.Servers.All, request => Assert.True(request.IsSignedBy(created.Secret)));
        Assert.Equal(1, await test.CountAsync("SELECT count(*) FROM elarion_webhook_deliveries WHERE state = 'Skipped'"));
        Assert.Equal("3", _trail.Records.First(static record => record.Action == WebhooksModule.ReplayEndpoint && record.Details?.ContainsKey("count") == true).Details!["count"]);

        ReplayWebhookEndpoint Since(DateTimeOffset time) {
            return new ReplayWebhookEndpoint { Id = id, Since = time };
        }
    }

    [Fact]
    public async Task Spec0159_FR022_AThousandEvents_AreSentAgainInOneCall_AndTheAnswerSaysHowManyAreLeft() {
        await using var test = await ComposeAsync();
        var id = (await test.AddAsync("acme.example")).Endpoint.Id;
        await test.PublishAsync();
        await test.RunAsync();
        await test.ExecuteAsync(
            """
            WITH events AS (
                INSERT INTO elarion_webhook_events (id, type, body, created_at)
                SELECT gen_random_uuid(), type, body, created_at FROM elarion_webhook_events, generate_series(1, 1005) RETURNING id, created_at)
            INSERT INTO elarion_webhook_deliveries (id, event_id, endpoint_id, state, attempts, replays, created_at, ended_at)
            SELECT gen_random_uuid(), e.id, p.id, 'Failed', 10, 0, e.created_at, e.created_at FROM events e, elarion_webhook_endpoints p
            """);

        var first = await OkAsync<ReplayWebhookEndpoint, ReplayedWebhookEndpoint>(test, new ReplayWebhookEndpoint { Id = id, Since = test.Now.AddDays(-1) });
        var second = await OkAsync<ReplayWebhookEndpoint, ReplayedWebhookEndpoint>(test, new ReplayWebhookEndpoint { Id = id, Since = test.Now.AddDays(-1) });

        Assert.Equal((1000, 5L, 5, 0L), (first.Count, first.Remaining, second.Count, second.Remaining));
    }

    [Fact]
    public async Task Spec0159_FR012_FR023_ADeliveryThatArrived_IsSentAgainUnderItsId_AndStaysDeliveredWhenThatFails() {
        await using var test = await ComposeAsync();
        var id = (await test.AddAsync("acme.example")).Endpoint.Id;
        await test.PublishAsync();
        await test.RunAsync();
        var delivery = Assert.Single(await test.DeliveriesAsync(id));
        test.Servers.Always("acme.example", new WebhookBehavior(400));

        // Two at the same time send it once.
        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            OkAsync<ReplayWebhookDelivery, ReplayedWebhookDelivery>(test, new ReplayWebhookDelivery { Id = delivery.Id })));
        Assert.Single(both, static replayed => replayed.WasStarted);
        Assert.All(both, static replayed => Assert.Equal((WebhookDeliveryState.Waiting, 1), (replayed.Delivery.State, replayed.Delivery.Replays)));
        await test.RunAsync();
        Assert.Equal(2, test.Servers.All.Count);
        Assert.Equal((test.Servers.All[0].Id, test.Servers.All[0].Body), (test.Servers.All[1].Id, test.Servers.All[1].Body));

        await test.PassAsync(TimeSpan.FromHours(90), TimeSpan.FromMinutes(30));
        var ended = await OkAsync<GetWebhookDelivery, WebhookDeliveryDetails>(test, new GetWebhookDelivery { Id = delivery.Id });
        Assert.Equal((WebhookDeliveryState.Delivered, 400, 10), (ended.Delivery.State, ended.Delivery.LastStatus, ended.Delivery.Attempts));
        Assert.Equal(delivery.DeliveredAt, ended.Delivery.DeliveredAt);

        // It arrived once, so a replay of the endpoint leaves it out.
        var missed = await OkAsync<ReplayWebhookEndpoint, ReplayedWebhookEndpoint>(test, new ReplayWebhookEndpoint { Id = id, Since = test.Now.AddDays(-20) });
        Assert.Equal(0, missed.Count);
    }

    [Fact]
    public async Task Spec0159_FR021_ADeliveryOfATypeTheEndpointGaveUp_IsNotSentAgain() {
        await using var test = await ComposeAsync();
        var id = (await test.AddAsync("acme.example", "invoice.paid", "client.renamed")).Endpoint.Id;
        await test.PublishAsync();
        await test.RunAsync();
        var delivery = Assert.Single(await test.DeliveriesAsync(id)).Id;
        await OkAsync<UpdateWebhookEndpoint, WebhookEndpointSummary>(test, Change(id, "https://acme.example/hook", "client.renamed"));
        Assert.Equal(WebhookErrorCodes.EventTypeGone, (await CallAsync<ReplayWebhookDelivery, ReplayedWebhookDelivery>(test,
            new ReplayWebhookDelivery { Id = delivery })).Error.Code);
    }

    [Fact]
    public async Task Spec0159_FR037_ATest_IsSentAtOnce_WhileTheEndpointIsOffOrRestsOrHasWork_AndChangesNothing() {
        await using var test = await ComposeAsync();
        var created = await test.AddAsync("acme.example");
        var id = created.Endpoint.Id;
        test.Servers.Next("acme.example", new WebhookBehavior(503));
        await test.PublishAsync();
        await test.RunAsync();
        var before = await StateAsync();

        test.Servers.Next("acme.example", new WebhookBehavior(204) { Takes = TimeSpan.FromMilliseconds(250) }, new WebhookBehavior(500), WebhookBehavior.NoConnection);
        var taken = await TestAsync();
        Assert.Equal((true, 204, null, 250), (taken.WasTaken, taken.Status, taken.Problem, taken.DurationMs));
        var request = test.Servers.All[^1];
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal("webhook.test", body.RootElement.GetProperty("type").GetString());
        Assert.Empty(body.RootElement.GetProperty("data").EnumerateObject());
        Assert.True(request.IsSignedBy(created.Secret));
        Assert.Equal((false, 500), ((await TestAsync()) is var failed ? (failed.WasTaken, failed.Status) : default));
        Assert.Equal((false, null, WebhookProblem.Connection), ((await TestAsync()) is var silent ? (silent.WasTaken, silent.Status, silent.Problem) : default));
        Assert.Equal(before, await StateAsync());

        await OkAsync<DisableWebhookEndpoint, WebhookEndpointSummary>(test, new DisableWebhookEndpoint { Id = id });
        Assert.True((await TestAsync()).WasTaken);

        Task<WebhookTestResult> TestAsync() {
            return OkAsync<TestWebhookEndpoint, WebhookTestResult>(test, new TestWebhookEndpoint { Id = id });
        }

        async Task<string> StateAsync() {
            var endpoint = await OkAsync<GetWebhookEndpoint, WebhookEndpointSummary>(test, new GetWebhookEndpoint { Id = id });
            var deliveries = await OkAsync<ListWebhookDeliveries, WebhookDeliveryPage>(test, new ListWebhookDeliveries());
            return JsonOf(test, endpoint) + JsonOf(test, deliveries);
        }
    }

    [Fact]
    public async Task Spec0159_FR031_ATestOfAnAddressInside_SaysNoTime() {
        await using var test = await ComposeAsync(static services => services.AddSingleton(static provider => new Elarion.Webhooks.GuardedHttp.GuardedHttpClient(
            provider.GetRequiredService<Elarion.Webhooks.GuardedHttp.GuardedHttpRules>(),
            Elarion.Webhooks.GuardedHttp.GuardedHttpClient.CreateHandler(provider.GetRequiredService<Elarion.Webhooks.GuardedHttp.GuardedHttpRules>(),
                provider.GetRequiredService<Elarion.Webhooks.GuardedHttp.GuardedConnector>()), TimeProvider.System)));
        var id = (await test.AddAsync("acme.example")).Endpoint.Id;
        foreach (var address in new[] { "10.0.0.5", null }) {
            test.Names.Addresses["acme.example"] = address;
            var result = await OkAsync<TestWebhookEndpoint, WebhookTestResult>(test, new TestWebhookEndpoint { Id = id });
            Assert.Equal((false, null, WebhookProblem.Address, null), (result.WasTaken, result.Status, result.Problem, result.DurationMs));
        }
    }

    [Fact]
    public async Task Spec0159_FR009_AnEventTypeTheApplicationGaveUp_RefusesEverythingButTakingItOff() {
        await using var test = await ComposeAsync();
        var id = (await test.AddAsync("acme.example")).Endpoint.Id;
        await test.ExecuteAsync("UPDATE elarion_webhook_endpoints SET event_types = ARRAY['invoice.gone', 'invoice.paid']");

        Assert.Equal(WebhookErrorCodes.EventTypeGone, (await CallAsync<RotateWebhookSecret, WebhookEndpointSecret>(test,
            new RotateWebhookSecret { Id = id })).Error.Code);
        Assert.Equal(WebhookErrorCodes.InvalidEventType, (await CallAsync<UpdateWebhookEndpoint, WebhookEndpointSummary>(test,
            Change(id, "https://acme.example/hook", "invoice.gone"))).Error.Code);
        Assert.Equal(["invoice.paid"], (await OkAsync<UpdateWebhookEndpoint, WebhookEndpointSummary>(test,
            Change(id, "https://acme.example/hook", "invoice.paid"))).EventTypes);
        Assert.StartsWith("whsec_", (await OkAsync<RotateWebhookSecret, WebhookEndpointSecret>(test, new RotateWebhookSecret { Id = id })).Secret);
    }

    [Fact]
    public async Task Spec0159_FR035_ACallerInATenant_ReachesNothingOfAnotherOne_AndAnOperatorInNoneSendsAnEventInItsTenant() {
        await using var test = await ComposeAsync(static services => services.AddElarionTenantScoping());
        var id = (await OkAsync<CreateWebhookEndpoint, WebhookEndpointSecret>(test, New(), tenant: "acme")).Endpoint.Id;
        await test.InScopeAsync(async services => {
            services.GetRequiredService<ITenantContext>().Scope("acme");
            await services.GetRequiredService<IWebhookPublisher>().PublishAsync(WebhookTestHost.Paid(), Ct);
        });
        await test.RunAsync();
        var delivery = Assert.Single(await test.DeliveriesAsync(id)).Id;

        const string other = "globex";
        string?[] codes = [
            (await CallAsync<GetWebhookEndpoint, WebhookEndpointSummary>(test, new GetWebhookEndpoint { Id = id }, tenant: other)).Error.Code,
            (await CallAsync<UpdateWebhookEndpoint, WebhookEndpointSummary>(test, Change(id, "https://globex.example/", "invoice.paid"), tenant: other)).Error.Code,
            (await CallAsync<EnableWebhookEndpoint, WebhookEndpointSummary>(test, new EnableWebhookEndpoint { Id = id }, tenant: other)).Error.Code,
            (await CallAsync<DisableWebhookEndpoint, WebhookEndpointSummary>(test, new DisableWebhookEndpoint { Id = id }, tenant: other)).Error.Code,
            (await CallAsync<DeleteWebhookEndpoint, Unit>(test, new DeleteWebhookEndpoint { Id = id }, tenant: other)).Error.Code,
            (await CallAsync<RotateWebhookSecret, WebhookEndpointSecret>(test, new RotateWebhookSecret { Id = id }, tenant: other)).Error.Code,
            (await CallAsync<TestWebhookEndpoint, WebhookTestResult>(test, new TestWebhookEndpoint { Id = id }, tenant: other)).Error.Code,
            (await CallAsync<ReplayWebhookEndpoint, ReplayedWebhookEndpoint>(test, new ReplayWebhookEndpoint { Id = id, Since = test.Now }, tenant: other)).Error.Code
        ];
        Assert.All(codes, static code => Assert.Equal(WebhookErrorCodes.EndpointNotFound, code));
        Assert.Equal(WebhookErrorCodes.DeliveryNotFound, (await CallAsync<GetWebhookDelivery, WebhookDeliveryDetails>(test,
            new GetWebhookDelivery { Id = delivery }, tenant: other)).Error.Code);
        Assert.Equal(WebhookErrorCodes.DeliveryNotFound, (await CallAsync<ReplayWebhookDelivery, ReplayedWebhookDelivery>(test,
            new ReplayWebhookDelivery { Id = delivery }, tenant: other)).Error.Code);
        Assert.Empty((await OkAsync<ListWebhookEndpoints, WebhookEndpointPage>(test, new ListWebhookEndpoints(), tenant: other)).Items);
        Assert.Empty((await OkAsync<ListWebhookDeliveries, WebhookDeliveryPage>(test, new ListWebhookDeliveries(), tenant: other)).Items);

        Assert.Single((await OkAsync<ListWebhookEndpoints, WebhookEndpointPage>(test, new ListWebhookEndpoints(), Application)).Items);
        Assert.True((await OkAsync<ReplayWebhookDelivery, ReplayedWebhookDelivery>(test, new ReplayWebhookDelivery { Id = delivery }, Application)).WasStarted);
        Assert.Equal(1, await test.CountAsync("SELECT count(*) FROM elarion_queue_messages WHERE tenant_id = 'acme'"));
        await test.RunAsync();
        Assert.Equal(2, test.Servers.All.Count);
    }

    [Fact]
    public async Task Spec0159_FR035_InNoTenant_EveryOperationButTheListOfEventTypes_AsksForThePermissionForAllTenants() {
        await using var test = await ComposeAsync(static services => services.AddElarionTenantScoping());
        await using var scope = test.Host.CreateScope();
        Assert.Equal(OperationsInNoTenant.Of(typeof(WebhooksModule)).Where(static name => name != WebhooksModule.ListEventTypes),
            await OperationsInNoTenant.RefusedAsync(scope.Services, typeof(WebhooksModule), WebhookErrorCodes.TenantRequired, Ct));
    }

    [Fact]
    public async Task Spec0159_FR035_ASignInThatNamesNoTenantOrTwo_ReachesNoEndpoint_AndCreatesNone() {
        await using var test = await ComposeAsync(static services => services.AddElarionTenantScoping());
        var acme = (await OkAsync<CreateWebhookEndpoint, WebhookEndpointSecret>(test, New(), claims: ["acme"])).Endpoint.Id;
        foreach (var claims in new string[][] { [], ["acme", "globex"] }) {
            AppError[] refused = [
                (await CallAsync<ListWebhookEndpoints, WebhookEndpointPage>(test, new ListWebhookEndpoints(), Viewer, claims: claims)).Error,
                (await CallAsync<CreateWebhookEndpoint, WebhookEndpointSecret>(test, New(), claims: claims)).Error,
                (await CallAsync<DeleteWebhookEndpoint, Unit>(test, new DeleteWebhookEndpoint { Id = acme }, claims: claims)).Error,
                (await CallAsync<ListWebhookDeliveries, WebhookDeliveryPage>(test, new ListWebhookDeliveries(), claims: claims)).Error
            ];
            Assert.All(refused, static error => Assert.Equal((ErrorKind.Forbidden, WebhookErrorCodes.TenantRequired), (error.Kind, error.Code)));
            Assert.NotEmpty((await OkAsync<ListWebhookEventTypes, WebhookEventTypeList>(test, new ListWebhookEventTypes(), claims: claims)).Items);
        }

        Assert.Equal(1, await test.CountAsync("SELECT count(*) FROM elarion_webhook_endpoints"));
        // In a tenant the permission changes nothing; in none it reaches every tenant's, and one that is no tenant's.
        Assert.Empty((await OkAsync<ListWebhookEndpoints, WebhookEndpointPage>(test, new ListWebhookEndpoints(), Application, claims: ["globex"])).Items);
        await OkAsync<CreateWebhookEndpoint, WebhookEndpointSecret>(test, New("https://application.example/hook"), Application);
        Assert.Equal(1, await test.CountAsync("SELECT count(*) FROM elarion_webhook_endpoints WHERE tenant_id IS NULL"));
        Assert.Equal(2, (await OkAsync<ListWebhookEndpoints, WebhookEndpointPage>(test, new ListWebhookEndpoints(), Application)).Items.Count);
        await OkAsync<DeleteWebhookEndpoint, Unit>(test, new DeleteWebhookEndpoint { Id = acme }, Application);
    }

    [Fact]
    public async Task Spec0159_FR035_AHostWithoutTenants_AsksNobodyForThePermission() {
        await using var test = await ComposeAsync();
        var id = (await OkAsync<CreateWebhookEndpoint, WebhookEndpointSecret>(test, New())).Endpoint.Id;
        Assert.Single((await OkAsync<ListWebhookEndpoints, WebhookEndpointPage>(test, new ListWebhookEndpoints(), Viewer)).Items);
        await OkAsync<DeleteWebhookEndpoint, Unit>(test, new DeleteWebhookEndpoint { Id = id });
    }

    private static CreateWebhookEndpoint New(string url = "https://acme.example/hook", params string[] types) {
        return new CreateWebhookEndpoint { Url = url, Description = "Acme", EventTypes = types.Length == 0 ? ["invoice.paid"] : types };
    }

    private static UpdateWebhookEndpoint Change(Guid id, string url, params string[] types) {
        return new UpdateWebhookEndpoint { Id = id, Url = url, Description = "Acme", EventTypes = types };
    }

    private Task<WebhookTestHost> ComposeAsync(Action<IServiceCollection>? services = null) {
        return WebhookTestHost.StartAsync(fixture, added => {
            WebhooksModuleElarionModuleServices.ConfigureDefaultServices(added);
            added.AddElarionAuthorization(static grants => grants
                .Grant(Office, WebhookSets.Operate).Grant(Office, "invoices.read").Grant(Technician, WebhookSets.Operate).Grant(Viewer, WebhookSets.Read)
                .Grant(Application, WebhookSets.Operate, WebhookSets.AllTenants, "invoices.read"));
            added.AddScoped<Caller>();
            added.AddScoped<ICurrentUser>(static provider => provider.GetRequiredService<Caller>().User);
            added.AddSingleton<IAuditTrail>(_trail);
            services?.Invoke(added);
        });
    }

    private static string JsonOf<T>(WebhookTestHost test, T value) {
        return JsonSerializer.Serialize(value, test.Host.Services.GetRequiredService<IElarionJsonSerialization>().GetTypeInfo<T>());
    }

    private static async Task<TResponse> OkAsync<TRequest, TResponse>(WebhookTestHost test, TRequest request, string role = Office, string? tenant = null,
        params string[] claims) {
        var result = await CallAsync<TRequest, TResponse>(test, request, role, tenant, claims);
        Assert.True(result.IsSuccess, result.IsSuccess ? null : $"{result.Error.Code}: {result.Error.Message}");
        return result.Value;
    }

    private static Task<Result<TResponse>> CallAsync<TRequest, TResponse>(WebhookTestHost test, TRequest request, string role = Office,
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
        public string Role { get; set; } = Office;

        /// <summary>The tenants the sign-in names.</summary>
        public IReadOnlyList<string> Tenants { get; set; } = [];

        public ICurrentUser User => new FakeCurrentUser {
            UserId = "op-1", IsAuthenticated = true, Roles = [Role], Grants = grants, Claims = [.. Tenants.Select(static tenant => ("tenant", tenant))]
        };
    }
}
