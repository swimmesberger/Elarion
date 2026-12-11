using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Npgsql logs every statement at <c>Information</c>. An application that names no level for <c>"Npgsql"</c> sees the
/// statements in Development, as EF Core's command log shows them, and only Npgsql's warnings elsewhere; a level the
/// application names wins, from configuration or from code, whichever was registered first.
/// </summary>
public sealed class NpgsqlLogLevelDefaultTests {
    private const string ConnectionString = "Host=localhost;Database=test;Username=test;Password=test";

    [Theory]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("Development", true)]
    public void TheStatements_AreLoggedInDevelopmentOnly_WhenTheApplicationNamesNoLevel(string environment, bool logged) {
        using var host = Build(environment);
        var statements = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Npgsql.Command");

        statements.IsEnabled(LogLevel.Information).Should().Be(logged);
        statements.IsEnabled(LogLevel.Warning).Should().BeTrue();
    }

    [Fact]
    public void ALevelInConfiguration_Wins() {
        using var host = Build("Production", configuration: new() { ["Logging:LogLevel:Npgsql"] = "Information" });

        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Npgsql.Command")
            .IsEnabled(LogLevel.Information).Should().BeTrue();
    }

    [Fact]
    public void AFilterInCode_Wins_EvenWhenAddedBeforeTheDatabase() {
        using var host = Build("Production", beforeDatabase: logging => logging.AddFilter("Npgsql", LogLevel.Debug));

        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Npgsql.Command")
            .IsEnabled(LogLevel.Debug).Should().BeTrue();
    }

    [Fact]
    public void OtherCategories_KeepTheirLevel() {
        using var host = Build("Production");

        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MyApp.Orders")
            .IsEnabled(LogLevel.Information).Should().BeTrue();
    }

    private static IHost Build(string environment, Dictionary<string, string?>? configuration = null,
        Action<ILoggingBuilder>? beforeDatabase = null) {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = environment,
            Args = [],
        });
        builder.Configuration.AddInMemoryCollection(configuration ?? []);
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new AlwaysEnabledProvider());
        beforeDatabase?.Invoke(builder.Logging);
        builder.Services.AddElarionPostgreSql(ConnectionString);
        return builder.Build();
    }

    // A provider whose loggers are always enabled, so IsEnabled answers what the filter rules decide.
    private sealed class AlwaysEnabledProvider : ILoggerProvider {
        public ILogger CreateLogger(string categoryName) => new AlwaysEnabledLogger();

        public void Dispose() { }

        private sealed class AlwaysEnabledLogger : ILogger {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) { }
        }
    }
}
