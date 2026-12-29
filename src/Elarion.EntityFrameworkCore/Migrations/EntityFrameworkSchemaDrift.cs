using Elarion.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Elarion.Migrations.EntityFrameworkCore;

/// <summary>
/// The drift check of an EF Core model (ADR-0192): the tables a <see cref="DbContext"/> maps, compared with the schema
/// snapshot. After some tables moved to the SQL tier, the context and the snapshot describe the same tables; a column a
/// script renamed and the model did not follow, or the other way round, is a difference. <c>db status</c> runs it for
/// every registered context and fails on a difference; a test calls <see cref="Compare"/>.
/// </summary>
/// <example>
/// <code>
/// await using var scope = app.Services.CreateAsyncScope();
/// var context = scope.ServiceProvider.GetRequiredService&lt;AppDbContext&gt;();
/// var snapshot = await SchemaSnapshot.ReadFileAsync("elarion-sql-schema.json");
/// EntityFrameworkSchemaDrift.Compare(context, snapshot).Should().BeEmpty();
/// </code>
/// </example>
public static class EntityFrameworkSchemaDrift {
    // PostgreSQL's system columns: EF Core maps xmin as a concurrency token, and no snapshot lists them.
    private static readonly HashSet<string> SystemColumns = new(StringComparer.Ordinal) {
        "xmin", "xmax", "cmin", "cmax", "ctid", "tableoid"
    };

