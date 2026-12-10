using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Migrations;
using Elarion.Migrations.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey,
    "global::Elarion.Migrations.EntityFrameworkCore.EntityFrameworkMigrationsPackageDefaults")]

namespace Elarion.Migrations.EntityFrameworkCore;

/// <summary>
/// The create script of an EF Core <c>DbContext</c> (ADR-0188), for
/// <c>migration add &lt;name&gt; --from-dbcontext &lt;context&gt;</c>: what <c>Database.GenerateCreateScript()</c>
/// writes, the statements <c>EnsureCreated</c> runs on an empty database, generated from the context's model by its
/// provider without a connection.
/// </summary>
internal sealed class DbContextCreateScriptGenerator : IModelScriptGenerator {
    public static readonly DbContextCreateScriptGenerator Instance = new();

    private DbContextCreateScriptGenerator() {
    }

    public bool CanGenerate(Type modelType) {
        ArgumentNullException.ThrowIfNull(modelType);
        return typeof(DbContext).IsAssignableFrom(modelType);
    }

    public ModelCreateScript GenerateCreateScript(object model) {
        ArgumentNullException.ThrowIfNull(model);
        var context = (DbContext)model;
        // The tables the script creates: those of the relational model EF Core's migrations own. A table excluded from
        // migrations is mapped but created elsewhere, and a view is never created by the script.
        var designTime = context.GetService<IDesignTimeModel>().Model;
        var defaultSchema = designTime.GetDefaultSchema();
        return new ModelCreateScript {
            Script = context.Database.GenerateCreateScript(),
            Tables = [
                .. designTime.GetRelationalModel().Tables
                    .Where(t => !t.IsExcludedFromMigrations)
                    .Select(t => new SchemaObjectName(t.Schema ?? defaultSchema, t.Name))
            ]
        };
    }
}

/// <summary>
/// The default registration of <c>Elarion.Migrations.EntityFrameworkCore</c> (ADR-0152): the generator of EF Core create
/// scripts for <c>migration add --from-dbcontext</c> (ADR-0188), and the describer of a context's model for the drift
/// check of <c>db status</c> and <c>db snapshot</c> (ADR-0192). The EF Core migrations themselves stay an explicit
/// <c>AddEntityFrameworkMigrations&lt;TContext&gt;()</c>, since the host decides which context's migrations the plan runs.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class EntityFrameworkMigrationsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        elarion.Services.AddEntityFrameworkCreateScripts();
    }
}
