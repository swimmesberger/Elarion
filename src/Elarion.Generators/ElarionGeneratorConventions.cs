using System;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// The conventions that <b>independent generator assemblies must agree on</b> to compose (ADR-0014). Because
/// Roslyn generators cannot observe each other's output, two generators that contribute to one feature
/// coordinate either through referenced-assembly metadata or by sharing this code. This file is
/// <c>&lt;Compile Include&gt;</c>-linked into every generator package, so the agreement is "call the same
/// function," never "copy the same string literal" — which removes the drift hazard between packages.
/// </summary>
internal static class ElarionGeneratorConventions {
    // --- Marker-attribute metadata names discovered across packages ---------------------------------------

    /// <summary><c>[AppModule]</c> — discovered by the manifest and bootstrapper generators.</summary>
    public const string AppModuleAttribute = "Elarion.Abstractions.Modules.AppModuleAttribute";

    /// <summary>
    /// <c>[assembly: ModulePart("Name")]</c> — every type of the assembly belongs to the named module (ADR-0140). Read
    /// from the current compilation by the module discovery, and from referenced assemblies' metadata.
    /// </summary>
    public const string ModulePartAttribute = "Elarion.Abstractions.Modules.ModulePartAttribute";

    /// <summary>The attribute an <c>[AppModule]</c> class declares its part for one database with (ADR-0209).</summary>
    public const string ModuleDatabasePartAttribute = "Elarion.Abstractions.Modules.ModuleDatabasePartAttribute";

    /// <summary>
    /// <c>[assembly: ModuleContracts("Name")]</c> — the assembly is the named module's contract (ADR-0140). A contract
    /// assembly bundles no generator, so the referencing assemblies read it from metadata.
    /// </summary>
    public const string ModuleContractsAttribute = "Elarion.Abstractions.Modules.ModuleContractsAttribute";

    /// <summary><c>[assembly: SwitchableModules(…)]</c> — the modules the host lets configuration switch off.</summary>
    public const string SwitchableModulesAttribute = "Elarion.Abstractions.Modules.SwitchableModulesAttribute";

    /// <summary><c>[assembly: OptInModules(…)]</c> — the opt-in modules the host composes (ADR-0317).</summary>
    public const string OptInModulesAttribute = "Elarion.Abstractions.Modules.OptInModulesAttribute";

    /// <summary><c>[ModuleContract]</c> — a module's published contract inside one assembly.</summary>
    public const string ModuleContractAttribute = "Elarion.Abstractions.Modules.ModuleContractAttribute";

    /// <summary>
    /// <c>[ModuleEndpoints("Name")]</c> — declared on a static class contributing endpoint hooks to a module from
    /// outside its assembly; read by the manifest generator (which publishes the contributor) <b>and</b> the
    /// bootstrapper generator (which calls the hooks inside the module's feature gate).
    /// </summary>
    public const string ModuleEndpointsAttribute = "Elarion.AspNetCore.ModuleEndpointsAttribute";

    /// <summary><c>[GenerateDbSets]</c> — required by the EF DbContext, Identity, and resource-grants generators.</summary>
    public const string GenerateDbSetsAttribute = "Elarion.EntityFrameworkCore.GenerateDbSetsAttribute";

    /// <summary>
    /// <c>[ResourceFilter&lt;TEntity&gt;]</c> — discovered by the EF resource-filter generator or, over a SQL record, the
    /// SQL generator (which emit the spec) <b>and</b> the manifest generator (which publishes the descriptor the host bootstrapper registers).
    /// </summary>
    public const string ResourceFilterAttribute =
        "Elarion.Abstractions.Authorization.ResourceFilterAttribute`1";

    /// <summary><c>[SqlRecord]</c>: a row type of the SQL tier.</summary>
    public const string SqlRecordAttribute = "Elarion.Sql.SqlRecordAttribute";

