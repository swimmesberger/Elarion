using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Elarion.AppPasswords.AspNetCore;

/// <summary>
/// The options of the API token scheme (ADR-0237, ADR-0256): how a token may arrive besides <c>Authorization: Bearer</c>,
/// and which scopes the scheme takes. With the defaults it reads Bearer only and takes the scope <c>api</c> only. It never
/// takes a calendar app's password or a feed token, however one arrives.
/// </summary>
/// <example>
/// <code>
/// builder.Services.AddAuthentication().AddElarionApiTokenAuthentication(o =&gt; {
///     o.AcceptBasic = true;                       // curl -u any:TOKEN, and tools that only know a password
///     o.TokenHeaders.Add("X-Api-Key");            // tools that send a key in a header of their own
///     o.AcceptScope("registry", async ctx =&gt;      // a scope of the application, checked by its code
///         await Registry.MayAsync(ctx.Match, ctx.HttpContext.Request, ctx.CancellationToken)
///             ? AppPasswordScopeResult.Accept()
///             : AppPasswordScopeResult.Refuse);
/// });
/// </code>
/// </example>
public sealed class ApiTokenAuthenticationOptions : AppPasswordSchemeOptions {
    // The headers that carry other credentials: a token read from one would shadow what the request is really about.
    private static readonly string[] ReservedHeaders =
        [HeaderNames.Authorization, HeaderNames.ProxyAuthorization, HeaderNames.Cookie];

    private readonly Dictionary<string, Func<AppPasswordScopeContext, ValueTask<AppPasswordScopeResult>>> _scopes =
        new(StringComparer.Ordinal);

    /// <summary>Creates the options with the default events, for Bearer tokens of scope <c>api</c>.</summary>
    public ApiTokenAuthenticationOptions() : base(ApiTokenAuthenticationDefaults.Realm) {
    }

    /// <summary>
    /// Whether the password of HTTP Basic is read as a token, for tools that know a user name and a password only. Default
    /// <see langword="false"/>. The challenge then offers Basic beside Bearer.
    /// </summary>
    /// <remarks>
    /// A browser that once asked for the password sends it on every later request, also one another site caused. Keep the
    /// cross-origin protection on routes a browser can reach.
    /// </remarks>
    public bool AcceptBasic { get; set; }

    /// <summary>
    /// The only user name HTTP Basic may carry, compared exactly; <see langword="null"/> (the default) for any, because the
    /// token alone says who calls. <see cref="AppPasswordAuthenticationEvents.OnValidateUserName"/> can compare it with the
    /// owner. Setting it without <see cref="AcceptBasic"/> fails the start.
    /// </summary>
    public string? BasicUserName { get; set; }

    /// <summary>
    /// The request headers that hold a token as their whole value, such as <c>X-Api-Key</c>; none by default. A request that
    /// carries one is decided by it alone: <c>Authorization</c> is not read, also when the token is refused. With several,
    /// the first one listed that the request carries decides.
    /// </summary>
    public IList<string> TokenHeaders { get; } = [];

    /// <summary>
    /// Whether the scheme takes tokens of scope <c>api</c>. Default <see langword="true"/>; <see langword="false"/> for a
    /// scheme that serves application scopes only, so an endpoint that checks its own scope never sees another token.
    /// </summary>
    public bool AcceptApiScope { get; set; } = true;

    /// <summary>
    /// Takes tokens of the application scope <paramref name="name"/> (<see cref="AppPasswordScope.Application"/>) that
    /// <paramref name="check"/> accepts. It runs on every request with such a token, after the token was verified and before
    /// its principal is created, and reads the scope's argument.
    /// </summary>
    /// <param name="name">The scope's name; not <c>dav</c>, <c>calendar-feed</c> or <c>api</c>.</param>
    /// <param name="check">
    /// Refuses the request, or accepts it with the permissions the scope stands for. These are the caller's permission
    /// ceiling: it holds one only when its owner holds it too, and with none it holds no permission at all.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is no application scope's name, or was added already.</exception>
    public void AcceptScope(string name, Func<AppPasswordScopeContext, ValueTask<AppPasswordScopeResult>> check) {
        ArgumentNullException.ThrowIfNull(check);
        // The scope's factory holds the rule for the name.
        name = AppPasswordScope.Application(name).Name;
        if (!_scopes.TryAdd(name, check))
            throw new ArgumentException($"The scheme already accepts the application scope '{name}'.", nameof(name));
    }

