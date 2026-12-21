using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using AwesomeAssertions;
using Elarion.EntityFrameworkCore.BulkOperations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// The bulk fixture plus what an application that keeps session state in a command interceptor has: a login role
/// without <c>SUPERUSER</c> and <c>BYPASSRLS</c>; <c>bulk_session_rows</c> under a forced row-level security policy
/// that reads the tenant from the session setting <c>bulk.tenant</c>; and <c>bulk_actor_rows</c>, without row-level
/// security, whose <c>BEFORE INSERT</c> trigger writes the session setting <c>bulk.actor</c> into the row.
/// </summary>
public sealed class BulkSessionStateFixture : IAsyncLifetime {
    private const string Role = "bulk_session";

    private readonly BulkOperationsFixture _database = new();

    public bool IsAvailable => _database.IsAvailable;

    public string SkipReason => _database.SkipReason;

    /// <summary>The connection string of the role the policy applies to.</summary>
    public string RoleConnectionString { get; private set; } = "";

    /// <summary>The container's superuser, which row-level security never applies to.</summary>
    public string OwnerConnectionString => _database.ConnectionString;

    public async ValueTask InitializeAsync() {
        await _database.InitializeAsync();
        if (!_database.IsAvailable) return;

        // A password of this fixture's own, for a role that lives only in this fixture's container.
        var password = Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
             CREATE ROLE {Role} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS;
             CREATE TABLE bulk_session_rows ("Id" uuid PRIMARY KEY, "Tenant" text NOT NULL, "Value" integer NOT NULL);
             GRANT SELECT, INSERT, UPDATE ON bulk_session_rows TO {Role};
             ALTER TABLE bulk_session_rows ENABLE ROW LEVEL SECURITY;
             ALTER TABLE bulk_session_rows FORCE ROW LEVEL SECURITY;
             CREATE POLICY session_rows ON bulk_session_rows
                 USING ("Tenant" = current_setting('bulk.tenant', true))
                 WITH CHECK ("Tenant" = current_setting('bulk.tenant', true));
             CREATE TABLE bulk_actor_rows ("Id" uuid PRIMARY KEY, "Value" integer NOT NULL, "Actor" text);
             GRANT SELECT, INSERT, UPDATE ON bulk_actor_rows TO {Role};
             CREATE FUNCTION bulk_stamp_actor() RETURNS trigger LANGUAGE plpgsql AS $$
             BEGIN
                 NEW."Actor" := current_setting('bulk.actor', true);
                 RETURN NEW;
             END $$;
             CREATE TRIGGER bulk_actor_rows_actor BEFORE INSERT ON bulk_actor_rows
                 FOR EACH ROW EXECUTE FUNCTION bulk_stamp_actor();
             """;
        await command.ExecuteNonQueryAsync();

        RoleConnectionString = new NpgsqlConnectionStringBuilder(_database.ConnectionString) {
            Username = Role, Password = password
        }.ConnectionString;
    }

    public ValueTask DisposeAsync() {
        return _database.DisposeAsync();
    }

    /// <summary>
    /// A plain EF Core context of the role, with the interceptor of the test and, when given, a sink for EF Core's
    /// command logging; nothing of Elarion's beside the bulk package.
    /// </summary>
    public BulkSessionDbContext CreateContext(SessionStateInterceptor interceptor, Action<string>? log = null) {
        var options = new DbContextOptionsBuilder<BulkSessionDbContext>()
            .UseNpgsql(RoleConnectionString)
            .AddInterceptors(interceptor);
        if (log is not null) options.LogTo(log, [RelationalEventId.CommandExecuted]);
        return new BulkSessionDbContext(options.Options);
    }

    /// <summary>A context of the BulkInsertDbContext model under a retrying execution strategy.</summary>
    public BulkInsertDbContext CreateRetryingContext() {
        return new BulkInsertDbContext(new DbContextOptionsBuilder<BulkInsertDbContext>()
            .UseNpgsql(OwnerConnectionString, npgsql => npgsql.EnableRetryOnFailure())
            .Options);
    }

    public async Task<List<BulkTenantRow>> ReadSessionRowsAsync(IEnumerable<BulkTenantRow> rows) {
        var ids = rows.Select(r => r.Id).ToArray();
        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT "Id", "Tenant", "Value" FROM bulk_session_rows WHERE "Id" = ANY($1)""";
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        await using var reader = await command.ExecuteReaderAsync();
        var read = new List<BulkTenantRow>();
        while (await reader.ReadAsync())
            read.Add(new BulkTenantRow { Id = reader.GetGuid(0), Tenant = reader.GetString(1), Value = reader.GetInt32(2) });
        return read;
    }

