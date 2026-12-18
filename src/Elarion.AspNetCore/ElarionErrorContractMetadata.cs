using Elarion.Abstractions;

namespace Elarion.AspNetCore;

/// <summary>
/// Inert endpoint metadata that carries the error contract of the handler a route serves (ADR-0080): the codes it can
/// fail with, their kinds and their payload types. The generated <c>[HttpEndpoint]</c> mapping and the operation wire
/// attach it through <see cref="ElarionHttpResults.ProducesElarionErrors{TBuilder}(TBuilder, IReadOnlyList{ErrorContract})"/>.
/// It carries no behavior: <c>Elarion.AspNetCore.OpenApi</c> reads it to describe each error response by its codes
/// (ADR-0235), and a host without that package ignores it.
/// </summary>
public sealed class ElarionErrorContractMetadata {
    /// <summary>Creates the metadata for <paramref name="errors"/>.</summary>
    /// <param name="errors">The route's declared errors.</param>
    public ElarionErrorContractMetadata(IReadOnlyList<ErrorContract> errors) {
        ArgumentNullException.ThrowIfNull(errors);
        Errors = errors;
    }

    /// <summary>The route's declared errors.</summary>
    public IReadOnlyList<ErrorContract> Errors { get; }
}
