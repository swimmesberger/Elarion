using Microsoft.Extensions.Hosting;

namespace Elarion.Migrations;

/// <summary>
/// The database commands of an application (ADR-0150): <c>dotnet run -- db migrate</c>, <c>db status</c>,
/// <c>db snapshot</c>, <c>db dump</c>, <c>db reset</c> and <c>migration add</c>. They live in the application, as in
/// Rails, Laravel and Django: the application is never searched for, and the plan's code steps, EF Core steps and
/// module streams are at hand. The host calls <see cref="RunElarionCommandAsync"/> after its registrations and before
/// it builds:
/// <code>
/// var builder = WebApplication.CreateBuilder(args);
/// // … AddElarionPostgreSql, AddElarionMigrations, AddElarion …
/// if (await builder.RunElarionCommandAsync(args) is { } exitCode) return exitCode;
/// var app = builder.Build();
/// </code>
/// </summary>
public static class ElarionCommandExtensions {
    /// <summary>
    /// Runs the command <paramref name="args"/> name, when they start with <c>db</c> or <c>migration</c>, and returns
    /// its exit code; returns <see langword="null"/> for any other arguments, so that the application starts as
    /// usual. A command builds its own service provider from <paramref name="builder"/>'s registrations and starts no
    /// hosted service. <c>db help</c> lists the commands.
    /// </summary>
    /// <param name="builder">The application's builder, after its registrations.</param>
    /// <param name="args">The command-line arguments.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The exit code: 0 for success, 1 when the command found something to act on or failed, 2 for a usage error.</returns>
    public static Task<int?> RunElarionCommandAsync(this IHostApplicationBuilder builder, string[] args,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(args);
        return ElarionCommands.RunAsync(builder.Services, builder.Environment, args, Console.Out, cancellationToken);
    }
}
