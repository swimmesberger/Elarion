using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.SqlTenancy;
using Elarion.Tests.SqlTenancy.Steps;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping.Vectors;

/// <summary>Docker-gated fixture: a server that brings pgvector, the image of the time series sample.</summary>
public sealed class VectorFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private int _databases;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    /// <summary>The host whose own migration created the types.</summary>
    public ServiceProvider Host { get; private set; } = null!;

    public async ValueTask InitializeAsync() {
        try {
            _container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("timescale/timescaledb:latest-pg17").Build());
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer with pgvector unavailable (Docker required): {ex.Message}";
            return;
        }

        Host = Services(await CreateDatabaseAsync());
        await using (var before = new SqlSession(Host.GetRequiredService<ISqlDatabase>())) {
            // Connected before the types exist, as a host is that asks its database whether it is there.
            await before.QueryValueAsync<int>($"SELECT 1");
        }

        await Host.GetRequiredService<IMigrationRunner>().MigrateAsync();
        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        if (Host is not null) await Host.DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }

    public static ServiceProvider Services(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        services.AddCodeMigration<EmbeddedTables>();
        services.AddCodeMigration<ArticleTables>();
        return services.BuildServiceProvider();
    }

    public async Task<string> CreateDatabaseAsync() {
        var name = $"vector_test_{Interlocked.Increment(ref _databases)}";
        var server = _container!.GetConnectionString();
        await using var connection = new NpgsqlConnection(server);
        await connection.OpenAsync();
        // Not the image's own template: its extension keeps background workers that a new database waits for.
        await using var command = new NpgsqlCommand($"CREATE DATABASE {name} TEMPLATE template0", connection) {
            CommandTimeout = 120
        };
        await command.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
    }
}

