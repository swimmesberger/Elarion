using Microsoft.CodeAnalysis.CSharp;

namespace Elarion.Generators;

/// <summary>
/// The one statement every generator writes a use of a capability with (ADR-0306): an <c>ElarionCapabilityUse</c> added to
/// <c>services</c>. The uses of a module go into its <c>RecordUses</c> method, which the composition entry calls for every
/// composed module, switched off or not; those outside every module go into the assembly's services.
/// </summary>
internal static class CapabilityUseEmission {
    /// <summary>The parameter of <c>RecordUses</c> that says whether configuration switches the module off.</summary>
    public const string SwitchedOffParameter = "isSwitchedOff";

    /// <summary>The expression for the module of a use outside every module.</summary>
    public const string HostModule = UseFqn + ".Host";

    private const string UseFqn = "global::Elarion.Abstractions.Hosting.ElarionCapabilityUse";
    private const string CapabilityFqn = "global::Elarion.Abstractions.Hosting.ElarionCapability";

    /// <summary>The use of <paramref name="capability"/> by a type of <paramref name="module"/>.</summary>
    /// <param name="capability">The member's name in <c>ElarionCapability</c>.</param>
    /// <param name="module">The module's name.</param>
    /// <param name="handler">The class name of the type that uses the capability.</param>
    /// <param name="isOptional">Whether the type works without a provider.</param>
    /// <param name="detail">What the type needs from the provider by name.</param>
    /// <param name="contract">The contract the type injects, as <c>typeof</c> takes it, unless it declares the capability.</param>
    /// <param name="switchedOff">The expression that says whether the module is switched off.</param>
    public static string OfModule(string capability, string module, string handler, bool isOptional = false,
        string? detail = null, string? contract = null, string switchedOff = SwitchedOffParameter) {
        return Statement(capability, Literal(module), handler, isOptional, detail, contract, $", IsModuleSwitchedOff = {switchedOff}");
    }

    /// <summary>The use of <paramref name="capability"/> by a type outside every module.</summary>
    public static string OfHost(string capability, string handler, bool isOptional, string? contract) {
        return Statement(capability, HostModule, handler, isOptional, null, contract, string.Empty);
    }

    /// <summary>The class name a use says, of a type known by its fully qualified name.</summary>
    public static string ClassNameOf(string typeFqn) {
        return typeFqn.Substring(typeFqn.LastIndexOfAny(['.', ':']) + 1);
    }

    private static string Statement(string capability, string module, string handler, bool isOptional, string? detail,
        string? contract, string switchedOff) {
        return "global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, "
               + $"new {UseFqn} {{ Capability = {CapabilityFqn}.{capability}, Module = {module}, Handler = {Literal(handler)}"
               + (isOptional ? ", IsOptional = true" : string.Empty)
               + (detail is null ? string.Empty : $", Detail = {Literal(detail)}")
               + (contract is null ? string.Empty : $", Contract = typeof({contract})")
               + switchedOff + " });";
    }

    private static string Literal(string value) {
        return SymbolDisplay.FormatLiteral(value, true);
    }
}
