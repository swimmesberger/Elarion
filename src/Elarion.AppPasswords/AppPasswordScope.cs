using System.Diagnostics.CodeAnalysis;

namespace Elarion.AppPasswords;

/// <summary>What an app password may be used for (ADR-0111).</summary>
public enum AppPasswordScopeKind {
    /// <summary>
    /// A scope Elarion does not define: an application scope (<see cref="AppPasswordScope.Application"/>), or one a later
    /// version wrote. The API token scheme accepts it only when the host names it with a check (ADR-0256), and the
    /// app-password scheme never.
    /// </summary>
    Application = 0,

    /// <summary><c>dav</c>: a calendar app's account, sent over HTTP Basic.</summary>
    Dav = 1,

    /// <summary><c>calendar-feed:{source}.{key}</c>: a feed token, the read-only ICS feed of one published calendar.</summary>
    CalendarFeed = 2,

    /// <summary>
    /// <c>api:{names}</c>: an API token, sent as a Bearer credential to the application's operations and cut to the
    /// permissions and permission sets it names (ADR-0237).
    /// </summary>
    Api = 3,
}

/// <summary>
/// The scope of an app password: <see cref="Dav"/> for a calendar app's account,
/// <see cref="CalendarFeed(string, string)"/> for a feed token bound to one published calendar,
/// <see cref="Api(IEnumerable{string})"/> for an API token cut to the permissions it names, or
/// <see cref="Application"/> for a scope the application defines and checks itself. The scope is stored as its
/// <see cref="Value"/>, which is also the value of the <see cref="AppPasswordClaimTypes.Scope"/> claim.
/// </summary>
/// <remarks>
/// A feed scope addresses a calendar by its calendar source name and calendar key, each 1 to 64 characters of ASCII
/// letters, digits, <c>-</c> and <c>_</c> (spec 0006, FR-013), as <c>calendar-feed:{source}.{key}</c>. An API scope
/// names permissions (<c>invoices.read</c>) and permission sets (<c>timeTracking:bookTime</c>), comma-separated, as
/// <c>api:invoices.read,timeTracking:bookTime</c> (spec 0081). An application scope is a name and an argument the
/// application reads itself, as <c>registry:pull=acme/web</c> (spec 0094). Two scopes are equal when their values are
/// equal, ordinally.
/// </remarks>
/// <example>
/// <code>
/// await appPasswords.CreateAsync(userId, "iPhone", AppPasswordScope.Dav, ct);
/// await appPasswords.CreateAsync(userId, "Outlook", AppPasswordScope.CalendarFeed("shifts", "u-42"), ct);
/// await appPasswords.CreateAsync(userId, "Nightly export", AppPasswordScope.Api("invoices.read"),
///     new AppPasswordCreateOptions { ExpiresAt = now.AddDays(90) }, ct);
/// await appPasswords.CreateAsync(userId, "Laptop", AppPasswordScope.Application("registry", "pull=acme/web"), ct);
/// </code>
/// </example>
public sealed class AppPasswordScope : IEquatable<AppPasswordScope> {
    /// <summary>The value of the <see cref="Dav"/> scope: <c>dav</c>.</summary>
    public const string DavValue = "dav";

    /// <summary>The prefix of a feed scope's value: <c>calendar-feed:</c>.</summary>
    public const string CalendarFeedPrefix = "calendar-feed:";

    /// <summary>The prefix of an API scope's value: <c>api:</c>.</summary>
    public const string ApiPrefix = "api:";

    /// <summary>The longest scope value accepted: 2000 characters, room for an API scope that names many permissions.</summary>
    public const int MaxLength = 2000;

    /// <summary>The longest name of an application scope: 64 characters.</summary>
    public const int MaxNameLength = 64;

    /// <summary>The longest calendar source name or calendar key of a feed scope: 64 characters.</summary>
    public const int MaxSegmentLength = 64;

    private AppPasswordScope(string value, AppPasswordScopeKind kind, string? source, string? key,
        IReadOnlyList<string>? permissions = null) {
        Value = value;
        Kind = kind;
        CalendarSource = source;
        CalendarKey = key;
        Permissions = permissions ?? [];
    }

    /// <summary>The scope of a calendar app's account, sent over HTTP Basic.</summary>
    public static AppPasswordScope Dav { get; } = new(DavValue, AppPasswordScopeKind.Dav, null, null);

    /// <summary>The scope as stored and as claimed, for example <c>dav</c> or <c>calendar-feed:shifts.u-42</c>.</summary>
    public string Value { get; }

    /// <summary>Which kind of scope this is.</summary>
    public AppPasswordScopeKind Kind { get; }

    /// <summary>The name before the first colon: <c>dav</c>, <c>calendar-feed</c>, <c>api</c> or an application scope's.</summary>
    public string Name => Value.IndexOf(':') is var colon and >= 0 ? Value[..colon] : Value;

