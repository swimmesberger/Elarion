using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Elarion.Abstractions.Hosting;
using Elarion.Commands;
using Elarion.Sql;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// The <c>key-ring</c> commands on the application's command line (ADR-0261, decision 9).
/// <c>AddElarionPostgreSqlKeyRing</c> registers the one instance.
/// </summary>
/// <remarks>
/// Those that need the database build a service provider of their own from a copy of the application's registrations and
/// start no hosted service. Exit codes: 0 done, or every entry opens; 1 refused, or an entry does not open; 2 could not be
/// run, a usage error included.
/// </remarks>
internal sealed class KeyRingCommands(Func<bool> writesToATerminal) : IElarionCommand {
    public const int Success = 0;
    public const int Refused = 1;
    public const int NotRun = CommandException.UsageError;

    private const string Usage =
        """
        Elarion key ring commands (dotnet run -- key-ring <command>):
          key-ring new-master-key [--output <file>]  makes a master key and prints it to a terminal, or writes it to a new
                                                     file only its owner can read; needs no database and no configuration
          key-ring check [--json]                    says whether the configured master key opens every entry of the key ring
                                                     in the database, and changes nothing; exit 0 when it does, 1 when it does
                                                     not, 2 when that could not be checked
          key-ring retire-master-key                 ends a change of the master key: deletes the copies under every master
                                                     key but the configured one, and refuses when an entry has no copy under it
          key-ring revoke-keys [--force]             revokes every key and makes a new one: everybody has to sign in again;
                                                     --force is needed outside Development
        """;

    public static readonly KeyRingCommands Instance = new(static () => !Console.IsOutputRedirected);

    public IReadOnlyList<string> Groups { get; } = ["key-ring"];

    public async Task<int> RunAsync(ElarionCommandContext context, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        var line = CommandLine.Parse(context.Arguments);
        try {
            switch (line.Verb) {
                case "new-master-key":
                    return await NewMasterKeyAsync(context, line).ConfigureAwait(false);
                case "check":
                    return await CheckAsync(context, line, cancellationToken).ConfigureAwait(false);
                case "retire-master-key":
                    return await RetireAsync(context, line, cancellationToken).ConfigureAwait(false);
                case "revoke-keys":
                    return await RevokeAsync(context, line).ConfigureAwait(false);
                case "help" or "--help" or "-h":
                    await context.Output.WriteLineAsync(Usage).ConfigureAwait(false);
                    return Success;
                default:
                    throw new CommandException($"Unknown command '{string.Join(' ', context.Arguments)}'.\n{Usage}", NotRun);
            }
        }
        catch (CommandException ex) {
            await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ex.ExitCode;
        }
        catch (KeyRingException ex) {
            await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ex.Failure == KeyRingFailure.Unreadable ? Refused : NotRun;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException or IOException or TimeoutException) {
            await context.Error.WriteLineAsync($"key-ring {line.Verb} could not be run: {ex.Message}").ConfigureAwait(false);
            return NotRun;
        }
    }

    private async Task<int> NewMasterKeyAsync(ElarionCommandContext context, CommandLine line) {
        var path = line.Option("output");
        line.ExpectNoOther();
        const string keep = "Store it in a password manager, apart from the database's backups. Without it nobody can read the "
                            + "secrets of a database whose key ring it encrypts, and it cannot be made again.";
        if (path is null) {
            if (!writesToATerminal())
                throw new CommandException(
                    "Printed no master key, because the output is not a terminal and a log would keep it. Run the command in a "
                    + "terminal, or write the key to a file only its owner can read: key-ring new-master-key --output <file>.", Refused);

            await context.Output.WriteLineAsync(MasterKey.Generate()).ConfigureAwait(false);
            await context.Error.WriteLineAsync($"This is a new master key ({MasterKeys.MasterKeySetting}). {keep}").ConfigureAwait(false);
            return Success;
        }

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try {
            await using var writer = new StreamWriter(path, options);
            await writer.WriteLineAsync(MasterKey.Generate()).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            throw new CommandException(
                File.Exists(path) ? $"{path} exists already and was left as it is. Name a new file." : $"Could not write {path}: {ex.Message}",
                Refused);
        }

        await context.Output.WriteLineAsync($"Wrote a new master key to {path}. {keep} Then delete the file.").ConfigureAwait(false);
        return Success;
    }

    private static async Task<int> CheckAsync(ElarionCommandContext context, CommandLine line, CancellationToken ct) {
        var json = line.Flag("json");
        line.ExpectNoOther();
        await using var provider = Build(context);
        var name = ApplicationName(provider);
        var ring = OpenedKeyRing.Open(await provider.GetRequiredService<SqlKeyRingStore>().ReadAsync(ct).ConfigureAwait(false), Keys(provider));
        var refusal = ring.Refusal(name);
        var report = new KeyRingReport {
            Opens = refusal is null,
            Problem = refusal,
            ApplicationName = name,
            RecordedApplicationNames = ring.ApplicationNames,
            MasterKeyId = ring.Keys.Current.Id,
            PreviousMasterKeyId = ring.Keys.Held.Skip(1).FirstOrDefault()?.Id,
            Entries = ring.Entries.Select(entry => KeyRingReportEntry.From(entry, ring)).ToList()
        };

        if (json) {
            await context.Output.WriteLineAsync(JsonSerializer.Serialize(report, KeyRingJsonContext.Default.KeyRingReport)).ConfigureAwait(false);
            return refusal is null ? Success : Refused;
        }

        foreach (var text in Describe(report, ring)) await context.Output.WriteLineAsync(text).ConfigureAwait(false);
        return refusal is null ? Success : Refused;
    }