/// <summary>
/// Vector columns as <c>float[]</c> (spec 0166, FR-020 to FR-022) and types that a migration of the same process created
/// (FR-024), on PostgreSQL with pgvector.
/// </summary>
[Trait("Category", "Integration")]
public sealed class VectorColumnTests(VectorFixture fixture) : IClassFixture<VectorFixture> {
    private static readonly float[] First = [1f, -0.5f, 3.25f];
    private static readonly float[] Second = [0.1f, 1e-3f, -7f];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SqlSession NewSession(IServiceProvider? host = null) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return new SqlSession((host ?? fixture.Host).GetRequiredService<ISqlDatabase>());
    }

    private static EmbeddedNote Note(float[]? embedding, float[]? half = null, float[]? plain = null) {
        return new EmbeddedNote {
            Id = Guid.CreateVersion7(), Title = "note", Embedding = embedding, Half = half, Plain = plain
        };
    }

    // What a halfvec keeps of the numbers.
    private static float[] Halved(float[] numbers) {
        return [.. numbers.Select(static number => (float)(Half)number)];
    }

    private static async Task ReadsBackAsync(ISqlSession db, EmbeddedNote written) {
        var read = await db.FindAsync(EmbeddedNote.ByKey(written.Id), Ct);
        read!.Embedding.Should().Equal(written.Embedding);
        read.Half.Should().Equal(written.Half is null ? null : Halved(written.Half));
        read.Plain.Should().Equal(written.Plain);
    }

    // ---- Every generated statement ----

    [Fact]
    public async Task ARowKeepsItsVectors_WhicheverStatementWroteIt() {
        await using var db = NewSession();
        var inserted = Note(First, Second, First);
        await db.InsertAsync(inserted, Ct);
        await ReadsBackAsync(db, inserted);

        EmbeddedNote[] many = [Note(First, First, Second), Note(null), Note(Second, null, null)];
        await db.InsertManyAsync(many, cancellationToken: Ct);
        foreach (var note in many) await ReadsBackAsync(db, note);

        EmbeddedNote[] copied = [Note(Second, First), Note(null, null, First), Note(First)];
        (await db.CopyInAsync(copied, Ct)).Should().Be(3);
        foreach (var note in copied) await ReadsBackAsync(db, note);

        var whole = (await db.FindAsync(EmbeddedNote.ByKey(inserted.Id), Ct))! with { Embedding = Second, Half = null };
        (await db.UpdateAsync(whole, Ct)).IsSuccess.Should().BeTrue();
        await ReadsBackAsync(db, whole);

        await db.UpdateAsync(EmbeddedNote.ByKey(inserted.Id), EmbeddedNote.Set.Half(First), EmbeddedNote.Set.Embedding(null));
        await ReadsBackAsync(db, whole with { Embedding = null, Half = First });

        var word = new EmbeddedWord { Id = Guid.CreateVersion7(), Embedding = First };
        (await db.UpsertAsync(word, Ct)).Embedding.Should().Equal(First);
        (await db.UpsertAsync(word with { Embedding = Second }, Ct)).Embedding.Should().Equal(Second);
        await db.UpsertManyAsync([word], Ct);
        (await db.FindAsync(EmbeddedWord.ByKey(word.Id), Ct))!.Embedding.Should().Equal(First);
    }

    // A vector longer than the buffer of a connection.
    [Fact]
    public async Task AVectorOfTheLargestSize_IsWrittenAndRead() {
        await using var db = NewSession();
        await db.ExecuteAsync($"CREATE TEMP TABLE large_notes (LIKE embedded_notes)", Ct);
        await db.ExecuteAsync($"ALTER TABLE large_notes ALTER embedding TYPE vector(16000), ALTER half TYPE halfvec(16000)", Ct);
        var numbers = Enumerable.Range(0, 16000).Select(static i => i / 8f).ToArray();

        await db.ExecuteAsync(
            $"INSERT INTO large_notes (id, title, embedding, half, version) VALUES (gen_random_uuid(), 'large', {SqlArray.Of(numbers)}, {SqlArray.Of(numbers)}, 1)",
            Ct);
        var read = await db.QuerySingleOrDefaultAsync<EmbeddedNote>($"SELECT * FROM large_notes", Ct);

        read!.Embedding.Should().Equal(numbers);
        read.Half.Should().Equal(Halved(numbers));
    }

    [Fact]
    public async Task ANumberTooLargeForAHalfVector_IsRefusedByTheServer() {
        await using var db = NewSession();

        var write = async () => await db.InsertAsync(Note(null, [1e6f, 0, 0]), Ct);

        await write.Should().ThrowAsync<PostgresException>();
    }

    [Fact]
    public async Task TheNearestRowsComeFirst() {
        await using var db = NewSession();
        var title = Guid.CreateVersion7().ToString();
        float[][] embeddings = [[1, 0, 0], [0, 1, 0], [0.9f, 0.1f, 0]];
        await db.InsertManyAsync(embeddings.Select(e => Note(e) with { Title = title }), cancellationToken: Ct);
        float[] asked = [1, 0.05f, 0];

        var near = await db.QueryAsync<EmbeddedNote>(
            $"{EmbeddedNote.Select} WHERE title = {title} ORDER BY embedding <=> {SqlArray.Of(asked)}::vector LIMIT 2", Ct);
        var declared = await db.RunAsync(NearestNotes.Of(title, asked), Ct);

        near.Select(static note => note.Embedding![0]).Should().Equal(1, 0.9f);
        declared.Select(static note => note.Embedding![0]).Should().Equal(1, 0.9f);
    }

    // FR-022: nothing but the type name makes a float[] a vector.
    [Fact]
    public async Task AFloatArrayWithoutATypeName_IsARealArray() {
        await using var db = NewSession();

        (await db.QueryValueAsync<string>($"SELECT pg_typeof({SqlArray.Of(First)})::text", Ct)).Should().Be("real[]");
        (await db.QueryValueAsync<bool>($"SELECT {2f} = ANY({SqlArray.Of(First)})", Ct)).Should().BeFalse();
    }

    // ---- Data sources ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHostsOwnBuilder_TurnsVectorsOnWithOneCall(bool slim) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync();
        await using (var host = VectorFixture.Services(connectionString)) {
            await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        }

        await using var own = slim
            ? new NpgsqlSlimDataSourceBuilder(connectionString).EnableVectors().Build()
            : new NpgsqlDataSourceBuilder(connectionString).EnableVectors().Build();
        await using var db = new SqlSession(new DataSourceSqlDatabase(own));
        var word = new EmbeddedWord { Id = Guid.CreateVersion7(), Embedding = First };
        await db.InsertAsync(word, Ct);

        (await db.FindAsync(EmbeddedWord.ByKey(word.Id), Ct))!.Embedding.Should().Equal(First);
    }

    // ---- Types a migration creates ----

    [Fact]
    public async Task TheHostThatCreatedTheTypes_UsesThemWithoutARestart() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var host = VectorFixture.Services(await fixture.CreateDatabaseAsync());
        await using (var before = NewSession(host)) await before.QueryValueAsync<int>($"SELECT 1", Ct);

        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        await WritesEveryTypeAsync(host);
    }

    // The second host connected while the types did not exist, waited, and found nothing left to do.
    [Fact]
    public async Task AHostThatWaitedForAnother_UsesTheTypesToo() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync();
        await using var first = VectorFixture.Services(connectionString);
        await using var second = VectorFixture.Services(connectionString);
        await using (var before = NewSession(second)) await before.QueryValueAsync<int>($"SELECT 1", Ct);

        await first.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        (await second.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct)).Should().BeEmpty();

        await WritesEveryTypeAsync(first);
        await WritesEveryTypeAsync(second);
    }

    // The step before opens the connections that serve the tenant, as a code step with a session of its own does.
    [Fact]
    public async Task ATenantsStore_UsesTheTypesOfItsMigration() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync();
        var services = TenantHost.Register(s => s.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog)));
        services.AddCodeMigration<EmbeddedTenantTable>();
        await using var host = services.BuildServiceProvider();
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        await host.GetRequiredService<ITenantStores>().ProvisionAsync("acme", cancellationToken: Ct);

        await using var scope = host.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<Elarion.Abstractions.MultiTenancy.ITenantContext>().Scope("acme");
        var db = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var word = new EmbeddedWord { Id = Guid.CreateVersion7(), Embedding = Second };
        await db.InsertAsync(word, Ct);

        (await db.FindAsync(EmbeddedWord.ByKey(word.Id), Ct))!.Embedding.Should().Equal(Second);
    }

    private async Task WritesEveryTypeAsync(IServiceProvider host) {
        await using var db = NewSession(host);
        var note = Note(First, Second);
        await db.InsertAsync(note, Ct);
        await ReadsBackAsync(db, note);

        var typed = new TypedNote { Id = Guid.CreateVersion7(), Label = "Urgent", Mood = NoteMood.Busy };
        await db.InsertAsync(typed, Ct);
        (await db.QuerySingleOrDefaultAsync<TypedNote>($"{TypedNote.Select} WHERE id = {typed.Id} AND label = {"URGENT"}::citext", Ct))
            .Should().Be(typed);
    }
}

/// <summary>A fixed statement with a vector parameter.</summary>
internal static partial class NearestNotes {
    [SqlQuery("""
        SELECT id, title, embedding, half, plain, version FROM embedded_notes
        WHERE title = @title ORDER BY embedding <=> @asked::vector LIMIT 2
        """)]
    public static partial SqlQuery<List<EmbeddedNote>> Of(string title, float[] asked);
}