    /// <summary>
    /// What follows the first colon, which an application scope's check reads; <see langword="null"/> when the scope has
    /// none.
    /// </summary>
    public string? Argument => Value.IndexOf(':') is var colon and >= 0 ? Value[(colon + 1)..] : null;

    /// <summary>
    /// The permissions and permission sets an API scope names, in the order given; empty for every other kind. They
    /// become the token's permission ceiling (ADR-0237).
    /// </summary>
    public IReadOnlyList<string> Permissions { get; }

    /// <summary>
    /// The scope of an API token: the permissions (<c>invoices.read</c>) and permission sets (<c>timeTracking:bookTime</c>)
    /// it may use, at least one, duplicates dropped. Its caller holds a permission only when its user holds it and the
    /// scope names it (ADR-0237). Creating the token checks the names against the permission catalog.
    /// </summary>
    /// <param name="permissions">The names; pass the generated <c>ElarionPermissions</c> and <c>ElarionPermissionSets</c> constants.</param>
    /// <exception cref="ArgumentException">
    /// No name, a name that is empty or holds a comma, whitespace or more than one colon, or a value longer than
    /// <see cref="MaxLength"/>.
    /// </exception>
    public static AppPasswordScope Api(params IEnumerable<string> permissions) {
        ArgumentNullException.ThrowIfNull(permissions);
        var names = new List<string>();
        foreach (var permission in permissions) {
            if (!IsPermissionName(permission))
                throw new ArgumentException(
                    $"'{permission}' is not a permission or permission set name.", nameof(permissions));
            if (!names.Contains(permission, StringComparer.Ordinal)) names.Add(permission);
        }

        if (names.Count == 0)
            throw new ArgumentException("An API scope names at least one permission or permission set.",
                nameof(permissions));
        var value = ApiPrefix + string.Join(',', names);
        if (value.Length > MaxLength)
            throw new ArgumentException($"An app password scope must be at most {MaxLength} characters.",
                nameof(permissions));
        return new AppPasswordScope(value, AppPasswordScopeKind.Api, null, null, names);
    }

    /// <summary>The calendar source name of a feed scope; <see langword="null"/> for any other kind.</summary>
    public string? CalendarSource { get; }

    /// <summary>The calendar key of a feed scope; <see langword="null"/> for any other kind.</summary>
    public string? CalendarKey { get; }

    /// <summary>The scope of a feed token for the published calendar <paramref name="key"/> of <paramref name="source"/>.</summary>
    /// <param name="source">The calendar source name: 1 to 64 ASCII letters, digits, <c>-</c> or <c>_</c>.</param>
    /// <param name="key">The calendar key within the source: 1 to 64 ASCII letters, digits, <c>-</c> or <c>_</c>.</param>
    /// <exception cref="ArgumentException">A segment is empty, too long, or holds another character.</exception>
    public static AppPasswordScope CalendarFeed(string source, string key) {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(key);
        if (!IsSegment(source))
            throw new ArgumentException(
                $"A calendar source name must be 1 to {MaxSegmentLength} ASCII letters, digits, '-' or '_'.", nameof(source));
        if (!IsSegment(key))
            throw new ArgumentException(
                $"A calendar key must be 1 to {MaxSegmentLength} ASCII letters, digits, '-' or '_'.", nameof(key));
        return new AppPasswordScope(CalendarFeedPrefix + source + "." + key, AppPasswordScopeKind.CalendarFeed, source, key);
    }

    /// <summary>
    /// A scope the application defines (ADR-0256): a name and an argument only its own code reads. A token of it signs in
    /// on an API token scheme that accepts <paramref name="name"/> with a check, and nowhere else. Elarion checks the
    /// characters, not the meaning: validate the argument before issuing a token for it.
    /// </summary>
    /// <param name="name">
    /// The name, 1 to <see cref="MaxNameLength"/> lowercase ASCII letters, digits or <c>-</c>; not <c>dav</c>,
    /// <c>calendar-feed</c> or <c>api</c>.
    /// </param>
    /// <param name="argument">What the scope covers, printable ASCII without spaces, or <see langword="null"/> for none.</param>
    /// <exception cref="ArgumentException">
    /// The name or the argument holds another character, the name is Elarion's, or the value is longer than
    /// <see cref="MaxLength"/>.
    /// </exception>
    /// <example>
    /// <code>
    /// AppPasswordScope.Application("registry", "pull=acme/web").Value   // registry:pull=acme/web
    /// </code>
    /// </example>
    public static AppPasswordScope Application(string name, string? argument = null) {
        if (!IsApplicationName(name))
            throw new ArgumentException(
                $"An application scope's name must be 1 to {MaxNameLength} lowercase ASCII letters, digits or '-', and none "
                + "of 'dav', 'calendar-feed' and 'api'.", nameof(name));
        if (argument is not null && (argument.Length == 0 || !IsArgument(argument)))
            throw new ArgumentException(
                "An application scope's argument must be printable ASCII without spaces, or null.", nameof(argument));
        var value = argument is null ? name : name + ":" + argument;
        if (value.Length > MaxLength)
            throw new ArgumentException($"An app password scope must be at most {MaxLength} characters.",
                nameof(argument));
        return new AppPasswordScope(value, AppPasswordScopeKind.Application, null, null);
    }

