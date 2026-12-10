using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Settings;
using Elarion.Settings.Sql;
using Elarion.Settings.Sql.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Settings;

public sealed class SqlSettingsStoreRegistrationTests {
    private static ServiceCollection CreateServices() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql("Host=localhost;Database=elarion");
        return services;
    }

    [Fact]
    public async Task AddElarionSqlSettings_ReplacesTheInProcessStore_EitherOrder() {
        var before = CreateServices();
        before.AddElarionSettings();
        before.AddElarionSqlSettings();

        var after = CreateServices();
        after.AddElarionSqlSettings();
        after.AddElarionSettings();

        foreach (var services in new[] { before, after }) {
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ISettingsStore>().Should().BeOfType<SqlSettingsStore>();
        }
    }

    [Fact]
    public async Task AddElarionSqlSettings_ResolvesOnSqlite() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite("Data Source=:memory:");

        services.AddElarionSqlSettings();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ISettingsStore>().Should().BeOfType<SqlSettingsStore>();
    }

    [Fact]
    public async Task AddElarionSqlSettings_StillRegistersManagerAndChangeSource() {
        var services = CreateServices();

        services.AddElarionSqlSettings();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetService<ISettingsManager>().Should().NotBeNull();
        scope.ServiceProvider.GetService<ISettingsChangeSource>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<ISqlSettingsChangeNotifier>()
            .Should().BeOfType<SessionSettingsChangeNotifier>();
    }

    [Fact]
    public void AddElarionSqlSettings_RegistersItsMigrationStreamAndTableStep_Once() {
        var services = new ServiceCollection();

        services.AddElarionSqlSettings();
        services.AddElarionSqlSettings();

        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Name.Should().Be("Elarion.Settings");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_settings_schema_history");
        provider.GetServices<ICodeMigration>().Should().ContainSingle()
            .Which.Should().BeOfType<SettingsTableMigration>()
            .Which.Version.Should().Be("1");
    }

    [Fact]
    public async Task AddElarionSqlSettings_WarnsAboutSingleInstanceNotification() {
        var services = CreateServices();
        var logger = new CapturingLogger();
        services.AddSingleton<ILoggerFactory>(new CapturingLoggerFactory(logger));

        services.AddElarionSqlSettings();
        services.AddElarionSqlSettings();

        await using var provider = services.BuildServiceProvider();
        var warning = provider.GetServices<IHostedService>()
            .OfType<MultiInstanceChangeNotificationWarning>()
            .Should().ContainSingle().Subject;

        await warning.StartAsync(CancellationToken.None);

        logger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("single-instance") &&
            !entry.Message.Contains("EF Core"));
    }

    private sealed record LogEntry(LogLevel Level, string Message);

    private sealed class CapturingLogger : ILogger {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            Entries.Add(new LogEntry(logLevel, formatter(state, exception)));
        }
    }

    private sealed class CapturingLoggerFactory(ILogger logger) : ILoggerFactory {
        public ILogger CreateLogger(string categoryName) {
            return logger;
        }

        public void AddProvider(ILoggerProvider provider) {
        }

        public void Dispose() {
        }
    }
}
