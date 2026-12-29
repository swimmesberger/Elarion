using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Shared emission contract for the per-module <c>ConfigureDefaultServices</c> aggregation.
/// <para>
/// <see cref="ModuleDefaultServicesGenerator"/> emits, per <c>[AppModule]</c>, a sibling
/// <c>{ModuleType}ElarionModuleServices</c> partial class declaring the aggregating method and a
/// <c>static partial void</c> hook per category. Each category generator (handlers, services, validators,
/// node timers, event consumers) contributes a filler partial that implements its hook. Unimplemented
/// hooks elide to no-ops, so a module without a given category costs nothing and the host call always compiles.
/// </para>
/// <para>
/// The sibling class lives in the module type's namespace and is named by appending <see cref="ClassSuffix"/>
/// to the module's simple type name, so its fully-qualified name is exactly the module's
/// <c>TypeFqn + ClassSuffix</c>. The host bootstrapper relies on that to call <c>ConfigureDefaultServices</c>
/// without any additional manifest metadata.
/// </para>
/// </summary>
internal static class ModuleDefaultsEmitter {
    public const string ClassSuffix = "ElarionModuleServices";

    public const string AddHandlersMethod = "AddHandlers";
    public const string AddStreamHandlersMethod = "AddStreamHandlers";
    public const string AddServicesMethod = "AddServices";
    public const string AddVariantServicesMethod = "AddVariantServices";
    public const string AddValidatorsMethod = "AddValidators";
    public const string AddEventConsumersMethod = "AddEventConsumers";
    public const string AddAuthorizationPoliciesMethod = "AddAuthorizationPolicies";
    public const string AddPermissionsMethod = "AddPermissions";
    public const string AddModuleApiMethod = "AddModuleApi";
    public const string AddActorsMethod = "AddActors";
    public const string AddClientEventsMethod = "AddClientEvents";
    public const string AddFeatureFlagsMethod = "AddFeatureFlags";
    public const string AddJsonTypeInfoResolverMethod = "AddJsonTypeInfoResolver";
    public const string AddClientConstantsMethod = "AddClientConstants";
    public const string AddSettingDefinitionsMethod = "AddSettingDefinitions";
    public const string AddPortsMethod = "AddPorts";
    public const string AddNodeTimersMethod = "AddNodeTimers";
    public const string AddWorkflowsMethod = "AddWorkflows";
    public const string AddDurableObjectsMethod = "AddDurableObjects";
    public const string AddJournalsMethod = "AddJournals";
    public const string AddDeviceKindsMethod = "AddDeviceKinds";
    public const string AddClientCallsMethod = "AddClientCalls";
    public const string AddOutsideConsumersMethod = "AddOutsideConsumers";
    public const string AddClientCommandsMethod = "AddClientCommands";
    public const string AddWebhookEventsMethod = "AddWebhookEvents";
    public const string AddWebhookReceiversMethod = "AddWebhookReceivers";

    /// <summary>The method that records what the module uses, which the host calls whether the module is on or off.</summary>
    public const string RecordUsesMethod = "RecordUses";

    public const string RecordHandlerUsesMethod = "RecordHandlerUses";
    public const string RecordStreamHandlerUsesMethod = "RecordStreamHandlerUses";
    public const string RecordOutsideConsumerUsesMethod = "RecordOutsideConsumerUses";
    public const string RecordWorkflowUsesMethod = "RecordWorkflowUses";
    public const string RecordDurableObjectUsesMethod = "RecordDurableObjectUses";
    public const string RecordClientCommandUsesMethod = "RecordClientCommandUses";
    public const string RecordSettingUsesMethod = "RecordSettingUses";
    public const string RecordContractUsesMethod = "RecordContractUses";
    public const string RecordEventConsumerUsesMethod = "RecordEventConsumerUses";
    public const string RecordActorUsesMethod = "RecordActorUses";
    public const string RecordWebhookReceiverUsesMethod = "RecordWebhookReceiverUses";

    public const string ServiceCollectionFqn =
        "global::Microsoft.Extensions.DependencyInjection.IServiceCollection";