    /// <summary>
    /// The differences between the tables <paramref name="context"/>'s design-time model maps and those tables in
    /// <paramref name="snapshot"/>, by the rules of <see cref="SchemaDrift.CompareModel(SchemaSnapshot, SchemaSnapshot, string)"/>. Nothing connects to a database.
    /// </summary>
    /// <param name="context">The context; its connection is never opened.</param>
    /// <param name="snapshot">The schema snapshot.</param>
    /// <returns>Every difference, empty when the model agrees with the snapshot.</returns>
    public static IReadOnlyList<SchemaDifference> Compare(DbContext context, SchemaSnapshot snapshot) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(snapshot);
        return SchemaDrift.CompareModel(snapshot, Describe(context), context.GetType().Name);
    }

    /// <summary>
    /// The tables of <paramref name="context"/>'s design-time model, in the spelling of the schema snapshot of its
    /// database: each table's schema and name, its columns with the type the database's catalog names (on PostgreSQL
    /// <c>int4</c> for <c>integer</c>, <c>varchar</c> for <c>character varying(200)</c>, <c>_text</c> for <c>text[]</c>)
    /// and their nullability, its primary key and its unique keys (alternate keys, unique indexes without a filter).
    /// A table excluded from the context's migrations is mapped in part (<see cref="SchemaTable.MappedInPart"/>). Views and
    /// PostgreSQL's system columns are left out.
    /// </summary>
    /// <param name="context">The context; its connection is never opened.</param>
    public static SchemaSnapshot Describe(DbContext context) {
        ArgumentNullException.ThrowIfNull(context);
        var model = context.GetService<IDesignTimeModel>().Model;
        var provider = ProviderOf(context.Database.ProviderName);
        var postgreSql = provider == "postgresql";

        var tables = model.GetRelationalModel().Tables
            .Select(table => new SchemaTable {
                Schema = table.Schema,
                Name = table.Name,
                MappedInPart = table.IsExcludedFromMigrations,
                Columns = [
                    .. table.Columns
                        .Where(c => !(postgreSql && SystemColumns.Contains(c.Name)))
                        .Select(c => new SchemaColumn {
                            Name = c.Name, Type = CatalogType(provider, c.StoreType), Nullable = c.IsNullable
                        })
                ],
                PrimaryKey = table.PrimaryKey is { } key ? [.. key.Columns.Select(c => c.Name)] : [],
                UniqueKeys = [
                    .. table.UniqueConstraints.Where(u => !u.GetIsPrimaryKey())
                        .Select(u => (IReadOnlyList<string>)[.. u.Columns.Select(c => c.Name)])
                        .Concat(table.Indexes.Where(i => i.IsUnique && i.Filter is null)
                            .Select(i => (IReadOnlyList<string>)[.. i.Columns.Select(c => c.Name)]))
                ]
            })
            .OrderBy(t => t.Schema, StringComparer.Ordinal)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
        return new SchemaSnapshot { Provider = provider, DefaultSchema = model.GetDefaultSchema(), Tables = tables };
    }

    /// <summary>The snapshot's name of the database an EF Core provider targets; another provider's own name.</summary>
    private static string ProviderOf(string? providerName) {
        return providerName switch {
            "Npgsql.EntityFrameworkCore.PostgreSQL" => "postgresql",
            "Microsoft.EntityFrameworkCore.Sqlite" => "sqlite",
            _ => providerName ?? "unknown"
        };
    }

    /// <summary>
    /// A store type as the snapshot of <paramref name="provider"/> spells it. PostgreSQL's catalog names a type by its
    /// internal name without modifiers and an enum type without its schema, an array as <c>_</c> and the element's name;
    /// SQLite's snapshot holds the declared type in upper case.
    /// </summary>
    internal static string CatalogType(string provider, string? storeType) {
        if (storeType is null) return "";

        return provider switch {
            "postgresql" => PostgreSqlCatalogType(storeType),
            "sqlite" => storeType.Trim().ToUpperInvariant(),
            _ => storeType.Trim()
        };
    }

    private static string PostgreSqlCatalogType(string storeType) {
        var type = storeType.Trim();
        var arrays = 0;
        while (type.EndsWith("[]", StringComparison.Ordinal)) {
            type = type[..^2].TrimEnd();
            arrays++;
        }

        // A quoted name (an enum type, a domain) keeps its case; its schema is not part of the catalog's type name.
        var (_, name) = SplitQualified(type);
        string baseName;
        if (name.StartsWith('"')) {
            baseName = name.Trim('"').Replace("\"\"", "\"", StringComparison.Ordinal);
        }
        else {
            var words = string.Join(' ', WithoutModifiers(name).ToLowerInvariant()
                .Split((char[]) [' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
            baseName = words switch {
                "integer" or "int" or "int4" or "serial" or "serial4" => "int4",
                "smallint" or "int2" or "smallserial" or "serial2" => "int2",
                "bigint" or "int8" or "bigserial" or "serial8" => "int8",
                "real" or "float4" => "float4",
                "double precision" or "float8" or "float" => "float8",
                "decimal" or "numeric" => "numeric",
                "boolean" or "bool" => "bool",
                "character varying" or "varchar" => "varchar",
                "character" or "char" => "bpchar",
                "timestamp with time zone" or "timestamptz" => "timestamptz",
                "timestamp without time zone" or "timestamp" => "timestamp",
                "time with time zone" or "timetz" => "timetz",
                "time without time zone" or "time" => "time",
                "bit varying" or "varbit" => "varbit",
                _ => words
            };
        }

        return new string('_', arrays) + baseName;
    }

    /// <summary><c>schema.name</c> at the last dot outside quotes; a name without a schema has none.</summary>
    private static (string? Schema, string Name) SplitQualified(string type) {
        var quoted = false;
        for (var i = type.Length - 1; i >= 0; i--) {
            if (type[i] == '"') quoted = !quoted;
            else if (type[i] == '.' && !quoted) return (type[..i], type[(i + 1)..]);
        }

        return (null, type);
    }

    /// <summary>A type without its modifiers: <c>numeric(18,2)</c> is <c>numeric</c>, <c>timestamp(3) with time zone</c> keeps its words.</summary>
    private static string WithoutModifiers(string type) {
        var builder = new System.Text.StringBuilder(type.Length);
        var depth = 0;
        foreach (var c in type)
            switch (c) {
                case '(':
                    depth++;
                    break;
                case ')':
                    depth = Math.Max(0, depth - 1);
                    break;
                default:
                    if (depth == 0) builder.Append(c);
                    break;
            }

        return builder.ToString();
    }
}

/// <summary>The describer of an EF Core context's model for the database commands' drift check (ADR-0192).</summary>
internal sealed class DbContextSchemaDescriber : IModelSchemaDescriber {
    public static readonly DbContextSchemaDescriber Instance = new();

    private DbContextSchemaDescriber() {
    }

    public bool CanDescribe(Type modelType) {
        ArgumentNullException.ThrowIfNull(modelType);
        return typeof(DbContext).IsAssignableFrom(modelType);
    }

    public SchemaSnapshot Describe(object model) {
        ArgumentNullException.ThrowIfNull(model);
        return EntityFrameworkSchemaDrift.Describe((DbContext)model);
    }
}
