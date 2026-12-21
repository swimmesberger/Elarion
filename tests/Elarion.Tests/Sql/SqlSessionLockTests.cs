using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Testing;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0024 (locks on the SQL session) that hold on every supported database, run by a
/// derived class per database; the ones that need PostgreSQL's own locks or SQLite's busy database live in the derived
/// classes. Concurrent scenarios run their copies through <see cref="ConcurrentCalls"/>.
/// </summary>
public abstract class SqlSessionLockTests {
    protected const int Callers = 8;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A scoped session over the database, as a handler gets one.</summary>
    private protected abstract SqlSession NewSession();

    /// <summary>Registers the database for the SQL session, as an application's host does.</summary>
    protected abstract void AddDatabase(IServiceCollection services);

    protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    protected async Task<KeyOrder> StoreOrderAsync(int version = 0) {
        await using var session = NewSession();
        return await session.InsertAsync(new KeyOrder {
            Id = Guid.CreateVersion7(),
            Customer = "Ada",
            Status = KeyOrderStatus.Open,
            Version = version
        }, Ct);
    }

    protected async Task<KeyOrder?> LoadOrderAsync(Guid id) {
        await using var session = NewSession();
        return await session.FindAsync(KeyOrder.ByKey(id), Ct);
    }

    /// <summary>Runs <paramref name="work"/> in a unit of work on a new session and commits it.</summary>
    private protected async Task<T> CommitAsync<T>(
        Func<SqlSession, CancellationToken, Task<T>> work, CancellationToken ct) {
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct);
        var result = await work(session, ct);
        await scope.CommitAsync(ct);
        return result;
    }

    // ---- Hold one row while changing it ----------------------------------------------------------------

    [Theory]
    [InlineData(RowLockMode.Update)]
    [InlineData(RowLockMode.NoKeyUpdate)]
    [InlineData(RowLockMode.Share)]
    [InlineData(RowLockMode.KeyShare)]
    public async Task FindLocked_StoredOrder_ReturnsItInEveryMode(RowLockMode mode) {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();

        var found = await CommitAsync(async (session, ct) => await session.FindAsync(KeyOrder.ByKey(order.Id), mode, ct), Ct);

        found.Should().Be(order);
    }

    [Fact]
    public async Task FindLocked_NoOrderWithTheId_ReturnsNothing() {
        SkipUnlessAvailable();

        var found = await CommitAsync(async (session, ct) =>
            await session.FindAsync(KeyOrder.ByKey(Guid.CreateVersion7()), RowLockMode.NoKeyUpdate, ct), Ct);

        found.Should().BeNull();
    }

    [Fact]
    public async Task FindLocked_ManyCommandsChangeTheSameOrderAtOnce_EveryChangeIsKept() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);

        var results = await ConcurrentCalls.RunAsync(Callers, (caller, ct) => CommitAsync(async (session, inner) => {
            var held = await session.FindAsync(KeyOrder.ByKey(order.Id), RowLockMode.NoKeyUpdate, inner);
            return await session.UpdateAsync(held! with { Customer = "Caller " + caller }, inner);
        }, ct), Ct);

        results.Should().AllSatisfy(result => result.IsSuccess.Should().BeTrue());
        (await LoadOrderAsync(order.Id))!.Version.Should().Be(3 + Callers, "no change was lost");
    }

    [Fact]
    public async Task FindLockedWithVersion_AnswersTheRowAConflictOrNotFound() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);

        var (current, stale, missing) = await CommitAsync(async (session, ct) => (
            await session.FindAsync(KeyOrder.ByKey(order.Id), 3, RowLockMode.NoKeyUpdate, ct),
            await session.FindAsync(KeyOrder.ByKey(order.Id), 2, RowLockMode.NoKeyUpdate, ct),
            await session.FindAsync(KeyOrder.ByKey(Guid.CreateVersion7()), 3, RowLockMode.NoKeyUpdate, ct)), Ct);

        current.Value.Should().Be(order);
        stale.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        missing.Error.Kind.Should().Be(ErrorKind.NotFound);
    }

    // ---- Serialize on a key no row holds ---------------------------------------------------------------

    [Fact]
    public async Task AdvisoryLock_ManyCommandsCountAtOnce_NoIncrementIsLost() {
        SkipUnlessAvailable();
        var name = "counter-" + Guid.CreateVersion7().ToString("N");
        await using (var setup = NewSession()) await setup.InsertAsync(new KeyCounter { Name = name, Value = 0 }, Ct);

        await ConcurrentCalls.RunAsync(Callers, (_, ct) => CommitAsync(async (session, inner) => {
            await session.AdvisoryLockAsync("counter", name, inner);
            var counter = await session.FindAsync(KeyCounter.ByKey(name), inner);
            return await session.OverwriteAsync(counter! with { Value = counter.Value + 1 }, inner);
        }, ct), Ct);

        await using var check = NewSession();
        (await check.FindAsync(KeyCounter.ByKey(name), Ct))!.Value.Should().Be(Callers);
    }

    [Fact]
    public async Task AdvisoryLocks_InATransaction_AreTakenAndATryAnswersTrue() {
        SkipUnlessAvailable();

        var tried = await CommitAsync(async (session, ct) => {
            await session.AdvisoryLockAsync("billing-account", "1", ct);
            await session.AdvisoryLockAllAsync("invoice-family", ["b", "a", "b"], ct);
            return await session.TryAdvisoryLockAsync("statement-run", "2026-10", ct);
        }, Ct);

        tried.Should().BeTrue();
    }

    [Fact]
    public async Task AdvisoryLock_ReservedOrAmbiguousScope_IsRejected() {
        SkipUnlessAvailable();

        await CommitAsync(async (session, ct) => {
            var reserved = async () => await session.AdvisoryLockAsync("elarion.devices.pairing", "device-7", ct);
            var ambiguous = async () => await session.TryAdvisoryLockAsync("a:b", "1", ct);
            var emptySet = async () => await session.AdvisoryLockAllAsync("elarion.mine", [], ct);
            await reserved.Should().ThrowAsync<ArgumentException>();
            await ambiguous.Should().ThrowAsync<ArgumentException>();
            await emptySet.Should().ThrowAsync<ArgumentException>();
            return 0;
        }, Ct);
    }

    // ---- Refused where it would protect nothing --------------------------------------------------------

    [Fact]
    public async Task Locks_OutsideATransaction_AreRefused() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);
        await using var session = NewSession();

        var row = async () => await session.FindAsync(KeyOrder.ByKey(order.Id), RowLockMode.NoKeyUpdate, Ct);
        var versioned = async () => await session.FindAsync(KeyOrder.ByKey(order.Id), 3, RowLockMode.Update, Ct);
        var advisory = async () => await session.AdvisoryLockAsync("billing-account", "1", Ct);
        var tryAdvisory = async () => await session.TryAdvisoryLockAsync("billing-account", "1", Ct);
        var advisories = async () => await session.AdvisoryLockAllAsync("billing-account", [], Ct);

        await row.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
        await versioned.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
        await advisory.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
        await tryAdvisory.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
        await advisories.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
    }

    // ---- The concurrent test call ----------------------------------------------------------------------

    [Fact]
    public async Task SendConcurrently_EightEditsFromTheSameVersion_ExactlyOneSucceedsTheOthersConflict() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);
        await using var host = BuildHost();

        var results = await ConcurrentSends.OfTheApplicationAsync<EditOrder.Command, KeyOrder>(
            host, caller => new EditOrder.Command(order.Id, 3, "Caller " + caller), Callers, Ct);

        results.Should().ContainSingle(result => result.IsSuccess);
        results.Where(result => !result.IsSuccess)
            .Should().AllSatisfy(result => result.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict));
        (await LoadOrderAsync(order.Id)).Should().Be(results.Single(result => result.IsSuccess).Value);
    }

    /// <summary>A host with the database and one command behind the framework's transaction decorator.</summary>
    protected ServiceProvider BuildHost() {
        var services = new ServiceCollection();
        AddDatabase(services);
        services.AddScoped<IHandler<EditOrder.Command, Result<KeyOrder>>>(provider =>
            new TransactionDecorator<EditOrder.Command, Result<KeyOrder>>(
                new EditOrder(provider.GetRequiredService<ISqlSession>()),
                provider.GetRequiredService<IUnitOfWork>(),
                provider.GetServices<IUnitOfWorkFailureTranslator>(),
                provider.GetServices<IConcurrencyFailureClassifier>()));
        return services.BuildServiceProvider();
    }

    /// <summary>Saves a person's edit of an order from the version their screen showed.</summary>
    protected sealed class EditOrder(ISqlSession sql) : IHandler<EditOrder.Command, Result<KeyOrder>> {
        public async ValueTask<Result<KeyOrder>> HandleAsync(Command command, CancellationToken ct) {
            var found = await sql.FindAsync(KeyOrder.ByKey(command.Id), command.Version, ct);
            if (!found.IsSuccess) return found.Error;

            return await sql.UpdateAsync(found.Value with { Customer = command.Customer }, ct);
        }

        public sealed record Command(Guid Id, int Version, string Customer) : ICommand;
    }
}
