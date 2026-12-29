using System.Security.Cryptography;
using System.Xml.Linq;
using Elarion.Sql;
using Elarion.Threading;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Internal;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// The key ring in the database, as Data Protection reads and writes it (ADR-0261). A key ring that does not open is refused
/// here, not only at the start: Data Protection makes no key when reading throws.
/// </summary>
/// <remarks>
/// The interface is synchronous and the SQL session is not, so each call blocks on a task of its own, without the caller's
/// execution flow. The host loads the key ring while it starts, and Data Protection refreshes it on a background thread.
/// </remarks>
internal sealed partial class SqlKeyRingRepository(
    SqlKeyRingStore store,
    IOptions<KeyRingOptions> options,
    IOptions<DataProtectionOptions> dataProtection,
    IXmlRepository? source,
    IActivator activator,
    string? contentRoot,
    TimeProvider time,
    ILogger<SqlKeyRingRepository> logger) : IXmlRepository {
    // Data Protection reads the key ring and stores a new key right after it. A key stored later than this was asked for.
    private static readonly TimeSpan ReadBeforeStore = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private MasterKeys? _keys;
    private LastRead? _lastRead;

    private string ApplicationName => dataProtection.Value.ApplicationDiscriminator ?? string.Empty;

    public IReadOnlyCollection<XElement> GetAllElements() {
        return Block(LoadAsync);
    }

    public void StoreElement(XElement element, string friendlyName) {
        ArgumentNullException.ThrowIfNull(element);
        Block(() => StoreAsync(element));
    }

    private static T Block<T>(Func<Task<T>> work) {
        return OwnFlow.Start(work, static work => Task.Run(work)).GetAwaiter().GetResult();
    }

    private async Task<IReadOnlyCollection<XElement>> LoadAsync() {
        var keys = Keys();
        var name = ApplicationName;
        var started = time.GetTimestamp();
        var ring = OpenedKeyRing.Open(await store.ReadAsync(CancellationToken.None).ConfigureAwait(false), keys);
        var old = ReadSource(ring);
        ring.ThrowUnlessUsable(name);
        if (old.Count > 0 || ring.LacksCopies)
            ring = await store.WriteAsync((rows, transaction) => CompleteAsync(rows, transaction, keys, name, old), CancellationToken.None)
                .ConfigureAwait(false);

        lock (_gate) _lastRead = new LastRead(started, ring.Entries.Select(static entry => entry.Name).ToHashSet(StringComparer.Ordinal));
        return ring.Elements.ToList();
    }

    // Under the lock: the entries of the old key ring that are not there yet, and a copy of each entry per held master key.
    private async Task<OpenedKeyRing> CompleteAsync(List<KeyRingRow> rows, ISqlTransaction transaction, MasterKeys keys, string name,
        IReadOnlyDictionary<string, XElement> old) {
        var ring = OpenedKeyRing.Open(rows, keys).ThrowUnlessUsable(name);
        var copies = 0;
        foreach (var entry in ring.Entries)
            foreach (var key in keys.Held.Where(key => !entry.MasterKeyIds.Contains(key.Id)))
                copies += await InsertAsync(transaction, key, entry.Name, name, entry.Element!).ConfigureAwait(false);

        var known = ring.Entries.Select(static entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        var taken = old.Where(entry => !known.Contains(entry.Key)).ToList();
        foreach (var (entry, element) in taken)
            foreach (var key in keys.Held)
                await InsertAsync(transaction, key, entry, name, element).ConfigureAwait(false);

        if (copies > 0) LogCopied(copies, keys.Ids);
        if (taken.Count == 0 && copies == 0) return ring;

        if (taken.Count > 0) LogTakenOver(taken.Count);
        return OpenedKeyRing.Open(await transaction.RunAsync(KeyRingStatements.All(), CancellationToken.None).ConfigureAwait(false), keys);
    }

    private async Task<bool> StoreAsync(XElement element) {
        var keys = Keys();
        var name = ApplicationName;
        // Without the wrapper of the marker encryptor, so no type name is stored.
        var plain = KeyRingElement.Decrypt(element, activator);
        return await store.WriteAsync(async (rows, transaction) => {
            var ring = OpenedKeyRing.Open(rows, keys).ThrowUnlessUsable(name);
            if (KeyRingElement.IsKey(plain)) {
                if (AnotherNodeMadeIt(plain, ring) is { } theirs) {
                    LogAnotherNode(theirs);
                    return false;
                }

                if (!ring.Elements.Any(KeyRingElement.IsKey)) LogFirstKey(keys.Current.Id);
            }

            foreach (var key in keys.Held)
                await InsertAsync(transaction, key, KeyRingElement.NameOf(plain), name, plain).ConfigureAwait(false);
            return true;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    // The name of a key another node stored since this one read the key ring and that covers the time the new key is for. Data
    // Protection reads the key ring again after storing, and takes that one.
    private string? AnotherNodeMadeIt(XElement key, OpenedKeyRing ring) {
        LastRead? read;
        lock (_gate) read = _lastRead;
        if (read is null || time.GetElapsedTime(read.At) > ReadBeforeStore) return null;

        var from = KeyRingElement.Date(key, "activationDate");
        return ring.Entries.FirstOrDefault(entry => entry.Element is { } other
                                                    && KeyRingElement.IsKey(other)
                                                    && !read.Names.Contains(entry.Name)
                                                    && KeyRingElement.Date(other, "activationDate") <= from + ClockSkew
                                                    && KeyRingElement.Date(other, "expirationDate") > from
                                                    && !KeyRingElement.IsRevoked(other, ring.Elements))?.Name;
    }

    private static async Task<int> InsertAsync(ISqlTransaction transaction, MasterKey key, string name, string applicationName,
        XElement element) {
        var plaintext = KeyRingElement.ToBytes(element);
        try {
            var payload = KeyRingCipher.Encrypt(key, name, applicationName, plaintext);
            return await transaction.RunAsync(KeyRingStatements.Insert(name, key.Id, applicationName, payload), CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    // The entries of the key ring the host configured before that the database does not have, decrypted, by name.
    private Dictionary<string, XElement> ReadSource(OpenedKeyRing ring) {
        var entries = new Dictionary<string, XElement>(StringComparer.Ordinal);
        if (source is null) return entries;

        var known = ring.Entries.Select(static entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var element in source.GetAllElements()) {
            var name = KeyRingElement.NameOf(element);
            if (known.Contains(name) || entries.ContainsKey(name)) continue;

            // Before decrypting: the name is what the operator has to set first.
            if (ApplicationName == KeyRingApplicationName.Unset) throw NameNotSet(ring);

            try {
                entries.Add(name, KeyRingElement.Decrypt(element, activator));
            }
            catch (Exception ex) {
                throw new KeyRingException(KeyRingFailure.Unreadable,
                    $"The key ring this host configured before cannot be taken over: its entry {name} cannot be decrypted. Give the "
                    + "host the certificate or the key it was encrypted with (ProtectKeysWith…, UnprotectKeysWithAnyCertificate). "
                    + "Nothing was changed.", ex);
            }
        }

        return entries;
    }

    private KeyRingException NameNotSet(OpenedKeyRing ring) {
        var old = contentRoot ?? string.Empty;
        return new KeyRingException(KeyRingFailure.Configuration,
            ring.Entries.Count == 0
                ? "The key ring this host configured before is taken over into the database, and the host never set an application "
                  + "name: what it protected carries its directory as the name, and opens under that name only. Set it: "
                  + $"builder.Services.AddDataProtection().SetApplicationName(\"{OpenedKeyRing.Escape(old)}\"). If the application ran "
                  + "in another directory before, use that one, with the separator at the end. Nothing was changed."
                : "The key ring this host configured before has entries the database does not have, and the two cannot become one: the "
                  + $"old one was used with the directory as the application name (\"{old}\"), the one in the database with "
                  + $"\"{string.Join("\", \"", ring.ApplicationNames)}\". Remove the old configuration to go on with the database. "
                  + "Nothing was changed.");
    }

    // Read on first use, not when the options are built, so that every failure is one of a read or a write.
    private MasterKeys Keys() {
        lock (_gate) return _keys ??= MasterKeys.Read(options.Value);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "Made the first key of the key ring in this database, under master key {MasterKeyId}. A new application expects this. If the "
        + "database already held secrets, their key ring is somewhere else: configure it (PersistKeysTo…) and it is taken over.")]
    private partial void LogFirstKey(string masterKeyId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Another node just made {Key} for the key ring; this node uses it too.")]
    private partial void LogAnotherNode(string key);

    [LoggerMessage(Level = LogLevel.Information, Message =
        "Took {Count} entries of the key ring this host configured before into the database. The old configuration and the old "
        + "place are no longer needed once every node runs with this version.")]
    private partial void LogTakenOver(int count);

    [LoggerMessage(Level = LogLevel.Information, Message =
        "Added {Count} copies of entries of the key ring, so that each opens with every master key this host holds ({MasterKeyIds}).")]
    private partial void LogCopied(int count, string masterKeyIds);

    private sealed record LastRead(long At, HashSet<string> Names);
}
