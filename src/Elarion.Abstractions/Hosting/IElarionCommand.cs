using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Abstractions.Hosting;

/// <summary>
/// A command of the application's command line (ADR-0150, ADR-0163): <c>dotnet run -- db migrate</c>,
/// <c>dotnet run -- composition</c>. A package adds its commands by registering an instance of this interface in the
/// host's services; <c>builder.RunElarionCommandAsync(args)</c> runs the command whose <see cref="Groups"/> holds the
/// first argument, before the host is built.
/// </summary>
/// <remarks>
/// The entry reads the registered instances from the service collection without building a provider, so register an
/// instance (<c>services.AddSingleton&lt;IElarionCommand&gt;(new MyCommands())</c>), not a type or a factory. A
/// command that needs services builds a provider of its own from <see cref="ElarionCommandContext.Services"/>, and
/// starts no hosted service.
/// </remarks>
public interface IElarionCommand {
    /// <summary>The first words of the command line this command answers, for example <c>db</c> and <c>migration</c>.</summary>
    IReadOnlyList<string> Groups { get; }

    /// <summary>Runs the command <see cref="ElarionCommandContext.Arguments"/> names.</summary>
    /// <param name="context">The application's registrations, configuration, environment, arguments and output.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The exit code: 0 for success, 1 when the command found something to act on or failed, 2 for a usage error.</returns>
    Task<int> RunAsync(ElarionCommandContext context, CancellationToken cancellationToken);
}

/// <summary>What a command of the application's command line runs with (<see cref="IElarionCommand"/>).</summary>
public sealed class ElarionCommandContext {
    /// <summary>The application's registrations, as they stand when the host calls the entry.</summary>
    public required IServiceCollection Services { get; init; }

    /// <summary>The application's configuration.</summary>
    public required IConfiguration Configuration { get; init; }

    /// <summary>The application's environment: its name and its content root.</summary>
    public required IHostEnvironment Environment { get; init; }

    /// <summary>The whole command line, its first argument (one of <see cref="IElarionCommand.Groups"/>) included.</summary>
    public required IReadOnlyList<string> Arguments { get; init; }

    /// <summary>Where the command writes what it reports: standard output under the entry.</summary>
    public required TextWriter Output { get; init; }

    /// <summary>
    /// Where the command writes a diagnostic that must not mix with what it reports, such as an error beside a JSON
    /// document on <see cref="Output"/>: standard error under the entry. <see cref="Output"/> when none is given.
    /// </summary>
    public TextWriter Error {
        get => field ?? Output;
        init;
    }
}
