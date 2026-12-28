using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.AppPasswords;
using Elarion.Sql;
using Elarion.Tests.Identity;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// The scenarios on PostgreSQL with two nodes: the app password is withdrawn on one, and the other has something open (spec 0141,
/// FR-007, and FR-008 when the notice is lost).
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlAppPasswordSignInTests(PostgreSqlAppPasswordFixture fixture)
    : AppPasswordSignInScenarios, IClassFixture<PostgreSqlAppPasswordFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected override Task<SignInNodes> StartAsync(Action<IServiceCollection>? configure = null) {
        return StartAsync(true, configure);
    }

    [Fact]
    public async Task Spec0141_FR008_WhenTheNoticeIsLost_ItEndsWithinAMinute() {
        await using var nodes = await StartAsync(false);
        var userId = NewId();
        var issued = await nodes.CreateAsync(AppPasswordOwner.User(userId));
        using var open = await nodes.OpenAsync(issued);

        await using (var scope = nodes.Changing.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IAppPasswords>().RevokeAsync(userId, issued.Password.Id, Ct);
        await Task.Delay(200, Ct);
        open!.Ended.IsCancellationRequested.Should().BeFalse();
        nodes.Time.Advance(TimeSpan.FromSeconds(59));

        await SignInScript.Eventually(() => open.Ended.IsCancellationRequested);
    }

    [Fact]
    public async Task ARevocationInATransactionThatIsRolledBack_IsKept_SoWhatItOpenedEnds() {
        // The store commits on its own, whatever becomes of the caller's transaction, and so does the notice.
        await using var nodes = await StartAsync();
        var userId = NewId();
        var issued = await nodes.CreateAsync(AppPasswordOwner.User(userId));
        using var open = await nodes.OpenAsync(issued);

        await using (var scope = nodes.Changing.CreateAsyncScope()) {
            await using var unitOfWork = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.ServiceProvider.GetRequiredService<IAppPasswords>().RevokeAsync(userId, issued.Password.Id, Ct);
            await unitOfWork.RollbackAsync(Ct);
        }

        await SignInScript.Eventually(() => open!.Ended.IsCancellationRequested, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task TheStore_ReadsManyAtOnce_WithTheirServiceAccounts_AndLeavesOutWhatIsMissing() {
        await using var nodes = await StartAsync();
        var account = await nodes.CreateAccountAsync("reader");
        var person = await nodes.CreateAsync(AppPasswordOwner.User(NewId()));
        var machine = await nodes.CreateAsync(AppPasswordOwner.ServiceAccount(account.Id));
        var store = nodes.Changing.GetRequiredService<IAppPasswordStore>();

        var found = await store.FindManyAsync([person.Password.Id, machine.Password.Id, Guid.CreateVersion7()], Ct);

        found.Should().HaveCount(2);
        found.Single(record => record.Id == person.Password.Id).ServiceAccount.Should().BeNull();
        // PostgreSQL keeps microseconds, and the clock of some systems is finer.
        found.Single(record => record.Id == machine.Password.Id).ServiceAccount.Should().BeEquivalentTo(account, static options => options
            .Using<DateTimeOffset>(static time => time.Subject.Should().BeCloseTo(time.Expectation, TimeSpan.FromMilliseconds(1)))
            .WhenTypeIs<DateTimeOffset>());
        (await store.FindManyAsync([], Ct)).Should().BeEmpty();
    }

    private async Task<SignInNodes> StartAsync(bool hints, Action<IServiceCollection>? configure = null) {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        var changing = fixture.CreatePeer(host, services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(time)));
        var open = fixture.CreatePeer(host, services => {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(time));
            SignInNodes.AddScheme(services);
            if (!hints) services.Replace(ServiceDescriptor.Singleton<ISqlHints, LostHints>());
            configure?.Invoke(services);
        });
        // A node listens from the first time something opens. The test does not measure how long that takes.
        var listening = new TaskCompletionSource();
        var probe = open.Services.GetRequiredService<ISqlHints>().Listen(SqlSignInRelay.Channel, new Probe(listening));
        await listening.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        return new SignInNodes(changing.Services, open.Services, time, await open.Services.StartSignInsAsync(), probe, open,
            changing);
    }

    private sealed class Probe(TaskCompletionSource listening) : ISqlHintListener {
        public void Received(string name) {
        }

        public void Listening() {
            listening.TrySetResult();
        }
    }

    /// <summary>Hints that never arrive.</summary>
    private sealed class LostHints : ISqlHints {
        public void Send(string channel, string name) {
        }

        public IAsyncDisposable Listen(string channel, ISqlHintListener listener) {
            // Only the test's own: a node that hears this looks at everything, which would find the change without the interval.
            if (listener is Probe) listener.Listening();
            return new Nothing();
        }

        private sealed class Nothing : IAsyncDisposable {
            public ValueTask DisposeAsync() {
                return ValueTask.CompletedTask;
            }
        }
    }
}
