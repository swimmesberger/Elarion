using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// Checks, when a host that enforces tenant rows starts, whether its login skips row-level security (ADR-0190): a
/// superuser and a login with <c>BYPASSRLS</c> see every tenant's rows whatever the policy says, so the database guards
/// nothing the generated statements do not. It also says when a pooler stands between the host and the server, where the
/// session refuses every statement (ADR-0321). Beside the start: it logs and never refuses the start.
/// </summary>
internal sealed class TenantRowsLoginCheck(NpgsqlDataSource dataSource, ILogger<TenantRowsLoginCheck> logger)
    : BackgroundService {
    private static readonly Action<ILogger, string, string, Exception?> LogLoginSkipsPolicies =
        LoggerMessage.Define<string, string>(
            LogLevel.Warning, new EventId(1, "TenantRowsLoginSkipsPolicies"),
            "The host enforces tenant rows, and its database login '{Login}' is {Attributes}: row-level security does not "
            + "apply to it, so a statement that leaves out the tenant predicate sees every tenant's rows. Connect with a "
            + "login that is neither (ALTER ROLE … NOSUPERUSER NOBYPASSRLS); see "
            + "https://elarion.wimmesberger.dev/docs/capabilities/multi-tenancy#row-level-security.");

    private static readonly Action<ILogger, string, Exception?> LogNotOneSession = LoggerMessage.Define<string>(
        LogLevel.Error, new EventId(3, "TenantRowsBehindPooler"), "{Refusal}");

    private static readonly Action<ILogger, Exception?> LogCheckFailed = LoggerMessage.Define(
        LogLevel.Debug, new EventId(2, "TenantRowsLoginCheckFailed"),
        "Could not read the database login's attributes to check that row-level security applies to it.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            await using var connection = await dataSource.OpenConnectionAsync(stoppingToken);
            if (!await ServerSession.IsOwnAsync(connection, stoppingToken))
                LogNotOneSession(logger, SqlTenantRowsSetting.NotOneSession().Message, null);

            await using var command = new NpgsqlCommand(
                "SELECT rolname::text, rolsuper, rolbypassrls FROM pg_roles WHERE rolname = session_user", connection);
            await using var reader = await command.ExecuteReaderAsync(stoppingToken);
            if (!await reader.ReadAsync(stoppingToken)) return;

            var attributes = (reader.GetBoolean(1), reader.GetBoolean(2)) switch {
                (true, true) => "a superuser with BYPASSRLS",
                (true, false) => "a superuser",
                (false, true) => "a login with BYPASSRLS",
                _ => null
            };
            if (attributes is not null) LogLoginSkipsPolicies(logger, reader.GetString(0), attributes, null);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // The host stopped before the check answered.
        }
        catch (Exception ex) {
            LogCheckFailed(logger, ex);
        }
    }
}
