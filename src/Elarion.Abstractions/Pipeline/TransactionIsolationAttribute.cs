using System.Data;

namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// Opens the framework transaction of a command (<c>TransactionDecorator</c>) at <paramref name="level"/> instead of
/// the provider's default (ADR-0123).
/// </summary>
/// <remarks>
/// A nested transactional handler joins the outer transaction with a savepoint and cannot change its level; a unit of
/// work that is asked for another level than the ambient one throws instead of running weaker than declared. Answer a
/// serialization failure with an <see cref="IUnitOfWorkFailureTranslator"/> (a conflict) or retry the whole unit of
/// work with <c>[Resilient]</c>, which runs outside the transaction.
/// </remarks>
/// <param name="level">The isolation level of the transaction.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class TransactionIsolationAttribute(IsolationLevel level) : Attribute {
    /// <summary>The isolation level of the transaction.</summary>
    public IsolationLevel Level { get; } = level;
}
