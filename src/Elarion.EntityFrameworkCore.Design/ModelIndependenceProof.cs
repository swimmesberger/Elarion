using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Elarion.EntityFrameworkCore.Design;

/// <summary>
/// Decides whether a migration's Designer file may lose its entities, by generating SQL both ways.
/// </summary>
/// <remarks>
/// <para>
/// EF Core hands a migration's target model to the SQL generator in two places: for the migration's own
/// <c>Up</c>, and for the <b>next</b> migration's <c>Down</c>. Those two operation lists are generated here with
/// the model as the Designer file builds it and with the same model without entities, under the options of a
/// direct <c>Migrate</c> and of an idempotent script. The Designer file may be rewritten only when every pair
/// is identical.
/// </para>
/// <para>
/// This is a comparison, not a list of operations known to read the model, so it holds for any provider and
/// any hand-written operation: a data operation without column types fails on a model without its table, an
/// operation that takes a store type from the model generates another type, and both show up as a difference.
/// </para>
/// </remarks>
internal sealed class ModelIndependenceProof(
    IMigrationsAssembly migrationsAssembly,
    IMigrationsSqlGenerator sqlGenerator,
    IModelRuntimeInitializer modelRuntimeInitializer,
    string activeProvider) {
    private static readonly MethodInfo BuildTargetModel = typeof(Migration).GetMethod(
        "BuildTargetModel", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MigrationsSqlGenerationOptions[] OptionSets = [
        MigrationsSqlGenerationOptions.Default,
        MigrationsSqlGenerationOptions.Script | MigrationsSqlGenerationOptions.Idempotent,
    ];

    /// <summary>
    /// Answers why <paramref name="migration"/>'s Designer file has to keep its entities, or
    /// <see langword="null"/> when the generated SQL is the same without them.
    /// </summary>
    /// <param name="migration">The migration whose Designer file is the candidate.</param>
    /// <param name="next">The migration after it, whose <c>Down</c> is generated against the candidate's model.</param>
    public string? WhyEntitiesAreNeeded(TypeInfo migration, TypeInfo next) {
        IModel whole, entityFree;
        try {
            whole = modelRuntimeInitializer.Initialize(Create(migration).TargetModel);
            entityFree = modelRuntimeInitializer.Initialize(BuildWithoutEntities(Create(migration)));
        }
        catch (Exception exception) {
            return $"its model could not be built ({exception.GetType().Name}: {exception.Message})";
        }

        foreach (var options in OptionSets) {
            // A fresh migration for every run: a generator may complete an operation in place (Npgsql writes
            // the store type it resolved into a column operation), which would hide what the second run reads.
            var up = Differ(
                () => Create(migration).UpOperations, whole, entityFree, options,
                $"{migration.Name}.Up");
            if (up is not null)
                return up;

            var down = Differ(
                () => Create(next).DownOperations, whole, entityFree, options,
                $"{next.Name}.Down");
            if (down is not null)
                return down;
        }

        return null;
    }

    private string? Differ(
        Func<IReadOnlyList<MigrationOperation>> operations,
        IModel whole,
        IModel entityFree,
        MigrationsSqlGenerationOptions options,
        string what) {
        var withEntities = Generate(operations(), whole, options);
        var withoutEntities = Generate(operations(), entityFree, options);
        if (withEntities.SequenceEqual(withoutEntities, StringComparer.Ordinal))
            return null;

        return withoutEntities is [var only] && only.StartsWith(FailurePrefix, StringComparison.Ordinal)
            ? $"{what} cannot be generated without them ({only[FailurePrefix.Length..]})"
            : $"{what} generates different SQL without them";
    }

    private const string FailurePrefix = "\0failed: ";

    // A generator that cannot produce SQL at all (SQLite refuses some operations in an idempotent script) is an
    // outcome like any other: the same failure with and without entities is no difference.
    private string[] Generate(
        IReadOnlyList<MigrationOperation> operations, IModel model, MigrationsSqlGenerationOptions options) {
        try {
            return [
                .. sqlGenerator.Generate(operations, model, options)
                    .Select(command => (command.TransactionSuppressed ? "-- no transaction\n" : "") + command.CommandText),
            ];
        }
        catch (Exception exception) {
            return [$"{FailurePrefix}{exception.GetType().Name}: {exception.Message}"];
        }
    }

    private Migration Create(TypeInfo migration) => migrationsAssembly.CreateMigration(migration, activeProvider);

    private static IModel BuildWithoutEntities(Migration migration) {
        var builder = new EntityFreeModelBuilder();
        try {
            BuildTargetModel.Invoke(migration, [builder]);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner) {
            throw inner;
        }

        return (IModel)builder.Model;
    }
}
