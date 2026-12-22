using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// Finds the state types of a job's saved state (spec 0082): the <c>T</c> of each <c>IJobContext.SaveAsync&lt;T&gt;</c>
/// and <c>LoadAsync&lt;T&gt;</c> call, with the namespace of the type the call is written in, which decides its module.
/// The module's generated JSON metadata then describes the type (<see cref="JsonMetadataEmitter.Build"/>), as it does a
/// durable object's state, so a job needs no hand-written context for its state.
/// </summary>
/// <remarks>
/// A call is matched by its syntax first (a member call named <c>SaveAsync</c> or <c>LoadAsync</c>), and bound only then,
/// so an edit elsewhere binds nothing. A call whose <c>T</c> is or contains a type parameter is skipped: the build cannot
/// know the type, and <c>ELJOB014</c> reports the call (<see cref="JobEnqueueAnalyzer"/>).
/// </remarks>
internal static class JobStateDiscovery {
    /// <summary>A call that stores or reads a job's state.</summary>
    /// <param name="Namespace">The namespace of the type the call is written in.</param>
    /// <param name="TypeId">The state type, as a documentation comment reference id (<c>T:Sample.Cursor</c>).</param>
    public sealed record Use(string Namespace, string TypeId);

    /// <summary>Whether <paramref name="node"/> may be such a call, by its syntax alone.</summary>
    public static bool IsCandidate(SyntaxNode node) {
        if (node is not InvocationExpressionSyntax invocation)
            return false;

        var name = invocation.Expression switch {
            MemberAccessExpressionSyntax access => access.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            _ => null,
        };
        return name?.Identifier.ValueText is "SaveAsync" or "LoadAsync";
    }

    /// <summary>The use a candidate is, or <see langword="null"/> when it is another call or its type is open.</summary>
    public static Use? Read(GeneratorSyntaxContext context, CancellationToken ct) {
        var invocation = (InvocationExpressionSyntax)context.Node;
        if (context.SemanticModel.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method
            || JsonMetadataPlanner.JobStateType(method) is not { } state
            || JsonMetadataPlanner.IsOpen(state)
            || DocumentationCommentId.CreateReferenceId(state) is not { Length: > 0 } id)
            return null;

        for (var symbol = context.SemanticModel.GetEnclosingSymbol(invocation.SpanStart, ct);
             symbol is not null;
             symbol = symbol.ContainingSymbol)
            if (symbol is INamedTypeSymbol type)
                return new Use(JsonContextDiscovery.NamespaceOf(type), id);

        return null;
    }

    /// <summary>The state type of <paramref name="use"/> in <paramref name="compilation"/>, or <see langword="null"/>.</summary>
    public static ITypeSymbol? Resolve(Use use, Compilation compilation) {
        return DocumentationCommentId.GetFirstSymbolForReferenceId(use.TypeId, compilation) as ITypeSymbol;
    }
}
