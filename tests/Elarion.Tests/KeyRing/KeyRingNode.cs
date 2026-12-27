using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.DataProtection.PostgreSql;
using Elarion.Hosting;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Elarion.Tests.KeyRing;

/// <summary>PostgreSQL for the key ring tests: each test makes databases of its own.</summary>
public sealed class KeyRingFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlKeyRing();
    }
}

/// <summary>How a node of a test is configured.</summary>
internal sealed record KeyRingNodeSettings(string Database) {
    public string? MasterKey { get; init; }

    public string? PreviousMasterKey { get; init; }

    public string Environment { get; init; } = Environments.Production;

    /// <summary>The directory the node runs in; one of its own when none is given.</summary>
    public string? ContentRoot { get; init; }

    /// <summary>Composed with <c>AddElarion</c> and the package's defaults, or with the one call.</summary>
    public bool WithAddElarion { get; init; } = true;

    public bool MigrationsFirst { get; init; } = true;

    public bool ApplyMigrations { get; init; } = true;

    /// <summary>Registers what the application itself does: an old key ring, a name, a consumer of the key ring.</summary>
    public Action<IServiceCollection>? Configure { get; init; }
}

/// <summary>A host with the key ring in its database: one node of an application.</summary>
internal sealed class KeyRingNode : IAsyncDisposable {
    private readonly IHost _host;
    private readonly bool _ownsContentRoot;
    private readonly KeyRingNodeSettings _settings;

    private KeyRingNode(IHost host, IServiceCollection registrations, NodeLogs logs, KeyRingNodeSettings settings) {
        _host = host;
        Registrations = registrations;
        Logs = logs;
        _settings = settings;
        _ownsContentRoot = settings.ContentRoot is null;
    }

    public IServiceProvider Services => _host.Services;

    public IServiceCollection Registrations { get; }

    public NodeLogs Logs { get; }

    public string ContentRoot => Services.GetRequiredService<IHostEnvironment>().ContentRootPath;

    public static KeyRingNode Build(KeyRingNodeSettings settings) {
        var root = settings.ContentRoot ?? Directory.CreateTempSubdirectory("elarion-key-ring-").FullName;
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = settings.Environment, ContentRootPath = root
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["Elarion:KeyRing:MasterKey"] = settings.MasterKey, ["Elarion:KeyRing:PreviousMasterKey"] = settings.PreviousMasterKey
        });
        var logs = new NodeLogs();
        builder.Logging.SetMinimumLevel(LogLevel.Debug).AddProvider(logs);
        settings.Configure?.Invoke(builder.Services);
        if (settings.MigrationsFirst) AddMigrations();

        if (settings.WithAddElarion) {
            ElarionComposition.Compose(builder, elarion => elarion.UsePostgreSql(settings.Database),
                DataProtectionPostgreSqlPackageDefaults.Register,
                static (services, _) => services.BuildServiceProvider());
        }
        else {
            builder.Services.AddElarionPostgreSql(settings.Database);
            builder.Services.AddElarionPostgreSqlKeyRing(builder.Configuration);
        }

        if (!settings.MigrationsFirst) AddMigrations();
        return new KeyRingNode(builder.Build(), builder.Services, logs, settings);

        void AddMigrations() {
            builder.Services.AddElarionMigrations(options => options.ApplyOnStartup = settings.ApplyMigrations);
        }
    }

    public static async Task<KeyRingNode> StartAsync(KeyRingNodeSettings settings, CancellationToken cancellationToken) {
        var node = Build(settings);
        try {
            await node._host.StartAsync(cancellationToken);
            return node;
        }
        catch {
            await node.DisposeAsync();
            throw;
        }
    }

    /// <summary>The message the node refuses to start with; checks that no master key is in it, its causes or the log.</summary>
    public static async Task<string> RefusalAsync(KeyRingNodeSettings settings, CancellationToken cancellationToken) {
        await using var node = Build(settings);
        var refusal = (await FluentActions.Invoking(() => node._host.StartAsync(cancellationToken)).Should()
            .ThrowAsync<InvalidOperationException>()).Which;
        node.ShouldNotReveal(refusal.ToString());
        return refusal.Message;
    }

    /// <summary>FR-018: neither the text nor a line the node logged holds a master key or a decrypted entry.</summary>
    public void ShouldNotReveal(string text) {
        foreach (var key in new[] { _settings.MasterKey, _settings.PreviousMasterKey }.OfType<string>().Where(static key => key.Length > 0)) {
            text.Should().NotContain(key);
            Logs.All.Should().NotContain(line => line.Contains(key));
        }

        // The element Data Protection keeps the secret of a key in.
        Logs.All.Should().NotContain(line => line.Contains("<masterKey") || line.Contains("<value>"));
    }

    public string Protect(string plaintext) {
        return Protector().Protect(plaintext);
    }

    public string Unprotect(string payload) {
        return Protector().Unprotect(payload);
    }

    public T Get<T>() where T : notnull {
        return Services.GetRequiredService<T>();
    }

    public async ValueTask DisposeAsync() {
        var root = ContentRoot;
        await _host.StopAsync(CancellationToken.None);
        if (_host is IAsyncDisposable disposable) await disposable.DisposeAsync();
        else _host.Dispose();
        if (_ownsContentRoot && Directory.Exists(root)) Directory.Delete(root, true);
        ShouldNotReveal("");
    }

    private IDataProtector Protector() {
        return Get<IDataProtectionProvider>().CreateProtector("Elarion.Tests.KeyRing");
    }
}

/// <summary>Every line the node logged, whatever the category.</summary>
internal sealed class NodeLogs : ILoggerProvider, ILogger {
    private readonly ConcurrentQueue<(LogLevel Level, string Text)> _lines = new();

    public IReadOnlyList<string> All => [.. _lines.Select(static line => line.Text)];

    public IReadOnlyList<string> Warnings => [.. _lines.Where(static line => line.Level >= LogLevel.Warning).Select(static line => line.Text)];

    public ILogger CreateLogger(string categoryName) {
        return this;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
        return null;
    }

    public bool IsEnabled(LogLevel logLevel) {
        return logLevel >= LogLevel.Debug;
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
        _lines.Enqueue((logLevel, $"{formatter(state, exception)} {exception}"));
    }

    public void Dispose() {
    }
}

/// <summary>Reads and changes the table directly, as somebody with access to the database does.</summary>
internal static class KeyRingTable {
    /// <summary>Every column of every row, for a comparison byte for byte.</summary>
    public static async Task<List<string>> RowsAsync(string database, CancellationToken cancellationToken) {
        return await ReadAsync(database,
            "SELECT concat_ws('|', name, master_key_id, application_name, encode(payload, 'hex'), stored_at) FROM elarion_key_ring ORDER BY 1",
            cancellationToken);
    }

    /// <summary>The names of the keys, each with the ids of its copies.</summary>
    public static async Task<List<string>> CopiesAsync(string database, CancellationToken cancellationToken) {
        return await ReadAsync(database,
            "SELECT name || ' ' || string_agg(master_key_id, ',' ORDER BY master_key_id) FROM elarion_key_ring GROUP BY name ORDER BY 1",
            cancellationToken);
    }

    public static async Task<List<string>> ReadAsync(string database, string sql, CancellationToken cancellationToken) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<string>();
        while (await reader.ReadAsync(cancellationToken)) rows.Add(reader.GetString(0));
        return rows;
    }

    public static async Task<int> ExecuteAsync(string database, string sql, CancellationToken cancellationToken) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
