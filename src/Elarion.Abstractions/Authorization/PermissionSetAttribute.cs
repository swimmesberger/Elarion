namespace Elarion.Abstractions.Authorization;

/// <summary>
/// Declares a <b>permission set</b> of the module whose declaration it is on: a described bundle of the module's own
/// permissions that together let a caller do one task with the module (ADR-0217). The host grants it to a role as it
/// grants a permission, by its id <c>{module}:{name}</c> (<c>timeTracking:bookTime</c>), and the permission checker
/// expands it into its permissions as the running module version defines them. Code never checks a set: handlers,
/// <c>[RequirePermission]</c> and the frontend's <c>can(…)</c> check permissions.
/// </summary>
/// <remarks>
/// <para>
/// Name a set after a task, as an imperative verb phrase ("Book time", <c>bookTime</c>), never after a person: what a
/// person is to the organization is a role, and the application's to name. A set lists only its module's
/// permissions, those its operations require and those it declares with <see cref="DeclarePermissionAttribute"/>; two
/// sets may share a permission. A module that declares sets should put each of its permissions in one, so a host can
/// grant everything the module does without knowing its operations (<c>ELAUTH014</c>).
/// </para>
/// <para>
/// A set's contents are part of the module's public contract: the module's schema export lists them, so a version that
/// widens a set shows as a diff, and a host's grant snapshot shows what it widens for each role.
/// </para>
/// </remarks>
/// <param name="name">The set's name within its module, a camel-case identifier (<c>bookTime</c>).</param>
/// <param name="label">What an administrator reads ("Book time").</param>
/// <example>
/// <code>
/// [AppModule("TimeTracking")]
/// [PermissionSet("bookTime", "Book time",
///     Description = "Book time against the application's targets and see your entries.",
///     Permissions = ["timeTracking.book", "timeTracking.listEntries", "timeTracking.listTasks", "timeTracking.searchTargets"])]
/// [PermissionSet("planTasks", "Plan tasks", Permissions = ["timeTracking.addTask", "timeTracking.listTasks"])]
/// public sealed class TimeTrackingModule;
///
/// // In the host:
/// grants.Grant("employee", ElarionPermissionSets.TimeTracking.BookTime);
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class PermissionSetAttribute(string name, string label) : Attribute {
    /// <summary>The character between the module and the name in a set's id; a permission never contains it.</summary>
    public const char Separator = ':';

    /// <summary>The set's name within its module (<c>bookTime</c>).</summary>
    public string Name { get; } = name;

    /// <summary>What an administrator reads ("Book time").</summary>
    public string Label { get; } = label;

    /// <summary>What the set lets a caller do, in a sentence an administrator reads; <see langword="null"/> for none.</summary>
    public string? Description { get; init; }

    /// <summary>The module's permissions the set holds, as <c>[RequirePermission]</c> spells them.</summary>
    public string[] Permissions { get; init; } = [];

    /// <summary>
    /// The id of the set <paramref name="name"/> of <paramref name="module"/>: the module's name in camel case, the
    /// <see cref="Separator"/> and the name (<c>TimeTracking</c>, <c>bookTime</c> → <c>timeTracking:bookTime</c>).
    /// </summary>
    /// <param name="module">The module's name.</param>
    /// <param name="name">The set's name.</param>
    /// <returns>The set's id.</returns>
    public static string IdOf(string module, string name) {
        ArgumentException.ThrowIfNullOrEmpty(module);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return char.ToLowerInvariant(module[0]) + module[1..] + Separator + name;
    }

    /// <summary>Whether <paramref name="value"/>, a value of a grant, names a permission set rather than a permission.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when it contains the <see cref="Separator"/>.</returns>
    public static bool IsSetId(string value) {
        ArgumentNullException.ThrowIfNull(value);
        return value.Contains(Separator);
    }
}
