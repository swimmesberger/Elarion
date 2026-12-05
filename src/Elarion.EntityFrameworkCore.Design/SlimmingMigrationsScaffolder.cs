using System.Reflection;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Design;

namespace Elarion.EntityFrameworkCore.Design;

/// <summary>
/// The migrations scaffolder of an Elarion application (ADR-0134). <c>dotnet ef migrations add</c> works as it
/// does in EF Core and then removes the entities from the Designer files older than the newest few;
/// <c>dotnet ef migrations remove</c> refuses when it would rebuild the snapshot from such a file.
/// </summary>
/// <remarks>
/// <para>
/// EF Core writes the whole model into every migration's Designer file. It reads that model in three places:
/// to generate the SQL of the migration's own <c>Up</c>, to generate the SQL of the next migration's
/// <c>Down</c>, and, for the migration before the newest, to rebuild the snapshot on <c>migrations remove</c>.
/// The newest Designer files therefore stay whole (<see cref="MigrationDesignerSettings.Whole"/>), and an older
/// one is rewritten only when <see cref="ModelIndependenceProof"/> finds the SQL unchanged. A Designer file
/// that fails the comparison stays whole, and the command says which and why.
/// </para>
/// <para>
/// A migration's own file (<c>Up</c> and <c>Down</c>), its id, and the snapshot are never touched.
/// </para>
/// </remarks>
// The scaffolder's dependencies and its reporter are EF Core types marked as internal API. There is no public
// seam for "after a migration was saved"; subclassing the scaffolder is how providers and tools extend it.
#pragma warning disable EF1001
public class SlimmingMigrationsScaffolder(MigrationsScaffolderDependencies dependencies)
    : MigrationsScaffolder(dependencies) {
    private const string DesignerSuffix = ".Designer.cs";

    /// <inheritdoc />
    public override MigrationFiles Save(
        string projectDir, ScaffoldedMigration migration, string? outputDir, bool dryRun) {
        var files = base.Save(projectDir, migration, outputDir, dryRun);
        if (!dryRun && string.Equals(migration.FileExtension, ".cs", StringComparison.OrdinalIgnoreCase))
            RemoveEntitiesFromOlderDesigners(projectDir);
        return files;
    }

    /// <inheritdoc />
    public override MigrationFiles RemoveMigration(
        string projectDir, string? rootNamespace, bool force, string? language, bool dryRun) {
        RefuseASnapshotWithoutEntities();
        return base.RemoveMigration(projectDir, rootNamespace, force, language, dryRun);
    }

    private void RemoveEntitiesFromOlderDesigners(string projectDir) {
        var assembly = Dependencies.MigrationsAssembly;
        var provider = Dependencies.DatabaseProvider.Name;
        var context = Dependencies.CurrentContext.Context;
        var proof = new ModelIndependenceProof(
            assembly,
            context.GetService<IMigrationsSqlGenerator>(),
            context.GetService<IModelRuntimeInitializer>(),
            provider);

        // The migration that was just saved is not in the loaded assembly, and it counts as one of the whole
        // ones. So does everything from there back to the setting; the rest are candidates, and each has a
        // next migration in the assembly because at least two stay whole.
        var migrations = assembly.Migrations.ToList();
        var candidates = migrations.Count - (MigrationDesignerSettings.Read().Whole - 1);
        var rewritten = 0;
        for (var index = 0; index < candidates; index++) {
            var (id, type) = (migrations[index].Key, migrations[index].Value);
            if (!HasEntities(assembly.CreateMigration(type, provider).TargetModel))
                continue;

            var file = FindDesigner(projectDir, id);
            if (file is null) {
                Dependencies.OperationReporter.WriteVerbose(
                    $"No {id}{DesignerSuffix} under '{projectDir}'; left as it is.");
                continue;
            }

            if (proof.WhyEntitiesAreNeeded(type, migrations[index + 1].Value) is { } reason) {
                Dependencies.OperationReporter.WriteInformation(
                    $"{Path.GetFileName(file)} keeps its entities: {reason}.");
                continue;
            }

            if (Rewrite(file))
                rewritten++;
        }

        if (rewritten > 0)
            Dependencies.OperationReporter.WriteInformation(
                $"Removed the entities from {rewritten} older Designer file(s); the SQL of their migrations is unchanged.");
    }

    private void RefuseASnapshotWithoutEntities() {
        var assembly = Dependencies.MigrationsAssembly;
        var snapshot = assembly.ModelSnapshot;
        if (snapshot is null || assembly.Migrations.Count == 0 || !HasEntities(snapshot.Model))
            return;

        // What MigrationsScaffolder.RemoveMigration writes into the snapshot: the model of the migration before
        // the newest when the snapshot still matches the newest, otherwise the newest migration's own model.
        // The comparison finalizes the models it is given, and the assembly hands out one snapshot instance: a
        // second snapshot of the same type keeps the one the base method is about to read untouched.
        var provider = Dependencies.DatabaseProvider.Name;
        var migrations = assembly.Migrations.ToList();
        var newest = migrations[^1];
        var snapshotCopy = (ModelSnapshot)Activator.CreateInstance(snapshot.GetType())!;
        var inSync = !Dependencies.MigrationsModelDiffer.HasDifferences(
            Dependencies.SnapshotModelProcessor.Process(assembly.CreateMigration(newest.Value, provider).TargetModel)
                .GetRelationalModel(),
            Dependencies.SnapshotModelProcessor.Process(snapshotCopy.Model).GetRelationalModel());
        if (inSync && migrations.Count == 1)
            return;

        var source = inSync ? migrations[^2] : newest;
        if (HasEntities(assembly.CreateMigration(source.Value, provider).TargetModel))
            return;

        throw new OperationException(
            $"The snapshot cannot be rebuilt from {source.Key}: its Designer file no longer carries the model's "
            + "entities, so the snapshot would lose every entity. Restore the snapshot file from version control "
            + $"as it was before {newest.Key} was added, and delete {newest.Key}.cs and {newest.Key}{DesignerSuffix} "
            + "by hand. Elarion keeps the entities in the newest Designer files only "
            + "(MSBuild property ElarionWholeMigrationDesigners).");
    }

    private static bool HasEntities(IModel model) => model.GetEntityTypes().Any();

    private static string? FindDesigner(string projectDir, string migrationId)
        => Directory.EnumerateFiles(projectDir, migrationId + DesignerSuffix, SearchOption.AllDirectories)
            .FirstOrDefault(file => !IsBuildOutput(Path.GetRelativePath(projectDir, file)));

    private static bool IsBuildOutput(string relativePath)
        => relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment is "bin" or "obj");

    private static bool Rewrite(string file) {
        var bytes = File.ReadAllBytes(file);
        var preamble = Encoding.UTF8.GetPreamble();
        var hasPreamble = bytes.AsSpan().StartsWith(preamble);
        var source = new UTF8Encoding(false).GetString(bytes, hasPreamble ? preamble.Length : 0,
            bytes.Length - (hasPreamble ? preamble.Length : 0));
        if (DesignerSource.RemoveEntities(source) is not { } rewritten)
            return false;

        File.WriteAllText(file, rewritten, new UTF8Encoding(hasPreamble));
        return true;
    }
}
#pragma warning restore EF1001
