using Elarion.Abstractions.Hosting;
using Elarion.Commands;
using Elarion.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Sql.Sqlite;

/// <summary>The <c>backup</c> commands on the application's command line (ADR-0327), which <c>AddElarionSqlite</c> registers.</summary>
internal sealed class SqliteBackupCommands(SqliteBackup backup) : IElarionCommand {
    private const int Success = 0;
    private const int Failure = 1;

    private const string Usage =
        """
        Elarion backup commands on SQLite (dotnet run -- backup <command>):
          backup create <file>                  writes the application's database file and the file of every tenant into one tar
                                                archive, while the application goes on
          backup restore <file> [--store <key>] puts all files of the archive in place, or those of one tenant, with the application
                                                stopped; the files they replace are kept in a folder beside them
        """;

    public IReadOnlyList<string> Groups { get; } = ["backup"];

    public async Task<int> RunAsync(ElarionCommandContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        try {
            var line = CommandLine.Parse(context.Arguments);
            switch (line.Verb) {
                case "create":
                    return await CreateAsync(context, line, cancellationToken).ConfigureAwait(false);
                case "restore":
                    return await RestoreAsync(context, line, cancellationToken).ConfigureAwait(false);
                case "help" or "--help" or "-h":
                    await context.Output.WriteLineAsync(Usage).ConfigureAwait(false);
                    return Success;
                default:
                    throw new CommandException($"Unknown command '{string.Join(' ', context.Arguments)}'.\n{Usage}", CommandException.UsageError);
            }
        }
        catch (CommandException ex) {
            await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ex.ExitCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or SqliteException or IOException or UnauthorizedAccessException
                                       or MigrationException) {
            await context.Error.WriteLineAsync($"{string.Join(' ', context.Arguments.Take(2))} failed: {ex.Message}").ConfigureAwait(false);
            return Failure;
        }
    }

    private async Task<int> CreateAsync(ElarionCommandContext context, CommandLine line, CancellationToken cancellationToken) {
        var path = FileOf(line);
        line.ExpectNoOther();
        if (File.Exists(path)) throw new CommandException($"{path} exists already and was left as it is. Name a new file.", Failure);

        // Under another name until it is whole, and readable by its owner only.
        var partial = path + ".partial";
        SqliteBackupContent content;
        try {
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var file = new FileStream(partial, options))
                content = await backup.CreateAsync(file, cancellationToken).ConfigureAwait(false);
            File.Move(partial, path);
        }
        finally {
            File.Delete(partial);
        }

        await context.Output.WriteLineAsync($"Backed up {Describe(content)} to {path}.").ConfigureAwait(false);
        return Success;
    }

    private async Task<int> RestoreAsync(ElarionCommandContext context, CommandLine line, CancellationToken cancellationToken) {
        var path = FileOf(line);
        var store = line.Option("store");
        line.ExpectNoOther();
        await using var archive = File.OpenRead(path);
        if (store is null) {
            var (content, kept) = await backup.RestoreAsync(archive, store, cancellationToken).ConfigureAwait(false);
            await context.Output.WriteLineAsync($"Restored {Describe(content)} as of {content.CreatedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.")
                .ConfigureAwait(false);
            await WriteKeptAsync(context, kept).ConfigureAwait(false);
            return Success;
        }

        IServiceCollection services = new ServiceCollection();
        foreach (var descriptor in context.Services) services.Add(descriptor);
        await using var provider = services.BuildServiceProvider();
        var stores = provider.GetService<IStoreMigrator>()
                     ?? throw new CommandException("This application has one store. Restore without --store.", CommandException.UsageError);
        // Refuses a tenant that the catalog does not know, or that is erased, before a file moves.
        await using (await stores.OpenAsync(store, cancellationToken).ConfigureAwait(false)) { }

        var (one, replaced) = await backup.RestoreAsync(archive, store, cancellationToken).ConfigureAwait(false);
        await context.Output.WriteLineAsync($"Restored the store '{store}' as of {one.CreatedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.")
            .ConfigureAwait(false);
        await WriteKeptAsync(context, replaced).ConfigureAwait(false);
        // The catalog goes on from where it was, and may name a later step of the plan than the restored file has.
        await using var target = await stores.OpenAsync(store, cancellationToken).ConfigureAwait(false);
        var applied = await target.Runner.MigrateAsync(cancellationToken).ConfigureAwait(false);
        await context.Output.WriteLineAsync($"Applied {applied.Count} migration step(s) that it had not seen.").ConfigureAwait(false);
        return Success;
    }

    private static async Task WriteKeptAsync(ElarionCommandContext context, IReadOnlyList<string> folders) {
        foreach (var folder in folders)
            await context.Output.WriteLineAsync($"What it replaced is in {folder}. Delete it when you no longer need it.").ConfigureAwait(false);
    }

    private static string FileOf(CommandLine line) {
        return Path.GetFullPath(line.Argument(0)
                                ?? throw new CommandException($"backup {line.Verb} needs the archive's file.\n{Usage}", CommandException.UsageError));
    }

    private static string Describe(SqliteBackupContent content) {
        return content.Stores.Count switch {
            0 => "the application's database",
            1 => "the application's database and 1 store",
            var count => $"the application's database and {count} stores"
        };
    }
}
