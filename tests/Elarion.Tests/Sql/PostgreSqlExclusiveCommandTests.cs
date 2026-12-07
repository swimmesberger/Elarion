using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Spec 0029 on PostgreSQL: the shared scenarios, and the ones that need PostgreSQL's advisory locks — commands on
/// different keys run at the same time, the key is the documented hash, and a lock timeout given to the lock bounds that
/// wait only.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlExclusiveCommandTests(PostgreSqlKeyStatementsFixture fixture)
    : ExclusiveCommandTests, IClassFixture<PostgreSqlKeyStatementsFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    protected override void AddDatabase(IServiceCollection services, bool impatient) {
        // A data source of the host's own: the container disposes the one it is given.
        services.AddElarionPostgreSql(fixture.ConnectionString);
    }

    [Fact]
    public async Task DifferentKeys_ManyCommandsAtOnce_RunAtTheSameTime() {
        SkipUnlessAvailable();
        var names = new List<string>();
        for (var i = 0; i < Callers; i++) names.Add(await StoreCounterAsync());
        // Each command waits inside its transaction, holding its key, until all are inside: commands that ran one after
        // another would wait there until the probe's patience ends, and fail.
        var probe = new Probe(together: Callers);
        await using var host = BuildHost(probe);

        var results = await ConcurrentCalls.SendAsync<Count.Command, int>(
            host, caller => new Count.Command(names[caller]), Callers, cancellationToken: Ct);

        results.Should().AllSatisfy(result => result.Value.Should().Be(1));
        probe.MostInside.Should().Be(Callers, "commands on different keys do not wait for each other");
    }

    [Fact]
    public async Task SeveralKeys_InEitherOrderOfTheMembers_AreTakenInOneOrder_AndNeverWaitInACircle() {
        SkipUnlessAvailable();
        var first = await StoreCounterAsync();
        var second = await StoreCounterAsync();
        var services = new ServiceCollection();
        AddDatabase(services, impatient: false);
        services.AddScoped<IHandler<CountBoth.Command, Result<int>>>(provider =>
            new TransactionDecorator<CountBoth.Command, Result<int>>(
                new ExclusiveDecorator<CountBoth.Command, Result<int>>(
                    new CountBoth(provider.GetRequiredService<ISqlSession>()),
                    provider.GetService<IUnitOfWork>(),
                    CountBoth.Keys),
                provider.GetRequiredService<IUnitOfWork>(),
                provider.GetServices<IUnitOfWorkFailureTranslator>(),
                provider.GetServices<IConcurrencyFailureClassifier>(),
                declaration: new TransactionDeclaration(Retries: 0)));
        await using var host = services.BuildServiceProvider();

        // Half the commands name the counters one way round, half the other: taken in the order of the members, two of
        // them would each hold one and wait for the other, and PostgreSQL would end one as a deadlock.
        var results = await ConcurrentCalls.SendAsync<CountBoth.Command, int>(host, caller => caller % 2 == 0
            ? new CountBoth.Command(first, second)
            : new CountBoth.Command(second, first), Callers, cancellationToken: Ct);

        results.Should().AllSatisfy(result => result.IsSuccess.Should().BeTrue());
        (await LoadCounterAsync(first)).Should().Be(Callers);
        (await LoadCounterAsync(second)).Should().Be(Callers);
    }

    [Fact]
    public async Task TheKey_IsTheDocumentedHashOfScopeAndKey() {
        SkipUnlessAvailable();
        await using var holder = NewSession();
        IUnitOfWork holding = holder;
        await using var held = await holding.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var key = Guid.CreateVersion7().ToString();

        await holding.AdvisoryLockAsync(["settlement:" + key], null, Ct);

        (await TryRawAsync("settlement:" + key)).Should().BeFalse("the key is hashtextextended('scope:key', 0)");
        var sameAsTheSession = async () => {
            await using var other = NewSession();
            IUnitOfWork otherUnit = other;
            await using var scope = await otherUnit.BeginAsync(
                new UnitOfWorkOptions { LockTimeout = TimeSpan.FromMilliseconds(100) }, Ct);
            await other.AdvisoryLockAsync("settlement", key, Ct);
        };
        (await sameAsTheSession.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("55P03");
    }

    [Fact]
    public async Task ALockTimeoutGivenToTheLock_BoundsThatWaitOnly_AndTheTransactionKeepsItsOwn() {
        SkipUnlessAvailable();
        var key = "settlement:" + Guid.CreateVersion7();
        await using var holder = NewSession();
        IUnitOfWork holding = holder;
        await using var held = await holding.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await holding.AdvisoryLockAsync([key], null, Ct);

        // The idempotency stage leaves the database's own setting (no limit) behind its claim.
        await using var contender = NewSession();
        IUnitOfWork contending = contender;
        await using (var scope = await contending.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            var waiting = async () => await contending.AdvisoryLockAsync([key], TimeSpan.FromMilliseconds(200), Ct);
            (await waiting.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("55P03");
        }

        await using var free = NewSession();
        IUnitOfWork freeUnit = free;
        await using var freeScope = await freeUnit.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var before = await free.ExecuteScalarAsync<string>($"SELECT current_setting('lock_timeout')", Ct);
        await freeUnit.AdvisoryLockAsync(["settlement:" + Guid.CreateVersion7()], TimeSpan.FromMilliseconds(200), Ct);
        (await free.ExecuteScalarAsync<string>($"SELECT current_setting('lock_timeout')", Ct)).Should().Be(before);
    }

    /// <summary>Adds one to two counters, each read and then written, as a transfer changes two accounts.</summary>
    private sealed class CountBoth(ISqlSession sql) : IHandler<CountBoth.Command, Result<int>> {
        // As the generator writes it for [Exclusive("counter", nameof(Command.From), nameof(Command.To))].
        public static IReadOnlyList<string> Keys(Command command) {
            return ExclusiveLocks.Order([
                string.Concat("counter:", ExclusiveLocks.Key(command.From, nameof(Command.From))),
                string.Concat("counter:", ExclusiveLocks.Key(command.To, nameof(Command.To)))
            ]);
        }

        public async ValueTask<Result<int>> HandleAsync(Command command, CancellationToken ct) {
            foreach (var name in new[] { command.From, command.To }) {
                var counter = await sql.FindAsync(KeyCounter.ByKey(name), ct);
                await Task.Delay(5, ct);
                await sql.OverwriteAsync(counter! with { Value = counter.Value + 1 }, ct);
            }

            return 2;
        }

        public sealed record Command(string From, string To) : ICommand;
    }

    // Tries the advisory lock on the hash of the text from a transaction of its own, outside the framework.
    private async Task<bool> TryRawAsync(string text) {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = text });
        return (bool)(await command.ExecuteScalarAsync(Ct))!;
    }
}
