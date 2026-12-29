using Elarion.Abstractions.Coordination;
using Elarion.Coordination;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>The hints between nodes over the host's database, under a store per tenant the catalog's, and who else uses it.</summary>
internal sealed class PostgreSqlNodeHintsProvider(IServiceProvider services, bool isNamed) : INodeHintsProvider {
    /// <inheritdoc />
    public INodeHints Create() {
        // The start check refuses the host and says what is missing; an exception here would come before it.
        if (!isNamed) return new InProcessNodeHints(NullLogger<InProcessNodeHints>.Instance);

        var options = NodeMark.OptionsOf(services);
        // Resolved before the hints exist, so that the container disposes it after them, and what waits can still be sent.
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        var direct = string.IsNullOrWhiteSpace(options.ConnectionString)
            ? null
            : SqlPostgreSqlServiceCollectionExtensions.BuildDataSource(services, options.ConnectionString, null, true);
        return new PostgreSqlHints(dataSource, direct, NodeMark.ScopeOf(options, dataSource.ConnectionString),
            services.GetService<PostgreSqlHintTimings>() ?? PostgreSqlHintTimings.Default,
            services.GetService<ILogger<PostgreSqlHints>>() ?? NullLogger<PostgreSqlHints>.Instance);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<string>> FindOtherNodesAsync(CancellationToken cancellationToken) {
        if (!isNamed) return [];

        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        // A data source that the application handed over carries no mark, so nobody can tell its connections from others.
        if (NodeMark.Find(dataSource.ConnectionString) is not var (mark, shared)) return [];

        await using var question = dataSource.CreateCommand(
            "SELECT DISTINCT application_name FROM pg_stat_activity "
            + "WHERE datname = current_database() AND strpos(application_name, $1) > 0 AND strpos(application_name, $2) = 0");
        question.Parameters.Add(new NpgsqlParameter<string> { TypedValue = shared });
        question.Parameters.Add(new NpgsqlParameter<string> { TypedValue = mark });
        var others = new List<string>();
        await using var reader = await question.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) others.Add(reader.GetString(0));
        return others;
    }
}
