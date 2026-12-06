namespace Elarion.Abstractions.Authorization;

/// <summary>
/// Marks a handler as publicly accessible: authorization is skipped entirely. Wins over any <c>Require*</c> attribute
/// and opts the handler out of the implicit requirement every operation has otherwise: an authenticated caller who
/// holds the permission named like the operation (ADR-0141).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class AllowAnonymousAttribute : Attribute;
