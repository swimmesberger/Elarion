namespace Elarion.AspNetCore;

/// <summary>
/// Endpoint metadata: the endpoint is module code (ADR-0172). When the host enforces module boundaries, a request to it
/// runs as <see cref="Code"/>, so the SQL session takes on the module's database role for the whole request, as it does
/// for the module's handlers. The generated <c>MapElarionEndpoints</c> puts it on the routes a module maps through its
/// <c>MapEndpoints</c> hook; <c>MapElarion</c> applies it.
/// </summary>
/// <param name="code">A type of the module, its <c>[AppModule]</c> type.</param>
public sealed class ModuleCodeMetadata(Type code) {
    /// <summary>The type the endpoint runs as, as <see cref="Elarion.Abstractions.Modules.ModuleCode.Enter"/> takes it.</summary>
    public Type Code { get; } = code ?? throw new ArgumentNullException(nameof(code));
}
