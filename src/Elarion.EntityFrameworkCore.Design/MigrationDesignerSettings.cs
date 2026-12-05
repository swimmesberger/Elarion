using System.Globalization;
using System.Reflection;

namespace Elarion.EntityFrameworkCore.Design;

/// <summary>
/// What the application's project file says about its Designer files.
/// </summary>
/// <param name="Whole">
/// How many of the newest Designer files keep their entities, the one being added included. At least two: the
/// newest, and the one before it, from which <c>dotnet ef migrations remove</c> rebuilds the snapshot. Used
/// only when <paramref name="NewestFromSnapshot"/> is off.
/// </param>
/// <param name="NewestFromSnapshot">
/// The newest Designer file takes its model from the model snapshot instead of carrying a copy, and the one
/// before it loses its entities as soon as the next migration is added. The default; a project turns it off to
/// keep <paramref name="Whole"/> Designer files with their entities.
/// </param>
internal sealed record MigrationDesignerSettings(int Whole, bool NewestFromSnapshot = true) {
    public const string WholeMetadataKey = "Elarion.MigrationDesigners.Whole";
    public const string NewestFromSnapshotMetadataKey = "Elarion.MigrationDesigners.NewestFromSnapshot";
    public const int MinimumWhole = 2;

    /// <summary>
    /// Reads the settings the package's build targets wrote into the referencing assembly as assembly metadata
    /// (MSBuild properties <c>ElarionWholeMigrationDesigners</c> and
    /// <c>ElarionNewestMigrationDesignerFromSnapshot</c>). <c>dotnet ef</c> has loaded that assembly, the startup
    /// project's, by the time a migration is saved; it is not the entry assembly, hence the search.
    /// </summary>
    public static MigrationDesignerSettings Read() {
        var metadata = AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => !assembly.IsDynamic)
            .SelectMany(assembly => assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            .ToList();
        return FromMetadata(
            metadata.FirstOrDefault(entry => entry.Key == WholeMetadataKey)?.Value,
            metadata.FirstOrDefault(entry => entry.Key == NewestFromSnapshotMetadataKey)?.Value);
    }

    public static MigrationDesignerSettings FromMetadata(string? whole, string? newestFromSnapshot = null)
        => new(
            int.TryParse(whole, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                ? Math.Max(parsed, MinimumWhole)
                : MinimumWhole,
            !string.Equals(newestFromSnapshot?.Trim(), "false", StringComparison.OrdinalIgnoreCase));
}
