using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Hosting;

/// <summary>
/// The application's command line (ADR-0150, ADR-0163): runs the registered <see cref="IElarionCommand"/> whose groups
/// hold the first argument. The composition registers <c>composition</c>; <c>Elarion.Migrations</c> registers
/// <c>db</c> and <c>migration</c>.
/// </summary>
internal static class ElarionCommandLine {
    public static async Task<int?> RunAsync(IServiceCollection services, IConfiguration configuration,
        IHostEnvironment environment, IReadOnlyList<string> args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken) {
        if (args.Count == 0) return null;

        // A copy: a command builds providers from the registrations, and must not see its own additions to them.
        foreach (var descriptor in services.ToArray()) {
            if (descriptor.ServiceType != typeof(IElarionCommand) || descriptor.IsKeyedService ||
                descriptor.ImplementationInstance is not IElarionCommand command ||
                !command.Groups.Contains(args[0], StringComparer.Ordinal))
                continue;

            return await command.RunAsync(new ElarionCommandContext {
                Services = services,
                Configuration = configuration,
                Environment = environment,
                Arguments = args,
                Output = output,
                Error = error
            }, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }
}
