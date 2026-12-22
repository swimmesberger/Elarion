namespace Elarion.Abstractions.Authorization;

/// <summary>
/// Requires an authenticated caller and nothing more: any signed-in caller may call the operation. It replaces the
/// operation's implicit permission (its name), so it is the declaration for an operation every user has, such as reading
/// one's own profile.
/// </summary>
/// <remarks>
/// Without any declaration an operation requires an authenticated caller who holds the permission named like the
/// operation (ADR-0141). This attribute keeps the first half and drops the second. Like every <c>Require*</c> it
/// combines with the others by AND, and <see cref="AllowAnonymousAttribute"/> wins over it.
/// </remarks>
/// <example>
/// <code>
/// [Operation("profile.get")]
/// [RequireAuthenticated]   // every signed-in caller, no "profile.get" grant needed
/// public sealed class GetProfile(ICurrentUser user) : IHandler&lt;GetProfile.Query, Result&lt;Profile&gt;&gt; { … }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class RequireAuthenticatedAttribute : Attribute;
