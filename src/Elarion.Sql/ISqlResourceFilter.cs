using Elarion.Abstractions.Authorization;

namespace Elarion.Sql;

/// <summary>
/// A class with <see cref="ResourceFilterAttribute{TEntity}">[ResourceFilter]</see>, as the generator completes it
/// (ADR-0287): its rule, reached from the type alone. The point check reads it; application code calls the class's
/// <c>Allows</c> and <c>Denies</c>.
/// </summary>
/// <typeparam name="TRecord">The record whose rows are authorized.</typeparam>
public interface ISqlResourceFilter<TRecord> {
    /// <summary>The declared rule.</summary>
    static abstract SqlResourceRule<TRecord> Rule { get; }
}