    public async Task StoreSessionRowsAsync(IEnumerable<BulkTenantRow> rows) {
        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();
        foreach (var row in rows) {
            await using var command = connection.CreateCommand();
            command.CommandText = """INSERT INTO bulk_session_rows ("Id", "Tenant", "Value") VALUES ($1, $2, $3)""";
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row.Id });
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = row.Tenant });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = row.Value });
            await command.ExecuteNonQueryAsync();
        }
    }

    public async Task<Dictionary<Guid, string?>> ReadActorsAsync(IEnumerable<BulkActorRow> rows) {
        var ids = rows.Select(r => r.Id).ToArray();
        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT "Id", "Actor" FROM bulk_actor_rows WHERE "Id" = ANY($1)""";
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = ids });
        await using var reader = await command.ExecuteReaderAsync();
        var read = new Dictionary<Guid, string?>();
        while (await reader.ReadAsync()) read[reader.GetGuid(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
        return read;
    }
}

public sealed class BulkSessionDbContext(DbContextOptions<BulkSessionDbContext> options) : DbContext(options) {
    public DbSet<BulkTenantRow> SessionRows => Set<BulkTenantRow>();

    public DbSet<BulkActorRow> ActorRows => Set<BulkActorRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<BulkTenantRow>(builder => {
            builder.ToTable("bulk_session_rows");
            builder.HasKey(row => row.Id);
        });

        modelBuilder.Entity<BulkActorRow>(builder => {
            builder.ToTable("bulk_actor_rows");
            builder.HasKey(row => row.Id);
        });
    }
}

/// <summary>A row whose <see cref="Actor"/> a trigger fills from the session, whatever the insert writes.</summary>
public sealed class BulkActorRow {
    public Guid Id { get; set; }

    public int Value { get; set; }

    public string? Actor { get; set; }
}

/// <summary>
/// What an application's interceptor does to keep session state: before each command of the context, it sets the
/// session settings <c>bulk.tenant</c> and <c>bulk.actor</c> to the values of that moment, on the command's
/// connection. It also records the commands it saw.
/// </summary>
public sealed class SessionStateInterceptor : DbCommandInterceptor {
    private readonly ConcurrentQueue<SeenCommand> _seen = new();

    public string Tenant { get; set; } = "";

    public string Actor { get; set; } = "";

    public IReadOnlyList<SeenCommand> Seen => [.. _seen];

    public void Reset() {
        _seen.Clear();
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) {
        Apply(command, "Reader");
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default) {
        await ApplyAsync(command, "Reader", cancellationToken);
        return result;
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result) {
        Apply(command, "NonQuery");
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default) {
        await ApplyAsync(command, "NonQuery", cancellationToken);
        return result;
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result) {
        Apply(command, "Scalar");
        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default) {
        await ApplyAsync(command, "Scalar", cancellationToken);
        return result;
    }

    private void Apply(DbCommand command, string method) {
        using var set = CreateSet(command, method);
        set.ExecuteNonQuery();
    }

    private async Task ApplyAsync(DbCommand command, string method, CancellationToken cancellationToken) {
        await using var set = CreateSet(command, method);
        await set.ExecuteNonQueryAsync(cancellationToken);
    }

    private DbCommand CreateSet(DbCommand command, string method) {
        _seen.Enqueue(new SeenCommand(method, command.CommandText,
            [.. command.Parameters.Cast<NpgsqlParameter>().Select(p => (p.ParameterName, p.NpgsqlDbType))]));
        var set = command.Connection!.CreateCommand();
        set.Transaction = command.Transaction;
        set.CommandText = "SELECT set_config('bulk.tenant', $1, false), set_config('bulk.actor', $2, false)";
        set.Parameters.Add(new NpgsqlParameter<string> { TypedValue = Tenant });
        set.Parameters.Add(new NpgsqlParameter<string> { TypedValue = Actor });
        return set;
    }
}

/// <summary>A command the interceptor saw: how it was executed, its text, and its parameters' names and types.</summary>
public sealed record SeenCommand(string Method, string Text, IReadOnlyList<(string Name, NpgsqlDbType Type)> Parameters);

/// <summary>
/// Spec 0090, FR-035: every statement of a bulk verb but the binary copy is a command of the context, so the
/// application's command interceptors run before it and its command logging shows it, and a direct copy is preceded
/// by one such command. Here the interceptor keeps the session state a row policy and a trigger read.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BulkCommandPipelineTests(BulkSessionStateFixture fixture) : IClassFixture<BulkSessionStateFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<BulkTenantRow> NewRows(string tenant, int count) {
        return [
            .. Enumerable.Range(0, count)
                .Select(i => new BulkTenantRow { Id = Guid.CreateVersion7(), Tenant = tenant, Value = i })
        ];
    }

    private static string NewTenant() {
        return $"tenant-{Guid.CreateVersion7():N}";
    }

    private static Task<long> WriteAsync(BulkSessionDbContext context, string verb, List<BulkTenantRow> rows) {
        return verb == "Insert"
            ? context.SessionRows.ExecuteInsertAsync(rows, Ct)
            : context.SessionRows.ExecuteUpsertAsync(rows, Ct);
    }

    [Theory]
    [InlineData("Insert", "Arrays")]
    [InlineData("Insert", "Staged")]
    [InlineData("Upsert", "Arrays")]
    [InlineData("Upsert", "Staged")]
    public async Task Spec0090_FR035_TheTenantOfTheInterceptor_HoldsForTheWrite_AlsoAfterItChangesOnAnOpenConnection(
        string verb,
        string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var interceptor = new SessionStateInterceptor();
        await using var context = fixture.CreateContext(interceptor);
        await context.Database.OpenConnectionAsync(Ct);
        using var forced = BulkMechanisms.Force(mechanism);

        var first = NewTenant();
        var second = NewTenant();
        var ofFirst = NewRows(first, 5);
        interceptor.Tenant = first;
        (await WriteAsync(context, verb, ofFirst)).Should().Be(5);

        // The same open connection, its session still set to the first tenant: the interceptor sets the second.
        interceptor.Tenant = second;
        var lateOfFirst = NewRows(first, 3);
        var refused = async () => await WriteAsync(context, verb, lateOfFirst);
        (await refused.Should().ThrowAsync<PostgresException>()).Which.SqlState
            .Should().Be(PostgresErrorCodes.InsufficientPrivilege, "the policy checks the rows against the second tenant");

        var ofSecond = NewRows(second, 4);
        (await WriteAsync(context, verb, ofSecond)).Should().Be(4);

        (await fixture.ReadSessionRowsAsync([.. ofFirst, .. lateOfFirst, .. ofSecond]))
            .Should().BeEquivalentTo([.. ofFirst, .. ofSecond]);
    }

    // PostgreSQL arbitrates the conflict over every row, the other tenant's included, and then requires the stored
    // row to pass the update's USING: INSERT … ON CONFLICT DO UPDATE answers a row it may not update with an error
    // (42501, "new row violates row-level security policy (USING expression)"), not a silent skip as UPDATE does.
    [Theory]
    [InlineData("Arrays")]
    [InlineData("Staged")]
    public async Task Spec0090_FR035_AnUpsertWhoseKeyIsStoredForAnotherTenant_CannotUpdateThatRow(string mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var owner = NewTenant();
        var stored = NewRows(owner, 1);
        await fixture.StoreSessionRowsAsync(stored);

        var interceptor = new SessionStateInterceptor { Tenant = NewTenant() };
        await using var context = fixture.CreateContext(interceptor);
        using var forced = BulkMechanisms.Force(mechanism);
        var fresh = NewRows(interceptor.Tenant, 2);
        List<BulkTenantRow> incoming = [new() { Id = stored[0].Id, Tenant = interceptor.Tenant, Value = 99 }, .. fresh];
        var act = async () => await context.SessionRows.ExecuteUpsertAsync(incoming, Ct);

        var error = (await act.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        error.MessageText.Should().Contain("row-level security policy (USING expression)");
        (await fixture.ReadSessionRowsAsync(incoming)).Should().BeEquivalentTo(stored, "nothing of the call is stored");

        // The control: without the other tenant's key, the same tenant's rows are accepted.
        (await context.SessionRows.ExecuteUpsertAsync(fresh, Ct)).Should().Be(2);
        (await fixture.ReadSessionRowsAsync(incoming)).Should().BeEquivalentTo([.. stored, .. fresh]);
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("list")]
    public async Task Spec0090_FR035_ADirectCopy_RunsWithTheActorTheInterceptorSetForThatCall(string source) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var interceptor = new SessionStateInterceptor();
        await using var context = fixture.CreateContext(interceptor);
        await context.Database.OpenConnectionAsync(Ct);

        interceptor.Actor = "alice";
        var byAlice = NewActorRows(source == "list" ? BulkWriteExecutor.InsertArrayThreshold + 1 : 20);
        await InsertAsync(byAlice);
        interceptor.Actor = "bob";
        var byBob = NewActorRows(source == "list" ? BulkWriteExecutor.InsertArrayThreshold + 1 : 20);
        await InsertAsync(byBob);

        var actors = await fixture.ReadActorsAsync([.. byAlice, .. byBob]);
        byAlice.Select(r => actors[r.Id]).Should().AllBe("alice");
        byBob.Select(r => actors[r.Id]).Should().AllBe("bob");
        interceptor.Seen.Should().HaveCount(2, "each direct call sends the one row-level security check before its copy")
            .And.AllSatisfy(c => c.Text.Should().Contain("row_security_active"));
        return;

        async Task InsertAsync(List<BulkActorRow> rows) {
            var written = source == "list"
                ? await context.ActorRows.ExecuteInsertAsync(rows, Ct)
                : await context.ActorRows.ExecuteInsertAsync(rows.ToAsyncEnumerable(), Ct);
            written.Should().Be(rows.Count);
        }
    }

    private static List<BulkActorRow> NewActorRows(int count) {
        return [.. Enumerable.Range(0, count).Select(i => new BulkActorRow { Id = Guid.CreateVersion7(), Value = i })];
    }

    [Theory]
    [InlineData("Insert")]
    [InlineData("Upsert")]
    public async Task Spec0090_FR035_CommandLogging_ShowsTheInsertOfABulkCall(string verb) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var logged = new ConcurrentQueue<string>();
        var interceptor = new SessionStateInterceptor { Tenant = NewTenant() };
        await using var context = fixture.CreateContext(interceptor, logged.Enqueue);
        await WriteAsync(context, verb, NewRows(interceptor.Tenant, 3));

        // The sink takes CommandExecuted events only.
        logged.Should().ContainSingle(message => message.Contains("INSERT INTO bulk_session_rows"))
            .Which.Should().Contain("Executed DbCommand");
    }

    // The interceptor runs once for each command the call sends through the pipeline: the arrays' one statement; the
    // staged create, insert and drop; the row-level security check before the staged ones when the check decides;
    // and before a direct copy that check alone. A read-back's statement is a reader command (spec 0090, FR-024).
    [Theory]
    [InlineData("ArraysInsert", new[] { "NonQuery" })]
    [InlineData("ArraysUpsert", new[] { "NonQuery" })]
    [InlineData("StagedUpsert", new[] { "NonQuery", "NonQuery", "NonQuery" })]
    [InlineData("StagedInsertUnderRowSecurity", new[] { "Scalar", "NonQuery", "NonQuery", "NonQuery" })]
    [InlineData("DirectInsert", new[] { "Scalar" })]
    [InlineData("ArraysInsertReadBack", new[] { "Reader" })]
    [InlineData("ArraysUpsertReadBack", new[] { "Reader" })]
    [InlineData("StagedUpsertReadBack", new[] { "NonQuery", "Reader", "NonQuery" })]
    public async Task Spec0090_FR035_TheInterceptorRunsOncePerPipelineCommandOfTheCall(string call, string[] methods) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var interceptor = new SessionStateInterceptor { Tenant = NewTenant(), Actor = "carol" };
        await using var context = fixture.CreateContext(interceptor);
        var rows = NewRows(interceptor.Tenant, 10);
        using var forced = BulkMechanisms.Force(call.StartsWith("Staged", StringComparison.Ordinal) &&
                                                call.EndsWith("ReadBack", StringComparison.Ordinal)
            ? "Staged"
            : null);
        var written = call switch {
            "ArraysInsert" => await context.SessionRows.ExecuteInsertAsync(rows, Ct),
            "ArraysUpsert" => await context.SessionRows.ExecuteUpsertAsync(rows, Ct),
            "ArraysInsertReadBack" => await context.SessionRows.ExecuteInsertReadBackAsync(rows, Ct),
            "ArraysUpsertReadBack" or "StagedUpsertReadBack" => await context.SessionRows.ExecuteUpsertReadBackAsync(rows, Ct),
            "StagedUpsert" => await context.SessionRows.ExecuteUpsertAsync(rows.ToAsyncEnumerable(), Ct),
            "StagedInsertUnderRowSecurity" => await context.SessionRows.ExecuteInsertAsync(rows.ToAsyncEnumerable(), Ct),
            _ => await context.ActorRows.ExecuteInsertAsync(NewActorRows(10).ToAsyncEnumerable(), Ct)
        };

        written.Should().Be(10);
        interceptor.Seen.Select(c => c.Method).Should().Equal(methods);
        if (call.StartsWith("Arrays", StringComparison.Ordinal)) {
            // One typed array parameter per column, positional: none is lost on the way through EF Core's command.
            interceptor.Seen[0].Parameters.Should().HaveCount(3)
                .And.AllSatisfy(p => {
                    p.Name.Should().BeEmpty();
                    p.Type.Should().HaveFlag(NpgsqlDbType.Array);
                });
            interceptor.Seen[0].Text.Should().Contain("unnest($1, $2, $3)");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0090_FR009_AStagedCallUnderARetryingExecutionStrategy_LeavesTheContextAsItFoundIt(bool open) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var context = fixture.CreateRetryingContext();
        if (open) await context.Database.OpenConnectionAsync(Ct);
        var run = Guid.CreateVersion7().ToString("N");
        var counters = Enumerable.Range(0, 10)
            .Select(i => new BulkCounter { Id = Guid.CreateVersion7(), Key = $"retry-{run}-{i}", Count = i })
            .ToList();

        (await context.Counters.ExecuteInsertAsync(counters.Take(5).ToAsyncEnumerable(), Ct)).Should().Be(5);
        (await context.Counters.ExecuteUpsertAsync(counters.ToAsyncEnumerable(), Ct)).Should().Be(10);

        context.Database.CurrentTransaction.Should().BeNull("the call's own transaction is gone with the call");
        context.Database.GetDbConnection().State.Should().Be(open ? ConnectionState.Open : ConnectionState.Closed);
        // The retrying strategy refuses SaveChanges while a transaction it does not wrap is open.
        context.Counters.Add(new BulkCounter { Id = Guid.CreateVersion7(), Key = $"retry-{run}-tracked", Count = 1 });
        (await context.SaveChangesAsync(Ct)).Should().Be(1);
    }
}
