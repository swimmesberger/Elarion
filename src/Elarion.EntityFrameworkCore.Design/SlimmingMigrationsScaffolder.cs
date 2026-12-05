using System.Reflection;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Elarion.EntityFrameworkCore.Design;

/// <summary>
/// The migrations scaffolder of an Elarion application (ADR-0134). <c>dotnet ef migrations add</c> works as it
/// does in EF Core and then removes the entities from the older Designer files;
/// <c>dotnet ef migrations remove</c> refuses when it would rebuild the snapshot from such a file. Unless
/// <see cref="MigrationDesignerSettings.NewestFromSnapshot"/> is turned off, the newest Designer file carries no
/// copy of the model either: it takes the snapshot's, and gets a file of its own when the next migration is added.
/// </summary>
/// <remarks>
/// <para>
/// EF Core writes the whole model into every migration's Designer file. It reads that model in three places:
/// to generate the SQL of the migration's own <c>Up</c>, to generate the SQL of the next migration's
/// <c>Down</c>, and, for the migration before the newest, to rebuild the snapshot on <c>migrations remove</c>.
/// Without the snapshot-backed newest file, the newest Designer files therefore stay whole
/// (<see cref="MigrationDesignerSettings.Whole"/>). An older one is rewritten only when <see cref="ModelIndependenceProof"/> finds the SQL unchanged. A Designer file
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

    /// <summary>The settings to work with; read from the loaded assemblies when not set.</summary>
    internal MigrationDesignerSettings? Settings { get; set; }

    /// <inheritdoc />
    public override MigrationFiles Save(
        string projectDir, ScaffoldedMigration migration, string? outputDir, bool dryRun) {
        var files = base.Save(projectDir, migration, outputDir, dryRun);
        if (dryRun || !string.Equals(migration.FileExtension, ".cs", StringComparison.OrdinalIgnoreCase))
            return files;

        var settings = Settings ?? MigrationDesignerSettings.Read();
        if (settings.NewestFromSnapshot)
            TakeTheModelFromTheSnapshot(files, migration);
        RemoveEntitiesFromOlderDesigners(projectDir, settings);
        return files;
    }

    /// <inheritdoc />
    public override MigrationFiles RemoveMigration(
        string projectDir, string? rootNamespace, bool force, string? language, bool dryRun) {
        RefuseASnapshotWithoutEntities();
        return base.RemoveMigration(projectDir, rootNamespace, force, language, dryRun);
    }

    private void TakeTheModelFromTheSnapshot(MigrationFiles files, ScaffoldedMigration migration) {
        if (files.MetadataFile is not { } file || !File.Exists(file))
            return;

        var (source, hasPreamble) = Read(file);
        var stub = DesignerSource.TypeName(migration.SnapshotCode) is { } snapshotType
            ? DesignerSource.ReuseSnapshot(source, migration.MigrationId, snapshotType)
            : null;
        if (stub is null) {
            Dependencies.OperationReporter.WriteWarning(
                $"{Path.GetFileName(file)} is not shaped as expected and keeps its own copy of the model.");
            return;
        }

        File.WriteAllText(file, stub, new UTF8Encoding(hasPreamble));
        Dependencies.OperationReporter.WriteInformation(
            $"{Path.GetFileName(file)} takes its model from the snapshot.");
    }

    private void RemoveEntitiesFromOlderDesigners(string projectDir, MigrationDesignerSettings settings) {
        var assembly = Dependencies.MigrationsAssembly;
        var provider = Dependencies.DatabaseProvider.Name;
        var context = Dependencies.CurrentContext.Context;
        var proof = new ModelIndependenceProof(
            assembly,
            context.GetService<IMigrationsSqlGenerator>(),
            context.GetService<IModelRuntimeInitializer>(),
            provider);

        // The migration that was just saved is not in the loaded assembly. With a window it counts as one of
        // the whole ones, and so does everything from there back to the setting; each of the rest has a next
        // migration in the assembly because at least two stay whole. Without a window every compiled migration
        // is a candidate, and the newest of them is compared against the Down that was just scaffolded.
        var migrations = assembly.Migrations.ToList();
        var candidates = settings.NewestFromSnapshot ? migrations.Count : migrations.Count - (settings.Whole - 1);
        var rewritten = 0;
        for (var index = 0; index < candidates; index++) {
            var (id, type) = (migrations[index].Key, migrations[index].Value);
            if (index == migrations.Count - 1) {
                if (SettleThePreviousNewest(projectDir, id, type, proof))
                    rewritten++;
                continue;
            }

            bool hasEntities;
            try {
                hasEntities = HasEntities(assembly.CreateMigration(type, provider).TargetModel);
            }
            catch (InvalidOperationException exception) {
                Dependencies.OperationReporter.WriteWarning($"{id}{DesignerSuffix} was left as it is: {exception.Message}");
                continue;
            }

            if (!hasEntities)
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

        if (settings.NewestFromSnapshot)
            WarnAboutADownThatNeedsEntities(migrations, proof);

        if (rewritten > 0)
            Dependencies.OperationReporter.WriteInformation(
                $"Removed the entities from {rewritten} older Designer file(s); the SQL of their migrations is unchanged.");
    }

    /// <summary>
    /// Gives the migration that was the newest until a moment ago a Designer file of its own again: without
    /// entities when its <c>Up</c> and the <c>Down</c> that was just scaffolded generate the same SQL either
    /// way, with them otherwise. Its whole model is the model of the compiled snapshot, which no file carries
    /// any longer once the snapshot file was overwritten.
    /// </summary>
    /// <returns>Whether the file lost its entities.</returns>
    private bool SettleThePreviousNewest(string projectDir, string id, TypeInfo type, ModelIndependenceProof proof) {
        var assembly = Dependencies.MigrationsAssembly;
        var provider = Dependencies.DatabaseProvider.Name;
        var reporter = Dependencies.OperationReporter;
        var file = FindDesigner(projectDir, id);
        if (file is null) {
            reporter.WriteVerbose($"No {id}{DesignerSuffix} under '{projectDir}'; left as it is.");
            return false;
        }

        var fromSnapshot = type.GetProperty(
            nameof(Migration.TargetModel),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly) is not null;
        var snapshotType = assembly.ModelSnapshot?.GetType();
        if (fromSnapshot && snapshotType is null) {
            reporter.WriteWarning($"{Path.GetFileName(file)} takes its model from a snapshot that does not exist.");
            return false;
        }

        ModelSnapshot Snapshot() => (ModelSnapshot)Activator.CreateInstance(snapshotType!)!;
        Migration Create() => assembly.CreateMigration(type, provider);

        var carriesEntities = !fromSnapshot && HasEntities(Create().TargetModel);
        if (!carriesEntities && snapshotType is null)
            return false;

        // The Down of the migration that was just saved, as MigrationsScaffolder.ScaffoldMigration computed it:
        // from the context's model back to the snapshot's.
        IReadOnlyList<MigrationOperation> ScaffoldedDown() => Dependencies.MigrationsModelDiffer.GetDifferences(
            Dependencies.Model.GetRelationalModel(),
            snapshotType is null
                ? null
                : Dependencies.SnapshotModelProcessor.Process(Snapshot().Model).GetRelationalModel());

        var reason = proof.WhyEntitiesAreNeeded(
            carriesEntities ? () => Create().TargetModel : () => Snapshot().Model,
            fromSnapshot
                ? () => ModelIndependenceProof.BuildWithoutEntities(Snapshot())
                : () => ModelIndependenceProof.BuildWithoutEntities(Create()),
            () => Create().UpOperations, $"{type.Name}.Up",
            ScaffoldedDown, "the Down of the migration that was just added");

        if (carriesEntities) {
            if (reason is null)
                return Rewrite(file);
            reporter.WriteInformation($"{Path.GetFileName(file)} keeps its entities: {reason}.");
            return false;
        }

        if (reason is null && !fromSnapshot)
            return false;

        var whole = Dependencies.MigrationsCodeGeneratorSelector.Select(null).GenerateMetadata(
            type.Namespace,
            Dependencies.CurrentContext.Context.GetType(),
            type.Name,
            id,
            Dependencies.SnapshotModelProcessor.Process(Snapshot().Model));
        var (_, hasPreamble) = Read(file);
        if (reason is not null) {
            File.WriteAllText(file, whole, new UTF8Encoding(hasPreamble));
            reporter.WriteInformation(
                $"{Path.GetFileName(file)} {(fromSnapshot ? "keeps" : "has got back")} its entities: {reason}.");
            return false;
        }

        File.WriteAllText(file, DesignerSource.RemoveEntities(whole) ?? whole, new UTF8Encoding(hasPreamble));
        return true;
    }

    /// <summary>
    /// The newest compiled migration's <c>Down</c> was compared as it was scaffolded. One that was edited by
    /// hand afterwards and now needs the entities of the migration before it is found here, one migration late.
    /// </summary>
    private void WarnAboutADownThatNeedsEntities(
        List<KeyValuePair<string, TypeInfo>> migrations, ModelIndependenceProof proof) {
        if (migrations.Count < 2)
            return;

        var assembly = Dependencies.MigrationsAssembly;
        var provider = Dependencies.DatabaseProvider.Name;
        var (previous, newest) = (migrations[^2], migrations[^1]);
        IModel model;
        try {
            model = assembly.CreateMigration(previous.Value, provider).TargetModel;
        }
        catch (InvalidOperationException) {
            return;
        }

        if (HasEntities(model))
            return;

        var reason = proof.WhyItCannotBeGenerated(
            () => assembly.CreateMigration(newest.Value, provider).DownOperations,
            () => assembly.CreateMigration(previous.Value, provider).TargetModel);
        if (reason is not null)
            Dependencies.OperationReporter.WriteWarning(
                $"{newest.Value.Name}.Down cannot be turned into SQL because {previous.Key}{DesignerSuffix} no longer "
                + $"carries entities ({reason}). State the column types in {newest.Value.Name}.Down, or write the "
                + "statement as SQL.");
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
            + "by hand. Elarion.EntityFrameworkCore.Design removes the entities from the Designer files of older "
            + "migrations.");
    }

    private static bool HasEntities(IModel model) => model.GetEntityTypes().Any();

    private static string? FindDesigner(string projectDir, string migrationId)
        => Directory.EnumerateFiles(projectDir, migrationId + DesignerSuffix, SearchOption.AllDirectories)
            .FirstOrDefault(file => !IsBuildOutput(Path.GetRelativePath(projectDir, file)));

    private static bool IsBuildOutput(string relativePath)
        => relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment is "bin" or "obj");

    private static bool Rewrite(string file) {
        var (source, hasPreamble) = Read(file);
        if (DesignerSource.RemoveEntities(source) is not { } rewritten)
            return false;

        File.WriteAllText(file, rewritten, new UTF8Encoding(hasPreamble));
        return true;
    }

    private static (string Source, bool HasPreamble) Read(string file) {
        var bytes = File.ReadAllBytes(file);
        var preamble = Encoding.UTF8.GetPreamble();
        var hasPreamble = bytes.AsSpan().StartsWith(preamble);
        var skip = hasPreamble ? preamble.Length : 0;
        return (new UTF8Encoding(false).GetString(bytes, skip, bytes.Length - skip), hasPreamble);
    }
}
#pragma warning restore EF1001
