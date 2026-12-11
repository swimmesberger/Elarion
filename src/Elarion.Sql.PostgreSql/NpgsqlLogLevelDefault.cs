using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// Npgsql's log level for an application that names none. Npgsql logs every statement it runs at
/// <see cref="LogLevel.Information"/> under its own categories (<c>Npgsql.Command</c> and the rest), and the registration
/// hands it the application's logger factory. In Development the statements stay visible, as EF Core's command log shows
/// them; elsewhere a line per statement is noise, and the default is <see cref="LogLevel.Warning"/>.
/// </summary>
/// <remarks>
/// The rule is put first. Filter rules of the same provider and category are decided by the last one, so a level the
/// application names for <c>"Npgsql"</c>, in configuration (<c>Logging:LogLevel:Npgsql</c>) or with <c>AddFilter</c>,
/// comes after it and wins, whichever was registered first. A level for a more general category (<c>Default</c>) does not
/// reach it, because the rule names the more specific category.
/// </remarks>
internal sealed class NpgsqlLogLevelDefault(IHostEnvironment? environment = null) : IConfigureOptions<LoggerFilterOptions> {
    internal const string Category = "Npgsql";

    public void Configure(LoggerFilterOptions options) {
        if (environment?.IsDevelopment() == true) return;

        options.Rules.Insert(0, new LoggerFilterRule(providerName: null, Category, LogLevel.Warning, filter: null));
    }
}
