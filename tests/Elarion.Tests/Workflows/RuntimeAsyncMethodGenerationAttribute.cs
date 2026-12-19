// The compiler's switch between runtime async and its own state machine, per method (ADR-0092): recognised by name, and
// declared here because the runtime does not ship it. The trial of spec 0083 compiles one workflow each way.
// ReSharper disable once CheckNamespace
namespace System.Runtime.CompilerServices;

/// <summary>Compiles the method with runtime async (<see langword="true"/>) or with a state machine (<see langword="false"/>).</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Module,
    Inherited = false)]
internal sealed class RuntimeAsyncMethodGenerationAttribute(bool runtimeAsync) : Attribute {
    /// <summary>Whether the method is compiled with runtime async.</summary>
    public bool RuntimeAsync { get; } = runtimeAsync;
}
