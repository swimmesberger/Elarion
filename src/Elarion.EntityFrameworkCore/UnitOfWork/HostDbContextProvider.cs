using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>
/// The EF Core provider the host named (<c>UseDbContextProvider</c>, ADR-0203): the delegate that chooses the provider
/// over the session's connection for every context registered without one.
/// </summary>
internal sealed class HostDbContextProvider(Action<DbContextOptionsBuilder, DbConnection> configure) {
    public void Configure(DbContextOptionsBuilder options, DbConnection connection) {
        configure(options, connection);
    }

    /// <summary>The start check's sentence for the contexts that take the host's provider when it names none.</summary>
    internal static string? Missing(IServiceProvider services) {
        if (services.GetService<HostDbContextProvider>() is not null)
            return null;

        var contexts = services.GetServices<HostProvidedDbContext>().Select(static c => c.ContextType.Name).ToList();
        if (contexts.Count == 0)
            return null;

        return $"{string.Join(", ", contexts)} {(contexts.Count == 1 ? "takes its" : "take their")} EF Core provider "
               + "from the host, and the host names none: call UseDbContextProvider((options, connection) => "
               + "options.UseNpgsql(connection)) or options.UseSqlite(connection) in AddElarion.";
    }
}

/// <summary>Records a context registered to take the host's provider, for the start check.</summary>
internal sealed record HostProvidedDbContext(Type ContextType);

/// <summary>
/// Marks a context created with the host's provider, and brings the model convention that gives it the table names of
/// a module's SQLite scripts. It carries no state, so every such context on one database provider shares EF Core's
/// internal service provider, and a context with a provider delegate of its own keeps its own.
/// </summary>
internal sealed class HostProviderOptionsExtension : IDbContextOptionsExtension {
    public static HostProviderOptionsExtension Instance { get; } = new();

    private DbContextOptionsExtensionInfo? _info;

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) {
        new EntityFrameworkServicesBuilder(services).TryAdd<IConventionSetPlugin, SqliteSchemaPrefixConventionPlugin>();
    }

    public void Validate(IDbContextOptions options) {
    }

    private sealed class ExtensionInfo(HostProviderOptionsExtension extension) : DbContextOptionsExtensionInfo(extension) {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "with the host's provider ";

        public override int GetServiceProviderHashCode() {
            return 0;
        }

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) {
            return other is ExtensionInfo;
        }

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) {
            debugInfo["Elarion:HostProvider"] = "1";
        }
    }
}

/// <summary>Adds <see cref="SqliteSchemaPrefixConvention"/> when the context's provider is SQLite.</summary>
internal sealed class SqliteSchemaPrefixConventionPlugin(IDatabaseProvider provider) : IConventionSetPlugin {
    // Compared by name: this package references no EF Core provider.
    private const string SqliteProvider = "Microsoft.EntityFrameworkCore.Sqlite";

    public ConventionSet ModifyConventions(ConventionSet conventionSet) {
        if (provider.Name == SqliteProvider)
            conventionSet.Add(new SqliteSchemaPrefixConvention());
        return conventionSet;
    }
}

/// <summary>
/// SQLite has no schemas, and its EF Core provider leaves a schema out of the SQL it writes, so a module's context that
/// maps <c>time_tracking.entries</c> would read <c>entries</c>. ADR-0143 names a module's tables
/// <c>time_tracking_entries</c> on SQLite; this convention gives every table and view in a schema that name, without a
/// schema (ADR-0203). Types that share a table keep sharing it, because equal names map to equal names.
/// </summary>
internal sealed class SqliteSchemaPrefixConvention : IModelFinalizingConvention {
    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context) {
        // Every name is read before any is changed: clearing the default schema changes what the others answer.
        var model = (IMutableModel)modelBuilder.Metadata;
        var renames = new List<(IMutableEntityType EntityType, string? Table, string? View)>();
        foreach (var entityType in model.GetEntityTypes()) {
            var table = entityType.GetTableName() is { } tableName && entityType.GetSchema() is { } schema
                ? schema + "_" + tableName
                : null;
            var view = entityType.GetViewName() is { } viewName && entityType.GetViewSchema() is { } viewSchema
                ? viewSchema + "_" + viewName
                : null;
            if (table is not null || view is not null)
                renames.Add((entityType, table, view));
        }

        model.SetDefaultSchema(null);
        foreach (var (entityType, table, view) in renames) {
            if (table is not null) {
                entityType.SetTableName(table);
                entityType.SetSchema(null);
            }

            if (view is not null) {
                entityType.SetViewName(view);
                entityType.SetViewSchema(null);
            }
        }
    }
}
