using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Idempotency;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// The exclusive stage of spec 0029 without a database: the keys of a request, the stage's refusals, and the in-memory
/// unit of work, which keeps a lock per key so a handler test still excludes. The database scenarios are in
/// <c>ExclusiveCommandTests</c>.
/// </summary>
public sealed class ExclusiveDecoratorTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Order_SortsTheKeysOrdinally_AndDropsDuplicates() {
        ExclusiveLocks.Order(["b:2", "a:1", "b:2", "B:3", "a:1"]).Should().Equal("B:3", "a:1", "b:2");
        ExclusiveLocks.Order(["only:1"]).Should().Equal("only:1");
    }

    [Fact]
    public void Key_WritesEachKindOfValueAsInvariantText() {
        var id = Guid.CreateVersion7();

        ExclusiveLocks.Key(id).Should().Be(id.ToString("D"));
        ExclusiveLocks.Key(-42L).Should().Be("-42");
        ExclusiveLocks.Key(ulong.MaxValue).Should().Be("18446744073709551615");
        ExclusiveLocks.Key("client-7", "Client").Should().Be("client-7");
        var missing = () => ExclusiveLocks.Key(null, "Client");
        missing.Should().Throw<InvalidOperationException>().WithMessage("*'Client'*null*");
    }

    [Fact]
    public void WithoutAUnitOfWork_TheStageIsRefused() {
        var build = () => new ExclusiveDecorator<Ping, Result<int>>(new PingHandler(), null, _ => ["ping:"]);

        build.Should().Throw<InvalidOperationException>().WithMessage("*[Exclusive]*no unit of work*");
    }

    [Fact]
    public async Task AUnitOfWorkThatCannotLock_RefusesTheCommand() {
        var stage = new ExclusiveDecorator<Ping, Result<int>>(new PingHandler(), new NoLocks(), _ => ["ping:"]);

        var handle = async () => await stage.HandleAsync(new Ping(), Ct);

        await handle.Should().ThrowAsync<NotSupportedException>().WithMessage("*cannot take advisory locks*");
    }

    [Fact]
    public async Task InMemory_ALockIsHeldUntilTheOutermostScopeEnds_AndThenTakenByTheNext() {
        await using var provider = InMemoryHost();
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();
        var holder = first.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var waiter = second.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var held = await holder.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await holder.AdvisoryLockAsync(["settlement:1"], null, Ct);

        await using var waiting = await waiter.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var lockTask = waiter.AdvisoryLockAsync(["settlement:1"], null, Ct).AsTask();
        await Task.Delay(50, Ct);
        lockTask.IsCompleted.Should().BeFalse("the key is held by the other unit of work");

        await held.CommitAsync(Ct);
        await held.DisposeAsync();
        await lockTask.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task InMemory_OtherKeysAndTheSameUnitOfWork_DoNotWait() {
        await using var provider = InMemoryHost();
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();
        var holder = first.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var other = second.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var held = await holder.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await holder.AdvisoryLockAsync(["settlement:1"], null, Ct);

        // A nested command of the same scope joins the transaction and takes the same key again, as on PostgreSQL.
        await using (await holder.BeginAsync(UnitOfWorkOptions.Default, Ct))
            await holder.AdvisoryLockAsync(["settlement:1", "settlement:2"], TimeSpan.FromMilliseconds(100), Ct);

        await using var otherScope = await other.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await other.AdvisoryLockAsync(["settlement:3"], TimeSpan.FromMilliseconds(100), Ct);
    }

    [Fact]
    public async Task InMemory_AWaitPastTheLockTimeout_AnswersLocked() {
        await using var provider = InMemoryHost();
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();
        var holder = first.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var held = await holder.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await holder.AdvisoryLockAsync(["ping:"], null, Ct);

        var unitOfWork = second.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var command = new TransactionDecorator<Ping, Result<int>>(
            new ExclusiveDecorator<Ping, Result<int>>(new PingHandler(), unitOfWork, _ => ["ping:"]),
            unitOfWork,
            [],
            second.ServiceProvider.GetServices<IConcurrencyFailureClassifier>(),
            declaration: new TransactionDeclaration(LockTimeout: TimeSpan.FromMilliseconds(100)));
        var result = await command.HandleAsync(new Ping(), Ct);

        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyLocked);
    }

    [Fact]
    public async Task InMemory_ALockOutsideAUnitOfWork_IsRefused() {
        await using var provider = InMemoryHost();
        await using var scope = provider.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        var lockOutside = async () => await unitOfWork.AdvisoryLockAsync(["ping:"], null, Ct);

        await lockOutside.Should().ThrowAsync<InvalidOperationException>().WithMessage("*open unit of work*");
    }

    [Fact]
    public void InMemory_TheTimeoutCarriesTheCodeOfALockNotAvailable() {
        DbException exception = new InMemoryLockNotAvailableException("ping:", TimeSpan.FromMilliseconds(100));

        exception.SqlState.Should().Be("55P03");
    }

    private static ServiceProvider InMemoryHost() {
        var services = new ServiceCollection();
        services.AddElarionInMemoryStores();
        services.AddSingleton<IConcurrencyFailureClassifier>(SqlStateConcurrencyFailureClassifier.Instance);
        return services.BuildServiceProvider();
    }

    private sealed record Ping : ICommand;

    private sealed class PingHandler : IHandler<Ping, Result<int>> {
        public ValueTask<Result<int>> HandleAsync(Ping request, CancellationToken ct) {
            return ValueTask.FromResult<Result<int>>(1);
        }
    }

    private sealed class NoLocks : IUnitOfWork {
        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            throw new InvalidOperationException("Not begun in this test.");
        }
    }
}
