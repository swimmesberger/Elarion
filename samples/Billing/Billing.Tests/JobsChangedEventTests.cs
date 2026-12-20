using System.Security.Claims;
using AwesomeAssertions;
using Billing.Application.Modules.Invoicing.Receipts;
using Elarion.Abstractions.Jobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The Jobs page follows the jobs without a refresh: the host maps the client-event stream, and a job's change on one
/// node reaches an operator's open page on another, through PostgreSQL. Against real PostgreSQL; the tests skip without
/// a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class JobsChangedEventTests(BillingHost host) : IClassFixture<BillingHost> {
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An operator: the role the host grants the Jobs module's <c>operate</c> set, <c>jobs.get</c> among it.</summary>
    private static ClaimsPrincipal Operator { get; } =
        new(new ClaimsIdentity([new Claim("sub", "test-operator"), new Claim(ClaimTypes.Role, "operator")], "Test"));

    [Fact]
    public async Task AJobEnqueuedOnOneNode_ReachesTheOpenJobsPageOfAnOperator_OnAnother() {
        host.SkipWhenUnavailable();
        await host.ResetAsync(Ct);
        await using var pageNode = host.CreateHost(runWorker: false,
            services => services.AddSingleton<IStartupFilter>(new SignInAs(Operator)));
        using var page = pageNode.CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(WaitTimeout);
        using var response = await page.GetAsync(
            "/events?subscriptions=" + Uri.EscapeDataString("""[{"topic":"jobs.changed"}]"""),
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        using var stream = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        await ReadUntilAsync(stream, "event: elarion.connected", timeout.Token);

        // The fixture's host is the other node: it enqueues, and its commit tells every node.
        var scan = await host.RunInScopeAsync((services, ct) => services.GetRequiredService<IJobs>()
            .EnqueueAsync(new ScanReceipt.Command(Guid.CreateVersion7()), ct).AsTask(), BillingHost.Admin, Ct);

        await ReadUntilAsync(stream, "event: jobs.changed", timeout.Token);
        var data = await stream.ReadLineAsync(timeout.Token);
        data.Should().StartWith("data:").And.Contain(scan.Id.ToString());
    }

    private static async Task ReadUntilAsync(StreamReader stream, string line, CancellationToken ct) {
        while (await stream.ReadLineAsync(ct) is { } read)
            if (read == line) return;

        throw new InvalidOperationException($"The stream ended before '{line}'.");
    }

    // Signs every request in as the principal before the host's own middleware runs, as a real issuer's token would.
    private sealed class SignInAs(ClaimsPrincipal user) : IStartupFilter {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) {
            return app => {
                app.Use((context, nextMiddleware) => {
                    context.User = user;
                    return nextMiddleware(context);
                });
                next(app);
            };
        }
    }
}
