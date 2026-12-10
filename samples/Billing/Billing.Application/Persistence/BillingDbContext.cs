using System.Text;
using Elarion.Actors.PostgreSql;
using Elarion.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Billing.Application.Persistence;

/// <summary>The application's data-access context. The database is application logic, not an abstraction, so
/// handlers inject this concrete context directly (LINQ, raw SQL, provider functions) — there is no
/// `IAppDbContext` interface in front of it. It lives in the shared <c>Persistence</c> layer beside the
/// <c>[EntityConfiguration]</c> classes. <c>[GenerateDbSets]</c> fills this partial class with a
/// <c>DbSet&lt;T&gt;</c> per configured entity and <c>ConfigureElarion</c>, which applies the entity configurations.
/// The framework's tables (the outbox, the audit log, the actor snapshots) are not in the model: those stores write on
/// the SQL session and their tables come from their own migration streams (ADR-0145). The host registers the context on the SQL session with <c>AddElarionDbContext</c>, so it shares the
/// session's connection and transaction.</summary>
[GenerateDbSets]
public sealed partial class BillingDbContext(DbContextOptions<BillingDbContext> options)
    : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        ConfigureElarion(modelBuilder);

        // PostgreSQL convention: snake_case the tables, columns, keys and indexes. The framework tables are snake_case
        // already, and the conversion leaves a snake_case name as it is.
        ApplySnakeCaseNames(modelBuilder);
    }

    private static void ApplySnakeCaseNames(ModelBuilder modelBuilder) {
        foreach (var entity in modelBuilder.Model.GetEntityTypes()) {
            if (entity.GetTableName() is { } table) entity.SetTableName(ToSnakeCase(table));

            foreach (var property in entity.GetProperties()) property.SetColumnName(ToSnakeCase(property.Name));

            foreach (var key in entity.GetKeys()) key.SetName(ToSnakeCase(key.GetName()!));

            foreach (var index in entity.GetIndexes()) index.SetDatabaseName(ToSnakeCase(index.GetDatabaseName()!));
        }
    }

    private static string ToSnakeCase(string name) {
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++) {
            var c = name[i];
            if (char.IsUpper(c) && i > 0 && name[i - 1] != '_' && !char.IsUpper(name[i - 1])) builder.Append('_');

            builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }
}
