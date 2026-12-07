using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0029 (exclusive commands) that hold on every supported database, run by a derived
/// class per database through <see cref="ConcurrentCalls"/>: commands on the same key run one after another, and a wait
/// past the lock timeout answers <c>concurrency.locked</c>. The pipeline is the one the generator composes for an
/// exclusive command: the transaction stage, and inside it the exclusive stage.
/// </summary>
public abstract class ExclusiveCommandTests {
    protected const int Callers = 8;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A scoped session over the database, as a handler gets one.</summary>
    private protected abstract SqlSession NewSession();

    /// <summary>
    /// Registers the database for the SQL session, as an application's host does; an impatient host gives up on a
    /// database another transaction holds as soon as the driver allows (SQLite, whose wait is the driver's).
    /// </summary>
    protected abstract void AddDatabase(IServiceCollection services, bool impatient);

    protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    [Fact]
    public async Task SameKey_ManyCommandsAtOnce_RunOneAfterAnother_AndNoIncrementIsLost() {
        SkipUnlessAvailable();
        var name = await StoreCounterAsync();
        var probe = new Probe();
        await using var host = BuildHost(probe);

        var results = await ConcurrentCalls.SendAsync<Count.Command, int>(
            host, new Count.Command(name), Callers, cancellationToken: Ct);

        results.Should().AllSatisfy(result => result.IsSuccess.Should().BeTrue());
        probe.MostInside.Should().Be(1, "commands on the same key run one after another");
        results.Select(result => result.Value).Should().BeEquivalentTo(Enumerable.Range(1, Callers));
        (await LoadCounterAsync(name)).Should().Be(Callers, "no increment was lost");
    }

    [Fact]
    public async Task ALockTimeoutPassed_AnswersLocked() {
        SkipUnlessAvailable();
        var name = await StoreCounterAsync();
        await using var holder = NewSession();
        IUnitOfWork holding = holder;
        var held = await holding.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await holding.AdvisoryLockAsync([Count.Key(name)], null, Ct);

        await using var host = BuildHost(new Probe(), TimeSpan.FromMilliseconds(200));
        var results = await ConcurrentCalls.SendAsync<Count.Command, int>(
            host, new Count.Command(name), 1, cancellationToken: Ct);

        results.Single().Error.Kind.Should().Be(ErrorKind.Conflict);
        results.Single().Error.Code.Should().Be(ErrorCodes.ConcurrencyLocked);

        await held.RollbackAsync(Ct);
        await held.DisposeAsync();
        var after = await ConcurrentCalls.SendAsync<Count.Command, int>(
            host, new Count.Command(name), 1, cancellationToken: Ct);
        after.Single().Value.Should().Be(1, "the lock went with the holder's transaction");
    }

    [Fact]
    public async Task AdvisoryLockOfTheUnitOfWork_OutsideATransaction_IsRefused() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;

        var lockOutside = async () => await unitOfWork.AdvisoryLockAsync(["counter:1"], null, Ct);

        await lockOutside.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
    }

    protected async Task<string> StoreCounterAsync() {
        var name = "exclusive-" + Guid.CreateVersion7().ToString("N");
        await using var session = NewSession();
        await session.InsertAsync(new KeyCounter { Name = name, Value = 0 }, Ct);
        return name;
    }

    protected async Task<int> LoadCounterAsync(string name) {
        await using var session = NewSession();
        return (await session.FindAsync(KeyCounter.ByKey(name), Ct))!.Value;
    }

    /// <summary>
    /// A host with the database and the counting command behind the transaction stage and the exclusive stage, composed
    /// as the generator composes them for <c>[Exclusive("counter", nameof(Command.Name))]</c>.
    /// </summary>
    protected ServiceProvider BuildHost(Probe probe, TimeSpan? lockTimeout = null) {
        var services = new ServiceCollection();
        AddDatabase(services, lockTimeout is not null);
        services.AddSingleton(probe);
        services.AddScoped<IHandler<Count.Command, Result<int>>>(provider =>
            new TransactionDecorator<Count.Command, Result<int>>(
                new ExclusiveDecorator<Count.Command, Result<int>>(
                    new Count(provider.GetRequiredService<ISqlSession>(), probe),
                    provider.GetService<IUnitOfWork>(),
                    Count.Keys),
                provider.GetRequiredService<IUnitOfWork>(),
                provider.GetServices<IUnitOfWorkFailureTranslator>(),
                provider.GetServices<IConcurrencyFailureClassifier>(),
                declaration: new TransactionDeclaration(LockTimeout: lockTimeout)));
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// How many handlers are inside at once, at most; with <c>together</c>, every handler waits inside until that many
    /// are, and fails when they never are.
    /// </summary>
    protected sealed class Probe(int? together = null) {
        // Generous: the handlers only have to be inside together, which takes milliseconds when nothing serializes them.
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        private readonly TaskCompletionSource _together = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inside;
        private int _most;

        public int MostInside => Volatile.Read(ref _most);

        public async Task EnterAsync(CancellationToken ct) {
            var inside = Interlocked.Increment(ref _inside);
            int most;
            do most = Volatile.Read(ref _most);
            while (inside > most && Interlocked.CompareExchange(ref _most, inside, most) != most);

            if (together is not { } expected) return;

            if (inside == expected) _together.TrySetResult();
            await _together.Task.WaitAsync(Patience, ct);
        }

        public void Leave() {
            Interlocked.Decrement(ref _inside);
        }
    }

    /// <summary>
    /// Adds one to a counter from what it read, the read-then-write that loses increments when two run at once; the
    /// pause between read and write makes the window wide. With the exclusive stage nothing is lost.
    /// </summary>
    protected sealed class Count(ISqlSession sql, Probe probe) : IHandler<Count.Command, Result<int>> {
        public static string Key(string name) {
            return "counter:" + name;
        }

        public static IReadOnlyList<string> Keys(Command command) {
            return ExclusiveLocks.Order([string.Concat("counter:", ExclusiveLocks.Key(command.Name, nameof(Command.Name)))]);
        }

        public async ValueTask<Result<int>> HandleAsync(Command command, CancellationToken ct) {
            try {
                await probe.EnterAsync(ct);
                var counter = await sql.FindAsync(KeyCounter.ByKey(command.Name), ct);
                await Task.Delay(20, ct);
                var next = counter! with { Value = counter.Value + 1 };
                await sql.OverwriteAsync(next, ct);
                return next.Value;
            }
            finally {
                probe.Leave();
            }
        }

        public sealed record Command(string Name) : ICommand;
    }
}
