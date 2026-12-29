using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>
/// The database commands (ADR-0150) on the application's command line (ADR-0163): <c>db …</c> and
/// <c>migration add</c>. <see cref="MigrationServiceCollectionExtensions.AddElarionMigrations"/> registers the one
/// instance; the host runs them with <c>builder.RunElarionCommandAsync(args)</c>.
/// </summary>
internal sealed class MigrationCommands : IElarionCommand {
    public static readonly MigrationCommands Instance = new();

    private MigrationCommands() {
    }

    public IReadOnlyList<string> Groups { get; } = ["db", "migration"];

    public async Task<int> RunAsync(ElarionCommandContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        return await ElarionCommands.RunAsync(context.Services, context.Environment, context.Arguments,
            context.Output, cancellationToken).ConfigureAwait(false) ?? ElarionCommands.UsageError;
    }
}
