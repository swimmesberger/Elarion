using System.Text;
using System.Text.Json;
using Elarion.Abstractions.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing;

/// <summary>
/// The grant snapshot (ADR-0217): the effective permissions of every role a host's grants name, and those of every
/// authenticated caller, with the modules' permission sets expanded, as a committed file. A module version that widens a
/// set, or a new module that a <c>GrantAll</c> role now covers, changes what a role may do without a line of the host
/// changing; the snapshot makes that a diff in the pull request that updates the package.
/// </summary>
/// <remarks>
/// <para>
/// The permissions are those of the permission catalog, the ones the composed modules' operations require and declare;
/// a role granted every permission lists every catalog permission. Set ids never appear: a set is what a host grants,
/// a permission is what a caller holds.
/// </para>
/// <para>
/// <see cref="VerifyAsync"/> follows the convention of the module template's requirements test: when the file differs
/// it is rewritten and the call fails, naming what each role gained and lost, so the change is committed deliberately.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Fact]
/// public async Task TheGrants_AreTheCommittedOnes() {
///     await ElarionGrantSnapshot.VerifyAsync(host.Services, Path.Combine(RepositoryFolder, ElarionGrantSnapshot.FileName));
/// }
/// </code>
/// </example>
public static class ElarionGrantSnapshot {
    /// <summary>The file name a host commits its snapshot as.</summary>
    public const string FileName = "elarion-grants.json";

    private const string AuthenticatedKey = "authenticated";
    private const string RolesKey = "roles";

    /// <summary>The snapshot of the host's grants, as the file holds it: indented JSON with LF line endings.</summary>
    /// <param name="services">The host's services, with authorization registered (<c>AddElarionAuthorization</c>).</param>
    /// <returns>The snapshot.</returns>
    public static string Of(IServiceProvider services) {
        ArgumentNullException.ThrowIfNull(services);
        return Write(Read(services));
    }

    /// <summary>
    /// Compares the host's grants with the snapshot at <paramref name="path"/>. When they differ, or the file does not
    /// exist, it writes the file and throws, naming the permissions each role gained and lost: commit the file.
    /// </summary>
    /// <param name="services">The host's services, with authorization registered (<c>AddElarionAuthorization</c>).</param>
    /// <param name="path">The committed snapshot, conventionally <see cref="FileName"/> beside the host project.</param>
    /// <param name="cancellationToken">Cancels reading and writing the file.</param>
    /// <exception cref="InvalidOperationException">The snapshot differed and is rewritten.</exception>
    public static async Task VerifyAsync(
        IServiceProvider services, string path, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(path);

        var current = Read(services);
        var expected = Write(current);
        var committed = File.Exists(path)
            ? (await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)).ReplaceLineEndings("\n")
            : null;
        if (committed == expected) return;

        var changes = committed is null ? null : Describe(Parse(committed), current);
        await File.WriteAllTextAsync(path, expected, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException(committed is null
            ? $"{path} did not exist and is written with the effective permissions of the grants: commit it."
            : $"{path} did not list the effective permissions of the grants and is rewritten: commit it. {changes}");
    }

    // Whom the grants give each catalog permission to: every authenticated caller, or the roles granted it.
    private static SortedDictionary<string, SortedSet<string>> Read(IServiceProvider services) {
        var grants = services.GetService<IPermissionGrants>()
                     ?? throw new InvalidOperationException(
                         "The host registers no permission grants: call AddElarionAuthorization (UseAuthorization).");
        var catalog = services.GetRequiredService<IPermissionCatalog>();

        var holders = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal) {
            [AuthenticatedKey] = new(StringComparer.Ordinal)
        };
        foreach (var permission in catalog.Permissions) {
            if (grants.IsGrantedToAuthenticated(permission))
                holders[AuthenticatedKey].Add(permission);
            foreach (var role in grants.RolesGranted(permission))
                Holder(holders, RoleKey(role)).Add(permission);
        }

        return holders;
    }

    private static string Write(SortedDictionary<string, SortedSet<string>> holders) {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n" })) {
            writer.WriteStartObject();
            writer.WritePropertyName(AuthenticatedKey);
            WriteArray(writer, holders[AuthenticatedKey]);
            writer.WriteStartObject(RolesKey);
            foreach (var (key, permissions) in holders)
                if (key != AuthenticatedKey) {
                    writer.WritePropertyName(key[RolePrefix.Length..]);
                    WriteArray(writer, permissions);
                }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    private static void WriteArray(Utf8JsonWriter writer, IEnumerable<string> values) {
        writer.WriteStartArray();
        foreach (var value in values) writer.WriteStringValue(value);
        writer.WriteEndArray();
    }

    // A file that does not parse compares as empty: everything the grants give is then named as added.
    private static SortedDictionary<string, SortedSet<string>> Parse(string json) {
        var holders = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        try {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty(AuthenticatedKey, out var authenticated))
                Holder(holders, AuthenticatedKey).UnionWith(Strings(authenticated));
            if (document.RootElement.TryGetProperty(RolesKey, out var roles) && roles.ValueKind == JsonValueKind.Object)
                foreach (var role in roles.EnumerateObject())
                    Holder(holders, RoleKey(role.Name)).UnionWith(Strings(role.Value));
        }
        catch (JsonException) {
            holders.Clear();
        }

        return holders;
    }

    private static IEnumerable<string> Strings(JsonElement array) {
        return array.ValueKind != JsonValueKind.Array
            ? []
            : array.EnumerateArray()
                .Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString()!);
    }

    // "Role admin gained invoices.create; every authenticated caller lost clients.list."
    private static string Describe(
        SortedDictionary<string, SortedSet<string>> committed, SortedDictionary<string, SortedSet<string>> current) {
        var sentences = new List<string>();
        foreach (var key in committed.Keys.Union(current.Keys).Distinct().Order(StringComparer.Ordinal)) {
            var before = committed.GetValueOrDefault(key) ?? [];
            var after = current.GetValueOrDefault(key) ?? [];
            var who = key == AuthenticatedKey ? "Every authenticated caller" : $"Role '{key[RolePrefix.Length..]}'";
            var gained = after.Except(before).ToArray();
            var lost = before.Except(after).ToArray();
            if (gained.Length > 0) sentences.Add($"{who} gained {string.Join(", ", gained)}.");
            if (lost.Length > 0) sentences.Add($"{who} lost {string.Join(", ", lost)}.");
        }

        return sentences.Count == 0 ? "Only the file's formatting changed." : string.Join(" ", sentences);
    }

    // Roles are keyed with a prefix so a role named "authenticated" is not every authenticated caller.
    private const string RolePrefix = "role:";

    private static string RoleKey(string role) {
        return RolePrefix + role;
    }

    private static SortedSet<string> Holder(SortedDictionary<string, SortedSet<string>> holders, string key) {
        if (!holders.TryGetValue(key, out var set))
            holders[key] = set = new SortedSet<string>(StringComparer.Ordinal);
        return set;
    }
}