    /// <summary>Whether <paramref name="name"/> may name an application scope.</summary>
    internal static bool IsApplicationName([NotNullWhen(true)] string? name) {
        return name is { Length: > 0 and <= MaxNameLength } && IsName(name)
               && name is not (DavValue or "calendar-feed" or "api");
    }

    /// <summary>
    /// Reads a stored or claimed scope value. <c>dav</c>, well-formed feed scopes and well-formed API scopes get their
    /// kind; any other value of lowercase letters, digits and <c>-</c>, optionally followed by <c>:</c> and printable
    /// ASCII, is an <see cref="AppPasswordScopeKind.Application"/> scope, so a row written by a later version still reads.
    /// </summary>
    /// <exception cref="FormatException">The value is empty, longer than <see cref="MaxLength"/>, or malformed.</exception>
    public static AppPasswordScope Parse(string value) {
        ArgumentNullException.ThrowIfNull(value);
        return TryParse(value, out var scope)
            ? scope
            : throw new FormatException($"'{value}' is not an app password scope.");
    }

    /// <summary>Reads a scope value as <see cref="Parse"/> does, without throwing.</summary>
    public static bool TryParse([NotNullWhen(true)] string? value, [NotNullWhen(true)] out AppPasswordScope? scope) {
        scope = null;
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength) return false;
        if (string.Equals(value, DavValue, StringComparison.Ordinal)) {
            scope = Dav;
            return true;
        }

        if (value.StartsWith(CalendarFeedPrefix, StringComparison.Ordinal)) {
            var rest = value.AsSpan(CalendarFeedPrefix.Length);
            var dot = rest.IndexOf('.');
            if (dot < 0) return false;
            var source = rest[..dot].ToString();
            var key = rest[(dot + 1)..].ToString();
            if (!IsSegment(source) || !IsSegment(key)) return false;
            scope = new AppPasswordScope(value, AppPasswordScopeKind.CalendarFeed, source, key);
            return true;
        }

        if (value.StartsWith(ApiPrefix, StringComparison.Ordinal)) {
            var names = value[ApiPrefix.Length..].Split(',');
            foreach (var permission in names)
                if (!IsPermissionName(permission))
                    return false;
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length) return false;
            scope = new AppPasswordScope(value, AppPasswordScopeKind.Api, null, null, names);
            return true;
        }

        var colon = value.IndexOf(':');
        if (!IsName(colon < 0 ? value.AsSpan() : value.AsSpan(0, colon))) return false;
        if (colon >= 0 && !IsArgument(value.AsSpan(colon + 1))) return false;
        scope = new AppPasswordScope(value, AppPasswordScopeKind.Application, null, null);
        return true;
    }

    /// <inheritdoc />
    public bool Equals(AppPasswordScope? other) {
        return other is not null && string.Equals(Value, other.Value, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) {
        return obj is AppPasswordScope other && Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode() {
        return StringComparer.Ordinal.GetHashCode(Value);
    }

    /// <summary>Returns <see cref="Value"/>.</summary>
    public override string ToString() {
        return Value;
    }

    /// <summary>Whether two scopes have the same value.</summary>
    public static bool operator ==(AppPasswordScope? left, AppPasswordScope? right) {
        return left is null ? right is null : left.Equals(right);
    }

    /// <summary>Whether two scopes have different values.</summary>
    public static bool operator !=(AppPasswordScope? left, AppPasswordScope? right) {
        return !(left == right);
    }

    // A permission (resource.verb) or a permission set (module:name): ASCII letters, digits, '.', '-' and '_', with at
    // most one colon inside, which marks a set. No comma or whitespace, which would break the stored list.
    private static bool IsPermissionName(string? name) {
        if (string.IsNullOrEmpty(name) || name[0] == ':' || name[^1] == ':') return false;
        var colons = 0;
        foreach (var c in name) {
            if (c == ':') {
                colons++;
                continue;
            }

            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')) return false;
        }

        return colons <= 1;
    }

    internal static bool IsName(ReadOnlySpan<char> name) {
        foreach (var c in name)
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
                return false;
        return !name.IsEmpty;
    }

    internal static bool IsArgument(ReadOnlySpan<char> argument) {
        return !argument.ContainsAnyExceptInRange('!', '~');
    }

    private static bool IsSegment(ReadOnlySpan<char> segment) {
        if (segment.IsEmpty || segment.Length > MaxSegmentLength) return false;
        foreach (var c in segment)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                return false;
        return true;
    }
}
