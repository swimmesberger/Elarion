using System.Text.Json;
using Elarion.Authorization.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping.Search;

/// <summary>
/// Docker-gated PostgreSQL fixture for spec 0166: one database without an extension, and one whose own migration adds
/// <c>pg_trgm</c> and its index, both migrated by a host as an application's are.
/// </summary>
public sealed class SqlSearchFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private int _databases;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    /// <summary>The host of a database without an extension.</summary>
    public ServiceProvider Plain { get; private set; } = null!;

    /// <summary>The host of a database with <c>pg_trgm</c>. It ran the migration that adds the extension itself.</summary>
    public ServiceProvider Trigrams { get; private set; } = null!;

    public async ValueTask InitializeAsync() {
        try {
            _container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
            return;
        }

        // Outside the catch: a migration that does not apply is a failure, not a missing container.
        Plain = await MigratedAsync(static services => services.AddCodeMigration<SearchedTables>());
        Trigrams = await MigratedAsync(static services => services.AddCodeMigration<SearchedTables>()
            .AddCodeMigration<SearchTrigrams>());
        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        if (Plain is not null) await Plain.DisposeAsync();
        if (Trigrams is not null) await Trigrams.DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }

    /// <summary>A host with the search registered, on a new database that it migrated.</summary>
    public async Task<ServiceProvider> MigratedAsync(Action<IServiceCollection> configure, bool search = true) {
        var host = await HostAsync(configure, search);
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync();
        return host;
    }

    /// <summary>A host on a new, empty database.</summary>
    public async Task<ServiceProvider> HostAsync(Action<IServiceCollection> configure, bool search = true) {
        var name = $"search_test_{Interlocked.Increment(ref _databases)}";
        var server = _container!.GetConnectionString();
        await using (var connection = new NpgsqlConnection(server)) {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", connection) { CommandTimeout = 120 };
            await command.ExecuteNonQueryAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString);
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlResourceGrants();
        if (search) services.AddElarionPostgreSqlSearch();
        configure(services);
        return services.BuildServiceProvider();
    }
}

/// <summary>The application's first migration: its tables, each with a search column over the framework's function.</summary>
internal sealed class SearchedTables : ICodeMigration {
    public string Version => "1";

    public string Description => "Create the searched tables";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync(
            """
            CREATE TABLE searched_clients (
                id uuid PRIMARY KEY, owner_id uuid NOT NULL, number text NOT NULL, name text NOT NULL, email text NOT NULL,
                search text NOT NULL
                    GENERATED ALWAYS AS (elarion_search_text(number || ' ' || name || ' ' || email)) STORED);
            CREATE TABLE searched_tickets (
                id uuid PRIMARY KEY, tenant_id uuid NOT NULL, owner_id uuid NOT NULL, title text NOT NULL,
                search text NOT NULL GENERATED ALWAYS AS (elarion_search_text(title)) STORED);
            """, cancellationToken);
    }
}

/// <summary>A later migration: the extension and its index.</summary>
internal sealed class SearchTrigrams : ICodeMigration {
    public string Version => "2";

    public string Description => "Index the search columns";

    public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        return context.ExecuteSqlAsync(
            """
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            CREATE INDEX ix_searched_clients_search ON searched_clients USING gin (search gin_trgm_ops);
            """, cancellationToken);
    }
}

/// <summary>
/// The texts and typed words that the server and the browser must read alike; <c>matchedParts</c> of
/// <c>@swimmesberger/elarion-ui-headless</c> is tested with the same file.
/// </summary>
internal sealed record SearchTextCases {
    /// <summary>A text and what <c>elarion_search_text</c> answers.</summary>
    public required string[][] Folded { get; init; }

    /// <summary>A text and typed words that find it.</summary>
    public required string[][] Found { get; init; }

    /// <summary>A text and typed words that do not find it.</summary>
    public required string[][] Missed { get; init; }

    public static SearchTextCases Read() {
        var path = Path.Combine(AppContext.BaseDirectory, "Sql", "Search", "search-text.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return new SearchTextCases {
            Folded = Pairs(document.RootElement.GetProperty("folded")),
            Found = Pairs(document.RootElement.GetProperty("found")),
            Missed = Pairs(document.RootElement.GetProperty("missed"))
        };

        static string[][] Pairs(JsonElement pairs) {
            return [.. pairs.EnumerateArray().Select(static pair => pair.EnumerateArray().Select(static t => t.GetString()!).ToArray())];
        }
    }
}
