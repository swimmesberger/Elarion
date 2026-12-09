using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// Checks, when a host that enforces module boundaries starts, whether its login skips what the module roles guard
/// (ADR-0181): a superuser holds every privilege, so a connection that takes on no role, one opened past the SQL session,
/// reads and writes every module's tables, and row-level security does not apply to a login with <c>BYPASSRLS</c>. The
/// framework's own paths take on the roles whatever the login is (ADR-0172); this warns about the rest.
/// </summary>
/// <remarks>
/// It runs beside the start, not on its path: one query on one connection, whose answer nothing in the start needs. It
/// warns in every environment and never refuses the start: a superuser login is a deployment decision the framework cannot
/// judge from inside, and the roles hold for every framework path either way. A check that cannot connect says so at
/// debug level; the first request reports an unreachable database.
/// </remarks>
internal sealed class ModuleBoundaryLoginCheck(NpgsqlDataSource dataSource, ILogger<ModuleBoundaryLoginCheck> logger)
    : BackgroundService {
    private static readonly Action<ILogger, string, string, Exception?> LogLoginSkipsRoles =
        LoggerMessage.Define<string, string>(
            LogLevel.Warning, new EventId(1, "ModuleBoundaryLoginSkipsRoles"),
            "The host enforces module boundaries, and its database login '{Login}' is {Attributes}. The framework's paths "
            + "take on the module roles, but a connection that takes on none, one opened past the SQL session, has the "
            + "login's rights: a superuser reads and writes every module's tables, and row-level security does not apply "
            + "to BYPASSRLS. Connect with a login that is neither (ALTER ROLE … NOSUPERUSER NOBYPASSRLS), with CREATEROLE "
            + "for db migrate; see https://elarion.wimmesberger.dev/docs/capabilities/migrations#module-roles.");

    private static readonly Action<ILogger, Exception?> LogCheckFailed = LoggerMessage.Define(
        LogLevel.Debug, new EventId(2, "ModuleBoundaryLoginCheckFailed"),
        "Could not read the database login's attributes to check that it does not skip the module roles.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            await CheckAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // The host stopped before the check answered.
        }
        catch (Exception ex) {
            LogCheckFailed(logger, ex);
        }
    }

    private async Task CheckAsync(CancellationToken cancellationToken) {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT rolname::text, rolsuper, rolbypassrls FROM pg_roles WHERE rolname = session_user", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return;

        var login = reader.GetString(0);
        var attributes = (reader.GetBoolean(1), reader.GetBoolean(2)) switch {
            (true, true) => "a superuser with BYPASSRLS",
            (true, false) => "a superuser",
            (false, true) => "a login with BYPASSRLS",
            _ => null
        };
        if (attributes is not null) LogLoginSkipsRoles(logger, login, attributes, null);
    }
}