    private static IEnumerable<string> Describe(KeyRingReport report, OpenedKeyRing ring) {
        yield return $"Application name: {report.ApplicationName}";
        yield return $"Master key:       {ring.Keys.Ids}";
        foreach (var entry in report.Entries) {
            var dates = entry.ExpiresAt is { } expires
                ? $", active {Day(entry.ActivatesAt)} to {Day(expires)}{(entry.IsRevoked ? ", revoked" : string.Empty)}"
                : string.Empty;
            yield return $"  {(entry.Opens ? "opens        " : "does not open")}  {entry.Name}  stored {Day(entry.StoredAt)}{dates}, under "
                         + string.Join(" and ", entry.MasterKeyIds);
        }

        if (report.Problem is not null) {
            yield return report.Problem;
            yield break;
        }

        yield return report.Entries.Count switch {
            0 => "The key ring is empty: this database holds no key yet.",
            1 => "The one entry opens.",
            _ => $"All {report.Entries.Count} entries open."
        };

        var other = ring.Entries.SelectMany(static entry => entry.MasterKeyIds).Distinct(StringComparer.Ordinal)
            .Where(id => id != ring.Keys.Current.Id).ToList();
        if (other.Count > 0)
            yield return $"The key ring also opens with master key {string.Join(" and ", other)}. Once every node runs with "
                         + $"{ring.Keys.Current.Id} alone, end the change with: key-ring retire-master-key";

        static string Day(DateTimeOffset? at) {
            return at?.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "?";
        }
    }

    private static async Task<int> RetireAsync(ElarionCommandContext context, CommandLine line, CancellationToken ct) {
        line.ExpectNoOther();
        await using var provider = Build(context);
        var keys = Keys(provider);
        if (keys.Held.Count > 1)
            throw new CommandException(
                $"{MasterKeys.PreviousMasterKeySetting} is still set, and a host that holds it adds the copies again. Deploy every node "
                + "without it first. Nothing was deleted.", Refused);

        var name = ApplicationName(provider);
        // Alone, the current master key opens the key ring only when every entry has a copy under it.
        var deleted = await provider.GetRequiredService<SqlKeyRingStore>().WriteAsync((rows, transaction) => {
            var ring = OpenedKeyRing.Open(rows, keys);
            var missing = ring.Entries.Where(entry => !entry.MasterKeyIds.Contains(keys.Current.Id)).Select(static entry => entry.Name).ToList();
            if (missing.Count > 0)
                throw new CommandException(
                    $"No copy under master key {keys.Current.Id} of: {string.Join(", ", missing)}. Start a node with the old master key as "
                    + $"{MasterKeys.PreviousMasterKeySetting} once, which adds them. Nothing was deleted.", Refused);

            ring.ThrowUnlessUsable(name);
            return transaction.RunAsync(KeyRingStatements.DeleteOthers(keys.Current.Id), ct);
        }, ct).ConfigureAwait(false);

        await context.Output.WriteLineAsync(deleted == 0
            ? $"Nothing to delete: every entry is encrypted under master key {keys.Current.Id} alone."
            : $"Deleted {deleted} copies under other master keys. The key ring opens with master key {keys.Current.Id} alone; older "
              + "backups of the database still open with the old one.").ConfigureAwait(false);
        return Success;
    }

    private static async Task<int> RevokeAsync(ElarionCommandContext context, CommandLine line) {
        var force = line.Flag("force");
        line.ExpectNoOther();
        if (!force && !context.Environment.IsDevelopment())
            throw new CommandException(
                $"key-ring revoke-keys signs everybody out, in {context.Environment.EnvironmentName}. Run it with --force to do that. "
                + "Nothing was changed.", Refused);

        await using var provider = Build(context);
        // Read for its refusals: in Development without a master key the keys on this machine would be revoked instead.
        Keys(provider);
        if (KeyRingConfiguration.Gap(provider) is { } gap) throw new KeyRingException(KeyRingFailure.Configuration, gap);

        var manager = provider.GetRequiredService<IKeyManager>();
        var now = DateTimeOffset.UtcNow;
        manager.RevokeAllKeys(now, "key-ring revoke-keys");
        var key = manager.CreateNewKey(now, now + provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.NewKeyLifetime);
        await context.Output.WriteLineAsync(
            $"Revoked every key made before {now.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC and made key-{key.KeyId:D}. Restart every node now: a "
            + "running one goes on with the old keys for up to 24 hours. Everybody has to sign in again. Stored secrets can still be "
            + "read; protect them again, and replace those that may have leaked.").ConfigureAwait(false);
        return Success;
    }

    // A copy, as the database commands build theirs: the application's own provider is not built, and no hosted service of
    // this one is resolved.
    private static ServiceProvider Build(ElarionCommandContext context) {
        IServiceCollection copy = new ServiceCollection();
        foreach (var descriptor in context.Services) copy.Add(descriptor);
        return copy.BuildServiceProvider();
    }

    private static MasterKeys Keys(IServiceProvider provider) {
        return MasterKeys.Read(provider.GetRequiredService<IOptions<KeyRingOptions>>().Value);
    }

    private static string ApplicationName(IServiceProvider provider) {
        return provider.GetRequiredService<IOptions<DataProtectionOptions>>().Value.ApplicationDiscriminator ?? string.Empty;
    }
}
