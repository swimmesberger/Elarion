using System.Globalization;
using System.Reflection;

namespace Elarion.EntityFrameworkCore.Design;

/// <summary>
/// What the application's project file says about its Designer files.
/// </summary>
/// <param name="Whole">
/// How many of the newest Designer files keep their entities, the one being added included. At least two: the
/// newest, and the one before it, from which <c>dotnet ef migrations remove</c> rebuilds the snapshot.
/// </param>
internal sealed record MigrationDesignerSettings(int Whole) {
    public const string WholeMetadataKey = "Elarion.MigrationDesigners.Whole";
    public const int MinimumWhole = 2;

    /// <summary>
    /// Reads the settings the package's build targets wrote into the referencing assembly as assembly metadata
    /// (MSBuild property <c>ElarionWholeMigrationDesigners</c>). <c>dotnet ef</c> has loaded that assembly, the
    /// startup project's, by the time a migration is saved; it is not the entry assembly, hence the search.
    /// </summary>
    public static MigrationDesignerSettings Read()
        => FromMetadata(AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => !assembly.IsDynamic)
            .SelectMany(assembly => assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            .FirstOrDefault(metadata => metadata.Key == WholeMetadataKey)?.Value);

    public static MigrationDesignerSettings FromMetadata(string? whole)
        => new(int.TryParse(whole, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(parsed, MinimumWhole)
            : MinimumWhole);
}