    /// <summary>The check of the application scope <paramref name="scope"/>; null for an <c>api</c> scope.</summary>
    internal Func<AppPasswordScopeContext, ValueTask<AppPasswordScopeResult>>? CheckOf(AppPasswordScope scope) {
        return scope.Kind == AppPasswordScopeKind.Application ? _scopes.GetValueOrDefault(scope.Name) : null;
    }

    internal override AppPasswordCredentialKind? Locate(HttpRequest request, out string value) {
        foreach (var header in TokenHeaders) {
            string? sent = request.Headers[header];
            if (string.IsNullOrWhiteSpace(sent)) continue;
            value = sent.Trim();
            return AppPasswordCredentialKind.Header;
        }

        if (TryGetAuthorization(request, "Bearer ", out value)) return AppPasswordCredentialKind.Bearer;
        return AcceptBasic && TryGetAuthorization(request, "Basic ", out value) ? AppPasswordCredentialKind.Basic : null;
    }

    // The scope decides, not the way the token arrived (spec 0094, FR-021).
    internal override bool Accepts(AppPasswordCredentialKind kind, AppPasswordScope scope) {
        return scope.Kind switch {
            AppPasswordScopeKind.Api => AcceptApiScope,
            AppPasswordScopeKind.Application => _scopes.ContainsKey(scope.Name),
            _ => false,
        };
    }

    /// <inheritdoc />
    public override void Validate() {
        base.Validate();
        if (BasicUserName is not null && !AcceptBasic)
            throw new InvalidOperationException(
                "ApiTokenAuthenticationOptions.BasicUserName is set, but AcceptBasic is not, so no user name is ever read.");
        foreach (var header in TokenHeaders)
            if (!AppPasswordChallenge.IsToken(header) || ReservedHeaders.Contains(header, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"ApiTokenAuthenticationOptions.TokenHeaders names '{header}', which is no header name or one that "
                    + $"carries other credentials ({string.Join(", ", ReservedHeaders)}).");
        if (!AcceptApiScope && _scopes.Count == 0)
            throw new InvalidOperationException(
                "The API token scheme accepts no scope: ApiTokenAuthenticationOptions.AcceptApiScope is false and "
                + "AcceptScope named none.");
    }
}

/// <summary>What the check of an application scope answers (<see cref="ApiTokenAuthenticationOptions.AcceptScope"/>).</summary>
public sealed class AppPasswordScopeResult {
    private AppPasswordScopeResult(bool accepted, IReadOnlyList<string> permissions) {
        Accepted = accepted;
        Permissions = permissions;
    }

    /// <summary>The token is not good for this request, which is answered like one with an unknown token.</summary>
    public static AppPasswordScopeResult Refuse { get; } = new(false, []);

    /// <summary>Whether the request is signed in.</summary>
    public bool Accepted { get; }

    /// <summary>The permissions and permission sets the scope stands for, the caller's permission ceiling; empty for none.</summary>
    public IReadOnlyList<string> Permissions { get; }

    /// <summary>
    /// Signs the request in under a permission ceiling of <paramref name="permissions"/>. Without any, the caller holds no
    /// permission: it reaches endpoints that check the scope themselves, and no operation that requires a permission.
    /// </summary>
    /// <param name="permissions">Permissions and permission sets, as for <see cref="AppPasswordScope.Api"/>.</param>
    /// <exception cref="ArgumentException">A name is empty.</exception>
    public static AppPasswordScopeResult Accept(params IEnumerable<string> permissions) {
        ArgumentNullException.ThrowIfNull(permissions);
        var names = permissions.ToArray();
        if (Array.Exists(names, string.IsNullOrWhiteSpace))
            throw new ArgumentException("A permission name must not be empty.", nameof(permissions));
        return new AppPasswordScopeResult(true, names);
    }
}