    /// <summary>
    /// The hook methods, in deterministic registration order. New hooks are appended so the call order of the
    /// existing ones — and therefore the emitted text of every module that already had them — never shifts.
    /// </summary>
    public static readonly string[] PartialMethods = [
        AddHandlersMethod,
        AddStreamHandlersMethod,
        AddServicesMethod,
        AddVariantServicesMethod,
        AddValidatorsMethod,
        AddEventConsumersMethod,
        AddAuthorizationPoliciesMethod,
        AddPermissionsMethod,
        AddModuleApiMethod,
        AddActorsMethod,
        AddClientEventsMethod,
        AddFeatureFlagsMethod,
        AddJsonTypeInfoResolverMethod,
        AddClientConstantsMethod,
        AddSettingDefinitionsMethod,
        AddPortsMethod,
        AddNodeTimersMethod,
        AddWorkflowsMethod,
        AddDurableObjectsMethod,
        AddJournalsMethod,
        AddDeviceKindsMethod,
        AddClientCallsMethod,
        AddOutsideConsumersMethod,
        AddClientCommandsMethod,
        AddWebhookEventsMethod,
        AddWebhookReceiversMethod
    ];

    /// <summary>
    /// The hooks of <see cref="RecordUsesMethod"/> (ADR-0306), in deterministic order. They are apart from the registrations
    /// above, because a module that is switched off registers nothing and still uses what it uses.
    /// </summary>
    public static readonly string[] UseMethods = [
        RecordHandlerUsesMethod,
        RecordStreamHandlerUsesMethod,
        RecordOutsideConsumerUsesMethod,
        RecordWorkflowUsesMethod,
        RecordDurableObjectUsesMethod,
        RecordClientCommandUsesMethod,
        RecordSettingUsesMethod,
        RecordContractUsesMethod,
        RecordEventConsumerUsesMethod,
        RecordActorUsesMethod,
        RecordWebhookReceiverUsesMethod
    ];

    public static string SiblingClassName(string moduleTypeName) {
        return moduleTypeName + ClassSuffix;
    }

    /// <summary>
    /// Builds a unique, deterministic generator hint name for a contribution to the sibling class,
    /// disambiguated by the module's namespace so two like-named modules in different namespaces never collide.
    /// </summary>
    public static string HintName(string moduleNamespace, string moduleTypeName, string suffix) {
        var baseName = moduleNamespace.Length > 0
            ? moduleNamespace + "." + SiblingClassName(moduleTypeName)
            : SiblingClassName(moduleTypeName);
        return Sanitize(baseName) + "." + suffix + ".g.cs";
    }

    /// <summary>
    /// Emits a filler partial that implements a single declared hook with <paramref name="body"/>.
    /// </summary>
    public static void EmitFiller(
        SourceProductionContext spc,
        string moduleNamespace,
        string moduleTypeName,
        string methodName,
        string suffix,
        string body) {
        Emit(spc, moduleNamespace, moduleTypeName, $"{methodName}({ServiceCollectionFqn} services)", suffix, body);
    }

    /// <summary>
    /// Emits a filler partial that implements a hook of <see cref="RecordUsesMethod"/> with <paramref name="uses"/>, the
    /// statements of <see cref="CapabilityUseEmission.OfModule"/>.
    /// </summary>
    public static void EmitUses(
        SourceProductionContext spc,
        string moduleNamespace,
        string moduleTypeName,
        string methodName,
        string suffix,
        IEnumerable<string> uses) {
        Emit(spc, moduleNamespace, moduleTypeName,
            $"{methodName}({ServiceCollectionFqn} services, bool {CapabilityUseEmission.SwitchedOffParameter})", suffix,
            string.Join("\n        ", uses));
    }

    private static void Emit(
        SourceProductionContext spc,
        string moduleNamespace,
        string moduleTypeName,
        string signature,
        string suffix,
        string body) {
        var className = SiblingClassName(moduleTypeName);
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators (ConfigureDefaultServices contribution)");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        if (moduleNamespace.Length > 0) {
            sb.AppendLine($"namespace {moduleNamespace};");
            sb.AppendLine();
        }

        sb.AppendLine($"public static partial class {className}");
        sb.AppendLine("{");
        sb.AppendLine($"    static partial void {signature}");
        sb.AppendLine("    {");
        sb.AppendLine($"        {body}");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        spc.AddSource(HintName(moduleNamespace, moduleTypeName, suffix), SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static string Sanitize(string value) {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        return sb.ToString();
    }
}
