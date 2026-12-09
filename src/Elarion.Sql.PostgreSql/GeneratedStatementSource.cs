using Elarion.Abstractions.Modules;
using Elarion.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>The statements the SQL generator registered in <see cref="SqlDescribedStatements"/> for the loaded assemblies.</summary>
internal sealed class GeneratedStatementSource : ISchemaStatementSource {
    public static readonly GeneratedStatementSource Instance = new();

    public IReadOnlyCollection<string> Statements => SqlDescribedStatements.All;
}
