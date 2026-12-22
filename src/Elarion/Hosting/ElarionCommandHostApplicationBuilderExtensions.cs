using Elarion.Hosting;

// The namespace of IHostApplicationBuilder, like the composition entry, so a host needs no using for it (ADR-0152).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>
/// The application's command line (ADR-0150, ADR-0163): <c>dotnet run -- composition</c>, and the database commands
/// <c>Elarion.Migrations</c> adds (<c>db migrate</c>, <c>db status</c>, <c>db snapshot</c>, …). The commands live in
/// the application, as in Rails, Laravel and Django: the application is never searched for, and its registrations are
/// at hand. The host calls <see cref="RunElarionCommandAsync"/> after its registrations and before it builds:
/// <code>
/// var builder = WebApplication.CreateBuilder(args);
/// builder.Services.AddElarionMigrations();
/// builder.AddElarion(elarion => elarion.UsePostgreSql(builder.Configuration.GetConnectionString("app")));
/// if (await builder.RunElarionCommandAsync(args) is { } exitCode) return exitCode;
/// var app = builder.Build();
/// </code>
/// </summary>
public static class ElarionCommandHostApplicationBuilderExtensions {
    /// <summary>
    /// Runs the command <paramref name="args"/> name, when their first argument is one a registered command answers
    /// (<c>composition</c>, and with <c>Elarion.Migrations</c> <c>db</c> and <c>migration</c>), and returns its exit
    /// code; returns <see langword="null"/> for any other arguments, so that the application starts as usual. A
    /// command starts no hosted service. <c>db help</c> lists the database commands.
    /// </summary>
    /// <param name="builder">The application's builder, after its registrations.</param>
    /// <param name="args">The command-line arguments.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The exit code: 0 for success, 1 when the command found something to act on or failed, 2 for a usage error.</returns>
    public static Task<int?> RunElarionCommandAsync(this IHostApplicationBuilder builder, string[] args,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(args);
        return ElarionCommandLine.RunAsync(builder.Services, builder.Configuration, builder.Environment, args,
            Console.Out, Console.Error, cancellationToken);
    }
}
