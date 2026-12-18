using System.Collections.Frozen;

namespace Elarion.JsonRpc.Mcp;

/// <summary>
/// Frozen-dictionary-backed <see cref="IRpcMcpMetadataSource"/>. Instantiated by generated code
/// (<c>configuration.GetMcpMetadata()</c>) with the compile-time metadata table.
/// </summary>
public sealed class RpcMcpMetadataSource : IRpcMcpMetadataSource {
    private readonly FrozenDictionary<string, RpcMcpMethodMetadata> _byMethodName;

    /// <summary>Creates a metadata source over the given method metadata.</summary>
    /// <param name="methods">The full set of method metadata; exposed in order via <see cref="All"/>.</param>
    /// <param name="declarations">
    /// What the composition declares; generated code passes every module and operation. Without it the declarations are
    /// the given methods and their modules, which is all a host composed by hand describes.
    /// </param>
    public RpcMcpMetadataSource(IReadOnlyList<RpcMcpMethodMetadata> methods, ToolDeclarations? declarations = null) {
        ArgumentNullException.ThrowIfNull(methods);
        All = methods;
        Declarations = declarations ?? new ToolDeclarations {
            Modules = methods.Select(static m => m.Module).OfType<string>().Distinct(StringComparer.Ordinal).ToArray(),
            Operations = methods.Select(static m => new DeclaredOperation {
                Name = m.MethodName, Module = m.Module, Transports = m.Transports, Tags = m.Tags
            }).ToArray()
        };
        // OrdinalIgnoreCase mirrors JsonRpcDispatcher's method-name comparison so lookups stay consistent.
        _byMethodName = methods.ToFrozenDictionary(static m => m.MethodName, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public IReadOnlyList<RpcMcpMethodMetadata> All { get; }

    /// <inheritdoc />
    public ToolDeclarations Declarations { get; }

    /// <inheritdoc />
    public RpcMcpMethodMetadata? Get(string methodName) {
        return _byMethodName.TryGetValue(methodName, out var metadata) ? metadata : null;
    }
}