    /// <summary>
    /// Whether <paramref name="type"/> is a <c>[SqlRecord]</c>, which decides whose a <c>[ResourceFilter]</c> over it is
    /// (ADR-0287): the SQL generator completes it and the bootstrapper registers it as the record's point check; over any
    /// other type both are EF Core's.
    /// </summary>
    public static bool IsSqlRecord(ITypeSymbol type) {
        return type.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() == SqlRecordAttribute);
    }

    // --- Transport response types -------------------------------------------------------------------------

    /// <summary>
    /// The binary file response payload (<c>Result&lt;ElarionFile&gt;</c>), fully qualified. The HTTP emission
    /// switches to the file translation (<c>ToFileResult</c>, streamed) for exactly this type; the name-routed
    /// transports serialize it through its canonical base64 JSON envelope and need no special emission.
    /// </summary>
    public const string FileResponseTypeFqn = "global::Elarion.Abstractions.ElarionFile";

    /// <summary>
    /// The streamed file response payload (<c>Result&lt;ElarionStreamedFile&gt;</c>), fully qualified. Only HTTP can
    /// carry it: the HTTP emission switches to the streamed translation (<c>ToStreamedFileResult</c>), an
    /// <c>[Operation]</c> responding with it is on no transport that routes by name (ELRPC005 when its <c>Transports</c>
    /// names one), and a cached or idempotent handler (ELHTTP007) responding with it is an error.
    /// </summary>
    public const string StreamedFileResponseTypeFqn = "global::Elarion.Abstractions.ElarionStreamedFile";

    /// <summary>
    /// The generic prefix of the created-resource response envelope (<c>Result&lt;ElarionCreated&lt;T&gt;&gt;</c>),
    /// fully qualified. The HTTP emission switches to the created translation (<c>ToCreatedResult</c>,
    /// <c>201</c> + <c>Location</c>, body = inner value) for exactly this construction; the name-routed
    /// transports have no status code to express and serialize the envelope as a plain object.
    /// </summary>
    public const string CreatedResponseTypePrefix = "global::Elarion.Abstractions.ElarionCreated<";

    // --- EF model-configuration seam naming ---------------------------------------------------------------

    private const string GenerateElarionPrefix = "GenerateElarion";
    private const string AttributeSuffix = "Attribute";

    /// <summary>
    /// Whether an attribute (by short name, e.g. <c>"GenerateElarionTenantScopingAttribute"</c>) opts a context
    /// into a per-feature model-configuration seam. The EF DbContext generator emits one
    /// <c>partial void OnEntitiesConfigured_{Feature}(ModelBuilder)</c> per such attribute; the owning feature
    /// generator implements the seam derived from its own attribute by <see cref="ModelConfigurationSeamName"/>.
    /// </summary>
    public static bool IsModelConfigurationFeatureAttribute(string? attributeShortName) {
        return attributeShortName is not null
               && attributeShortName.StartsWith(GenerateElarionPrefix, StringComparison.Ordinal)
               && attributeShortName.EndsWith(AttributeSuffix, StringComparison.Ordinal)
               && attributeShortName.Length > AttributeSuffix.Length;
    }

    /// <summary>
    /// The model-configuration seam method name for a <c>[GenerateElarion{Feature}]</c> attribute, e.g.
    /// <c>GenerateElarionTenantScopingAttribute</c> → <c>OnEntitiesConfigured_GenerateElarionTenantScoping</c>.
    /// The DbContext generator (declaring the seam) and the feature generator (implementing it) both call this,
    /// so they cannot drift.
    /// </summary>
    public static string ModelConfigurationSeamName(string attributeShortName) {
        return "OnEntitiesConfigured_" + StripAttributeSuffix(attributeShortName);
    }

    private static string StripAttributeSuffix(string name) {
        return name.EndsWith(AttributeSuffix, StringComparison.Ordinal)
            ? name.Substring(0, name.Length - AttributeSuffix.Length)
            : name;
    }

    // --- [ResourceFilter] emitted-member contract ---------------------------------------------------------

    /// <summary>The <c>IQueryAuthorizer</c> service type a generated filter spec is registered as (open generic FQN).</summary>
    public const string QueryAuthorizerTypeFqn = "global::Elarion.EntityFrameworkCore.Authorization.IQueryAuthorizer";

    /// <summary>
    /// The static singleton a field-only filter spec exposes (registered <c>AddSingleton</c>). The resource-filter
    /// generator emits this member; the host bootstrapper registers against it.
    /// </summary>
    public const string ResourceFilterSpecificationMember = "Specification";

    /// <summary>The registration of the point check of a filter over a SQL record, a <c>TryAdd</c>.</summary>
    public const string AddSqlResourceFilterFqn =
        "global::Microsoft.Extensions.DependencyInjection.SqlResourceFilterServiceCollectionExtensions.AddElarionSqlResourceFilter";
}
