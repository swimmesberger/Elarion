using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>
/// Required data in C#: rows an application cannot run without — a first administrator role, reference rows, a
/// default workspace — written as a repeatable step of the migration plan (ADR-0154). It runs after the stream's
/// versioned steps, under the plan's lock and in the plan's transaction, and again whenever its
/// <see cref="Revision"/> changes; a SQL <c>R__</c> script is the same step written in SQL, run again when its content
/// changes. Development and demo data is not required data: it is <see cref="ISeedData"/>, which <c>db seed</c> loads.
/// </summary>
/// <remarks>
/// <para>
/// Write it idempotently (<c>INSERT … ON CONFLICT DO NOTHING</c> or <c>DO UPDATE</c>): it runs on a database that
/// already holds the rows whenever its revision changes, and the test fixture runs it again after it empties the
/// tables. It runs on <see cref="MigrationStepContext.Connection"/> in <see cref="MigrationStepContext.Transaction"/>,
/// so a failure rolls its writes back with its history row and the next start runs it again. It runs inside an
/// application call (<c>ApplicationCall</c>, spec 0086, FR-042), as a code migration does.
/// </para>
/// <para>
/// Implementations are stateless singletons, registered with
/// <see cref="MigrationServiceCollectionExtensions.AddRequiredData{T}"/> or a
/// <c>[GenerateContractSetRegistration(typeof(IRequiredData))]</c> method. Like a code migration, the step belongs to
/// the migration stream whose scope contains its type (ADR-0143). It is identified in the history by its type's name,
/// which must be unique among the stream's repeatable steps.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class DefaultRoles : IRequiredData {
///     public string Revision => "2";   // change it when the rows below change
///     public string Description => "the administrator and member roles";
///
///     public Task ExecuteAsync(MigrationStepContext context, CancellationToken ct) =>
///         context.ExecuteSqlAsync(
///             "INSERT INTO roles (name) VALUES ('admin'), ('member') ON CONFLICT (name) DO NOTHING", ct);
/// }
/// </code>
/// </example>
public interface IRequiredData {
    /// <summary>
    /// The revision of the data: any non-blank text, recorded in the history as the step's checksum. The plan runs the
    /// step again when it differs from the recorded one, so change it whenever the rows the step writes change.
    /// </summary>
    string Revision { get; }

    /// <summary>A short human-readable description, recorded in the history.</summary>
    string Description { get; }

    /// <summary>Writes the rows. Throw to fail the step: its writes roll back, nothing is recorded and the plan stops.</summary>
    /// <param name="context">The step context, with the plan's connection and transaction.</param>
    /// <param name="cancellationToken">Cancels the step.</param>
    Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken);
}

/// <summary>An <see cref="IRequiredData"/> adapted to a repeatable plan step of kind <see cref="MigrationStepKinds.RequiredData"/>.</summary>
internal sealed class RequiredDataStep(IRequiredData data) : MigrationStep {
    public override string Kind => MigrationStepKinds.RequiredData;

    public override string Name { get; } = data.GetType().Name;

    public override string? Version => null;

    public override string Description => data.Description;

    public override string Origin { get; } = data.GetType().FullName ?? data.GetType().Name;

    public override Type OwnerType { get; } = data.GetType();

    public override string Checksum => data.Revision;

    // The step is the application's own code with no caller, so it runs as the application (spec 0086, FR-042).
    public override async Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
        using var call = ApplicationCall.Begin();
        await data.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The <see cref="IRequiredData"/> step source: the registered required data, validated.</summary>
internal sealed class RequiredDataStepSource(IEnumerable<IRequiredData> data) : IMigrationStepSource {
    public MigrationStepSet Discover(IServiceProvider services) {
        var steps = new List<MigrationStep>();
        var errors = new List<MigrationValidationError>();
        foreach (var item in data) {
            var type = item.GetType().FullName ?? item.GetType().Name;
            if (string.IsNullOrWhiteSpace(item.Revision)) {
                errors.Add(new MigrationValidationError {
                    StepName = type,
                    Message = $"Required data {type} has a blank Revision; give it one and change it when its rows change."
                });
                continue;
            }

            if (string.IsNullOrWhiteSpace(item.Description)) {
                errors.Add(new MigrationValidationError {
                    StepName = type, Message = $"Required data {type} has a blank Description."
                });
                continue;
            }

            steps.Add(new RequiredDataStep(item));
        }

        return new MigrationStepSet { Steps = steps, Errors = errors };
    }
}
