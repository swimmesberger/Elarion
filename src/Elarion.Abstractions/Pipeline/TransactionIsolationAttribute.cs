using System.Data;

namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// Opens the framework transaction of a command (<c>TransactionDecorator</c>) at <paramref name="level"/> instead of
/// the provider's default (ADR-0123).
/// </summary>
/// <remarks>
/// A nested transactional handler joins the outer transaction with a savepoint and cannot change its level; a unit of
/// work that is asked for another level than the ambient one throws instead of running weaker than declared. A
/// serialization failure is answered as a conflict with the code <see cref="ErrorCodes.ConcurrencyContended"/>
/// (ADR-0138), which tells the caller to send the request again; an <see cref="IUnitOfWorkFailureTranslator"/> answers it
/// otherwise. The answer is a result, not an exception, so <c>[Resilient]</c> does not run the command again for it.
/// </remarks>
/// <param name="level">The isolation level of the transaction.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class TransactionIsolationAttribute(IsolationLevel level) : Attribute {
    /// <summary>The isolation level of the transaction.</summary>
    public IsolationLevel Level { get; } = level;
}
