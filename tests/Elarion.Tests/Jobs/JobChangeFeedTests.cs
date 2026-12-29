using System.Collections.Concurrent;
using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Jobs;
using Elarion.ClientEvents;
using Elarion.Jobs;
using Elarion.Jobs.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The sink of the client event <c>jobs.changed</c> (spec 0082, FR-028, FR-044, FR-045) on its own: the window on the
/// application's clock, the last change of each job, the audiences, the event that tells to read again, the caller who
/// never waits, the feed that is off without client events, and the topic the module declares.
/// </summary>
public sealed class JobChangeFeedTests {
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0082_FR044_ChangesOfOneJob_WithinTheWindow_ArePublishedOnce_AsTheLastChange() {
        var (feed, clock, publisher) = Feed();
        var id = Guid.CreateVersion7();

        feed.Changed(Change(id, JobState.Waiting));
        var sending = feed.Sending;
        feed.Changed(Change(id, JobState.Running, attempt: 1));
        clock.Advance(JobChangeFeed.Window - TimeSpan.FromMilliseconds(1));
        feed.Changed(Change(id, JobState.Succeeded, attempt: 1, endedAt: Start));
        publisher.Published.Should().BeEmpty("nothing is published before the window ends");

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await sending.WaitAsync(Wait.Default, Ct);

        var published = publisher.Published.Should().ContainSingle().Subject;
        published.Scope.Should().Be(ClientEventScope.NoTenant);
        published.Event.Id.Should().Be(id);
        published.Event.State.Should().Be(JobState.Succeeded);
        published.Event.Attempts.Should().Be(1);
        published.Event.EndedAt.Should().Be(Start);
        published.Event.ReadAgain.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0082_FR044_AChangeAfterTheWindow_IsPublishedInAWindowOfItsOwn() {
        var (feed, clock, publisher) = Feed();
        var id = Guid.CreateVersion7();

        feed.Changed(Change(id, JobState.Waiting));
        var first = feed.Sending;
        clock.Advance(JobChangeFeed.Window);
        await first.WaitAsync(Wait.Default, Ct);
        feed.Changed(Change(id, JobState.Running, attempt: 1));
        var second = feed.Sending;
        clock.Advance(JobChangeFeed.Window);
        await second.WaitAsync(Wait.Default, Ct);

        publisher.Published.Select(static p => p.Event.State).Should().Equal(JobState.Waiting, JobState.Running);
    }

    [Fact]
    public async Task Spec0082_FR044_MoreThanFiftyJobsOfOneAudience_SendOneReadAgainEvent_ForThatAudienceOnly() {
        var (feed, clock, publisher) = Feed();
        // 51 jobs of acme: acme reads again, and so does no tenant, which is told of acme's jobs too.
        for (var i = 0; i < JobChangeFeed.MostJobs + 1; i++)
            feed.Changed(Change(Guid.CreateVersion7(), JobState.Waiting, tenant: "acme"));
        var sending = feed.Sending;
        // Fifty jobs of globex are fifty events: one window holds that many.
        var globex = Enumerable.Range(0, JobChangeFeed.MostJobs).Select(static _ => Guid.CreateVersion7()).ToList();
        foreach (var id in globex) feed.Changed(Change(id, JobState.Waiting, tenant: "globex"));

        clock.Advance(JobChangeFeed.Window);
        await sending.WaitAsync(Wait.Default, Ct);

        var byScope = publisher.Published.GroupBy(static p => p.Scope).ToDictionary(static g => g.Key, static g => g.ToList());
        byScope[ClientEventScope.Tenant("acme")].Should().ContainSingle()
            .Which.Event.Should().BeEquivalentTo(new JobChanged { ReadAgain = true });
        byScope[ClientEventScope.NoTenant].Should().ContainSingle().Which.Event.ReadAgain.Should().BeTrue();
        byScope[ClientEventScope.Tenant("globex")].Select(static p => p.Event.Id!.Value).Should().BeEquivalentTo(globex);
        byScope[ClientEventScope.Tenant("globex")].Should().OnlyContain(static p => !p.Event.ReadAgain);
    }

    [Fact]
    public async Task Spec0082_FR044_TheFiftyFirstChangeOfAJobAlreadyHeld_DoesNotOverflow() {
        var (feed, clock, publisher) = Feed();
        var ids = Enumerable.Range(0, JobChangeFeed.MostJobs).Select(static _ => Guid.CreateVersion7()).ToList();
        foreach (var id in ids) feed.Changed(Change(id, JobState.Waiting));
        var sending = feed.Sending;
        foreach (var id in ids) feed.Changed(Change(id, JobState.Running, attempt: 1));

        clock.Advance(JobChangeFeed.Window);
        await sending.WaitAsync(Wait.Default, Ct);

        publisher.Published.Should().HaveCount(JobChangeFeed.MostJobs)
            .And.OnlyContain(static p => p.Event.State == JobState.Running && !p.Event.ReadAgain);
    }

    [Fact]
    public async Task Spec0082_FR042_ATenantsJob_IsPublishedForItsTenantAndNoTenant_AJobWithoutOne_ForNoTenantOnly() {
        var (feed, clock, publisher) = Feed();
        var ofAcme = Guid.CreateVersion7();
        var ofNone = Guid.CreateVersion7();
        var ofStore = Guid.CreateVersion7();

        feed.Changed(Change(ofAcme, JobState.Waiting, tenant: "acme"));
        var sending = feed.Sending;
        feed.Changed(Change(ofNone, JobState.Waiting));
        // Under a store per tenant only the store's tenant: a caller in no tenant reads the application's own store.
        var (storeTenant, alsoNoTenant) = JobChange.Audience("globex", "globex");
        feed.Changed(Change(ofStore, JobState.Waiting, tenant: storeTenant, noTenant: alsoNoTenant));

        clock.Advance(JobChangeFeed.Window);
        await sending.WaitAsync(Wait.Default, Ct);

        publisher.Published.Select(static p => (p.Event.Id!.Value, p.Scope)).Should().BeEquivalentTo([
            (ofAcme, ClientEventScope.Tenant("acme")), (ofAcme, ClientEventScope.NoTenant),
            (ofNone, ClientEventScope.NoTenant),
            (ofStore, ClientEventScope.Tenant("globex"))
        ]);
    }

    [Fact]
    public void Spec0082_FR042_TheAudience_IsTheStoresTenant_TheJobsTenant_OrNone() {
        JobChange.Audience("", "acme").Should().Be(("acme", true));
        JobChange.Audience("", null).Should().Be(((string?)null, true));
        JobChange.Audience("", "").Should().Be(((string?)null, true));
        JobChange.Audience("acme", "acme").Should().Be(("acme", false));
        JobChange.Audience("acme", null).Should().Be(("acme", false));
    }

    [Fact]
    public async Task Spec0082_FR045_APublisherThatBlocks_NeverMakesTheCallerWait() {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (feed, clock, publisher) = Feed(new RecordingPublisher { Before = _ => release.Task });

        feed.Changed(Change(Guid.CreateVersion7(), JobState.Waiting));
        var sending = feed.Sending;
        clock.Advance(JobChangeFeed.Window);
        // The send now waits in the publisher; a thousand changes still return at once.
        await Wait.UntilAsync(() => publisher.Calls > 0);
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 1_000; i++) feed.Changed(Change(Guid.CreateVersion7(), JobState.Running, attempt: 1));
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
        sending.IsCompleted.Should().BeFalse();

        release.SetResult();
        // The next window opens when the first send finished, on the test's clock: moved until the send ended.
        await Wait.UntilAsync(() => {
            clock.Advance(JobChangeFeed.Window);
            return sending.IsCompleted;
        });
        publisher.Published.Should().HaveCount(2, "the first change, then one event that tells to read again");
        publisher.Published.Last().Event.ReadAgain.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0082_FR045_APublisherThatThrows_IsLoggedAndTheNextChangesArePublished() {
        var fail = true;
        var (feed, clock, publisher) = Feed(new RecordingPublisher {
            Before = _ => fail ? throw new InvalidOperationException("The broadcaster is down.") : Task.CompletedTask
        });

        var lost = Guid.CreateVersion7();
        feed.Changed(Change(lost, JobState.Waiting));
        var first = feed.Sending;
        clock.Advance(JobChangeFeed.Window);
        await first.WaitAsync(Wait.Default, Ct);
        fail = false;
        var next = Guid.CreateVersion7();
        feed.Changed(Change(next, JobState.Waiting));
        var second = feed.Sending;
        clock.Advance(JobChangeFeed.Window);
        await second.WaitAsync(Wait.Default, Ct);

        publisher.Published.Select(static p => p.Event.Id).Should().Equal(next);
    }

    [Fact]
    public void Spec0082_FR045_WithoutAPublisher_OrWithoutTheTopic_TheFeedIsOff() {
        using var none = new ServiceCollection().BuildServiceProvider();
        new JobChangeFeed(none, TimeProvider.System, NullLogger<JobChangeFeed>.Instance).IsActive.Should().BeFalse();

        // Another module's client events, without the Jobs module's topic: a publish would fail at every change.
        var services = new ServiceCollection();
        services.AddElarionClientEvents();
        using var other = services.BuildServiceProvider();
        var feed = new JobChangeFeed(other, TimeProvider.System, NullLogger<JobChangeFeed>.Instance);
        feed.IsActive.Should().BeFalse();
        feed.Changed(Change(Guid.CreateVersion7(), JobState.Waiting));
        feed.Sending.IsCompleted.Should().BeTrue("an inactive feed starts no send");
    }

    [Fact]
    public async Task Spec0082_FR028_AStoppedFeed_DropsWhatItHolds_AndTakesNoMore() {
        var (feed, clock, publisher) = Feed();
        feed.Changed(Change(Guid.CreateVersion7(), JobState.Waiting));
        var sending = feed.Sending;

        await feed.DisposeAsync();
        clock.Advance(JobChangeFeed.Window);
        await sending.WaitAsync(Wait.Default, Ct);
        feed.Changed(Change(Guid.CreateVersion7(), JobState.Waiting));

        publisher.Published.Should().BeEmpty();
        feed.Sending.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void Spec0082_FR029_FR043_TheEvent_CarriesNoKey_NoError_NoCommand_AndNoSavedState() {
        typeof(JobChanged).GetProperties().Select(static p => p.Name).Should().BeEquivalentTo(
            "Id", "Name", "Queue", "State", "Attempts", "Progress", "EndedAt", "Postponed", "ReadAgain");
    }

    [Fact]
    public void Spec0082_FR042_FR047_TheModule_RegistersTheTopicPerTenant_WithThePermissionOfJobsGet_AndThatForAllTenants() {
        var services = new ServiceCollection();
        JobsClientEventExtensions.AddJobsClientEvents(services);
        using var provider = services.BuildServiceProvider();

        var topic = provider.GetRequiredService<ClientEventTopicCatalog>().FindByName("jobs.changed");
        topic.Should().NotBeNull();
        topic!.EventType.Should().Be(typeof(JobChanged));
        topic.PerTenant.Should().BeTrue();
        topic.AllTenantsPermission.Should().Be(JobsModule.AllTenants);
        topic.AllowAnyResource.Should().BeFalse();
        topic.Requirements.Permissions.Select(static p => p.Permission).Should().Equal(JobsModule.Get);
        provider.GetRequiredService<ClientEventTopicManifest>().Topics.Should()
            .ContainSingle(static t => t.Name == "jobs.changed" && t.EventType == typeof(JobChanged) && t.Module == "Jobs");
    }

    private static (JobChangeFeed Feed, FakeTimeProvider Clock, RecordingPublisher Publisher) Feed(
        RecordingPublisher? publisher = null) {
        publisher ??= new RecordingPublisher();
        var clock = new FakeTimeProvider(Start);
        var services = new ServiceCollection();
        services.AddSingleton<IClientEventPublisher>(publisher);
        services.AddSingleton(new ClientEventTopicManifest {
            Topics = [new ClientEventTopicManifestEntry { Name = "jobs.changed", EventType = typeof(JobChanged) }]
        });
        var feed = new JobChangeFeed(services.BuildServiceProvider(), clock, NullLogger<JobChangeFeed>.Instance);
        feed.IsActive.Should().BeTrue();
        return (feed, clock, publisher);
    }

    private static JobChange Change(Guid id, JobState state, int attempt = 0, DateTimeOffset? endedAt = null,
        string? tenant = null, bool noTenant = true) {
        return new JobChange(id, "invoices.sendEmail", "default", state, attempt, null, endedAt, tenant, noTenant);
    }
}

/// <summary>A client-event publisher that records what the Jobs module publishes, and can throw or block first.</summary>
internal sealed class RecordingPublisher : IClientEventPublisher {
    private int _calls;

    /// <summary>What was published, in order.</summary>
    public ConcurrentQueue<(JobChanged Event, ClientEventScope Scope)> Published { get; } = new();

    /// <summary>Runs before each publish: throws to fail it, or waits to block it.</summary>
    public Func<CancellationToken, Task>? Before { get; init; }

    /// <summary>How many publishes were begun.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>The events of the job <paramref name="id"/>, in order.</summary>
    public IReadOnlyList<(JobChanged Event, ClientEventScope Scope)> Of(Guid id) {
        return [.. Published.Where(p => p.Event.Id == id)];
    }

    public async ValueTask PublishAsync<TEvent>(TEvent @event, ClientEventScope scope, CancellationToken ct = default)
        where TEvent : class, IClientEvent {
        Interlocked.Increment(ref _calls);
        if (Before is { } before) await before(ct);
        Published.Enqueue(((JobChanged)(object)@event, scope));
    }
}
