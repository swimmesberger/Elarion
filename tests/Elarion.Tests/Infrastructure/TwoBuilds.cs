using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Hosting;
using Elarion.Journals;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.Devices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Infrastructure;

/// <summary>
/// Two nodes of a rolling deployment on one database (spec 0161): <see cref="ElarionTestFixture.Services"/> is the node of the
/// newer build, <see cref="Older"/> the one of the build before. Neither runs a worker: a test says which node takes what is
/// due, by the clock both share.
/// </summary>
/// <param name="pool">Which nodes share a database: those with the same packages, since a reset keeps the histories of the host's own plan only.</param>
/// <param name="postgreSql">Whether the database is PostgreSQL rather than SQLite.</param>
/// <param name="add">Adds the packages and the module to either node.</param>
/// <param name="older">What is different in the build before.</param>
internal sealed class TwoBuilds(string pool, bool postgreSql, Action<IElarionBuilder> add, Action<IServiceCollection> older)
    : ElarionTestFixture(postgreSql ? PostgreSqlTestServer.Default : SqliteTestServer.Default) {
    private const int MaxCalls = 200;

    private IHost? _newer;
    private IHost? _older;

    protected override string DatabasePool => pool;

    // PostgreSQL keeps microseconds.
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10 * 10, TimeSpan.Zero));

    public IServiceProvider Older => _older!.Services;

    /// <summary>What both nodes logged.</summary>
    public CollectedLogs Logs { get; } = new("Elarion");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Creates the database and both nodes, or skips the test without Docker.</summary>
    public async Task<TwoBuilds> StartAsync() {
        await InitializeAsync();
        Assert.SkipWhen(UnavailableReason is not null, UnavailableReason ?? "");
        return this;
    }

    /// <summary>The node of the older build takes the messages that are due.</summary>
    public Task<IReadOnlyList<QueueCallReport>> OlderRunsAsync() {
        return RunDueAsync(Older);
    }

    /// <summary>The node of the newer build takes the messages that are due.</summary>
    public Task<IReadOnlyList<QueueCallReport>> NewerRunsAsync() {
        return RunDueAsync(Services);
    }

    /// <summary>The node of the older build reads the journals, and tries what waits in the private queues.</summary>
    public Task<IReadOnlyList<JournalCallReport>> OlderReadsAsync() {
        return ReadAsync(Older);
    }

    /// <summary>The node of the newer build reads the journals, and tries what waits in the private queues.</summary>
    public Task<IReadOnlyList<JournalCallReport>> NewerReadsAsync() {
        return ReadAsync(Services);
    }

    public Task<T> InAsync<T>(Func<IServiceProvider, Task<T>> work) {
        return RunInScopeAsync((services, _) => work(services), cancellationToken: Ct);
    }

    public Task<EnqueuedMessage> SendAsync<T>(T message) where T : class {
        return InAsync(services => services.GetRequiredService<IQueue<T>>().EnqueueAsync(message, Ct).AsTask());
    }

    public Task<MessageInfo?> FindAsync(Guid id) {
        return InAsync(async services => (await services.GetRequiredService<IQueueStore>().FindAsync([id], Ct)).SingleOrDefault());
    }

    /// <summary>The messages that wait, run or are dead, oldest first.</summary>
    public Task<MessageInfo[]> MessagesAsync(string prefix) {
        return InAsync(async services => (await services.GetRequiredService<IQueueStore>().ListAsync(new MessageFilter { NamePrefix = prefix }, Ct))
            .OrderBy(static info => info.Id).ToArray());
    }

    /// <summary>
    /// A build whose type is older than the message: it cannot read the values <paramref name="unknown"/> names, as when an enum
    /// has got a value since.
    /// </summary>
    public static void CannotRead<T>(IServiceCollection services, Predicate<T> unknown) {
        services.ConfigureElarionJson(options => {
            var before = options.PostConfigure;
            options.PostConfigure = json => {
                before?.Invoke(json);
                json.Converters.Add(new OlderTypeConverter<T>(unknown));
            };
        });
    }

    protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
        _newer = Build(database, static _ => { });
        _older = Build(database, older);
        return ValueTask.FromResult(_newer.Services);
    }

    protected override ValueTask StopHostAsync() {
        _newer?.Dispose();
        _older?.Dispose();
        return ValueTask.CompletedTask;
    }

    private IHost Build(ElarionTestDatabase database, Action<IServiceCollection> change) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Configuration["Elarion:Queues:RunWorker"] = "false";
        builder.Configuration["Elarion:Journals:RunWorker"] = "false";
        builder.Services.AddLogging(logging => logging.AddProvider(Logs));
        builder.Services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        ElarionComposition.Compose(builder, elarion => {
            if (postgreSql) elarion.UsePostgreSql(database.ConnectionString);
            else elarion.UseSqlite(database.ConnectionString);
        }, elarion => {
            elarion.Services.AddSingleton<TimeProvider>(Clock);
            add(elarion);
            change(elarion.Services);
        }, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
        return builder.Build();
    }

    private static Task<IReadOnlyList<QueueCallReport>> RunDueAsync(IServiceProvider node) {
        return node.GetRequiredService<IQueueTestSupport>().RunDueAsync(node.GetRequiredService<IServiceScopeFactory>(), MaxCalls, Ct);
    }

    private static Task<IReadOnlyList<JournalCallReport>> ReadAsync(IServiceProvider node) {
        return node.GetRequiredService<IJournalTestSupport>().RunAsync(node.GetRequiredService<IServiceScopeFactory>(), MaxCalls, Ct);
    }

    private sealed class OlderTypeConverter<T>(Predicate<T> unknown) : JsonConverter<T> {
        private JsonSerializerOptions? _without;

        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
            var value = JsonSerializer.Deserialize<T>(ref reader, Without(options))!;
            return unknown(value) ? throw new JsonException($"The JSON value '{value}' could not be converted to {typeof(T).Name}.") : value;
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) {
            JsonSerializer.Serialize(writer, value, Without(options));
        }

        private JsonSerializerOptions Without(JsonSerializerOptions options) {
            if (_without is { } known) return known;

            var without = new JsonSerializerOptions(options);
            without.Converters.Remove(this);
            return _without = without;
        }
    }
}
