using System.Reflection;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Hosting;
using Elarion.DurableObjects;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.DurableObjects.DurableObjectsPackageDefaults")]

namespace Elarion.DurableObjects;

/// <summary>
/// The default registration of <c>Elarion.DurableObjects</c> (spec 0074, FR-028): a host on PostgreSQL gets the runtime;
/// a host on another database refuses to start while it has a durable object, and names the object and the database.
/// </summary>
public sealed class DurableObjectsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }) {
            if (elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IDurableObjects)))
                elarion.Services.AddElarionDurableObjects(elarion.Configuration);
            return;
        }

        var database = DatabaseName(elarion.Database);
        elarion.CheckAtStart(services => Refusal(services.GetServices<DurableObjectDescriptor>().ToList(), database));
    }

    /// <summary>
    /// The sentence a host on <paramref name="database"/> refuses to start with while it has
    /// <paramref name="objects"/>, or <see langword="null"/> without any.
    /// </summary>
    internal static string? Refusal(IReadOnlyList<DurableObjectDescriptor> objects, string database) {
        if (objects.Count == 0) return null;

        var first = objects[0];
        var others = objects.Count > 1 ? $" (and {objects.Count - 1} more)" : "";
        return $"The durable object '{first.Name}' ({first.ObjectType.FullName}){others} needs PostgreSQL, but the host "
               + $"runs on {database}. Durable objects keep their state and lock their rows on PostgreSQL only (spec 0074, "
               + "FR-028): run the host on PostgreSQL (UsePostgreSql), or leave the object's module out of this host.";
    }

    private static string DatabaseName(ElarionDatabase? database) {
        return database?.Kind switch {
            ElarionDatabaseKind.Sqlite => "SQLite",
            ElarionDatabaseKind.InMemory => "no SQL database (in memory)",
            _ => "no database"
        };
    }
}
