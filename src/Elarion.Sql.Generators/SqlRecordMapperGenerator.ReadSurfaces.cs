using System.Collections.Immutable;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Sql.Generators;

/// <summary>
/// The drift check of a read of another module's read surface (ADR-0171). A module publishes relations with
/// <c>[ReadSurface]</c>; they carry no version suffix, so the owner changes a view in its migration, the readers adapt in
/// the same change, and the build must catch every reader the change breaks. The existing checks do that while the
/// schema snapshot is current: a record is checked against the view (<c>ELSQL021</c>–<c>ELSQL023</c>), a described
/// statement against its description (<c>ELSQL037</c>–<c>ELSQL039</c>). Where the check would otherwise switch off for a
/// read of another module's surface, it is an error instead of a warning: an undescribed statement (<c>ELSQL043</c>), a
/// record without a readable snapshot (<c>ELSQL044</c>). A project with no snapshot at all is told once that it cannot
/// check such reads (<c>ELSQL045</c>, a warning). A stale snapshot stays the warning <c>ELSQL027</c>: the snapshot is
/// written from the migrated scripts by <c>db snapshot</c>, which needs the build.
/// </summary>
/// <remarks>
/// <para>
/// A relation is on another module's surface when a module other than the reading type's publishes it. The publishers
/// are the <c>[ReadSurface]</c> attributes on the compilation's <c>[AppModule]</c> classes, the compilation's own
/// <c>[assembly: ReadSurface]</c> (owned by the module the assembly names), the read-surface entries of the referenced
/// manifests, and the <c>[assembly: ReadSurface]</c> of referenced contract assemblies. The reading type's module is the
/// module the compilation is a part or the contract of, else the <c>[AppModule]</c> of the compilation whose namespace
/// contains the type (ADR-0140's rule, longest namespace first). A type in no module reads every surface as another
/// module's.
/// </para>
/// <para>
/// <c>db snapshot</c> describes the statements of the build it runs on, so the errors would block the very build that
/// clears them (a new statement over another module's view, the first snapshot of a project with a record from the
/// schema). That build sets <c>ElarionSqlSnapshotBuild=true</c>
/// (<c>dotnet run -p:ElarionSqlSnapshotBuild=true -- db snapshot</c>), and the reads fall back to the warnings
/// <c>ELSQL041</c> and <c>ELSQL030</c>.
/// </para>
/// </remarks>
public sealed partial class SqlRecordMapperGenerator {
    private const string ReadSurfaceAttributeName = "Elarion.Abstractions.Modules.ReadSurfaceAttribute";
    private const string ReadSurfaceManifestKey = "Elarion.Manifest.ReadSurface.v1";
    private const string SnapshotBuildProperty = "build_property.ElarionSqlSnapshotBuild";

    private static readonly DiagnosticDescriptor SurfaceStatementNotChecked = new(
        "ELSQL043",
        "A statement reads another module's read surface and the schema snapshot does not describe it",
        "The statement reads '{0}' on the read surface of module '{1}', and {2}, so a change of the surface would not "
        + "fail this build; describe it with 'dotnet run -p:ElarionSqlSnapshotBuild=true -- db snapshot'",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true,
        "A read surface has no version suffix: its owner changes a view in a migration and the build must catch every "
        + "reader the change breaks. A statement that reads another module's surface is therefore an error when a "
        + "current or unreadable schema snapshot does not describe it, where any other statement is the warning "
        + "ELSQL041. A stale snapshot stays the warning ELSQL027, because 'db snapshot' writes it from the migrated "
        + "scripts and needs the build; the build 'db snapshot' runs on sets ElarionSqlSnapshotBuild=true and gets "
        + "ELSQL041 instead.");

    private static readonly DiagnosticDescriptor SurfaceRecordNotChecked = new(
        "ELSQL044",
        "A record maps another module's read surface and has no readable schema snapshot",
        "[SqlRecord] type '{0}' maps '{1}' on the read surface of module '{2}', and {3}, so a change of the surface would "
        + "not fail this build",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true,
        "A read surface has no version suffix: its owner changes a view in a migration and the build must catch every "
        + "reader the change breaks. A record over another module's surface is therefore an error when the project's "
        + "schema snapshot cannot be read, or when the record is from the schema and the project has none, where any "
        + "other record is the warning ELSQL028 or ELSQL030. A stale snapshot stays a warning (ELSQL027, ELSQL030), "
        + "because 'db snapshot' writes it from the migrated scripts and needs the build; the build 'db snapshot' runs "
        + "on sets ElarionSqlSnapshotBuild=true and gets the warnings instead.");

    private static readonly DiagnosticDescriptor SurfaceReadsWithoutSnapshot = new(
        "ELSQL045",
        "The project reads another module's read surface without a schema snapshot",
        "This project reads {0} on the read surface of another module and has no schema snapshot "
        + "(elarion-sql-schema.json), so the build cannot check those reads; point ElarionSqlSchemaSnapshot at the "
        + "application's snapshot",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true,
        "A project without a schema snapshot checks no record and no statement. A packaged module that reads another "
        + "module's surface points ElarionSqlSchemaSnapshot at the snapshot of the application that composes both, so "
        + "that its build fails when the owner changes the surface. It stays a warning under TreatWarningsAsErrors: the "
        + "first snapshot of an application needs the build.");

    /// <summary>A published relation and the module that publishes it.</summary>
    private sealed record SurfaceRelation(string Relation, string Owner);

    /// <summary>An <c>[AppModule]</c> of the compilation, for the module a reading type belongs to.</summary>
    private sealed record ModuleScope(string Name, string Namespace);

    /// <summary>
    /// What the build knows about read surfaces: the published relations, the compilation's modules, the module the
    /// assembly is a part or the contract of, and whether a read the check cannot see is an error.
    /// </summary>
    private sealed record ReadSurfaceInput(
        EquatableArray<SurfaceRelation> Relations,
        EquatableArray<ModuleScope> Modules,
        string? AssemblyModule,
        bool Strict) {
        /// <summary>
        /// The module whose surface <paramref name="relation"/> is on, when that is not the module of a type in
        /// <paramref name="readerNamespace"/>; else <see langword="null"/>.
        /// </summary>
        public SurfaceRelation? ForeignSurface(string readerNamespace, string? relation) {
            if (relation is null || Relations.Count == 0) return null;

            var surface = Relations.FirstOrDefault(r => r.Relation == relation);
            if (surface is null) return null;

            return surface.Owner == ModuleOf(readerNamespace) ? null : surface;
        }

        /// <summary>The first relation of <paramref name="text"/> on another module's surface, or <see langword="null"/>.</summary>
        public SurfaceRelation? ForeignSurfaceIn(string readerNamespace, string text) {
            if (Relations.Count == 0) return null;

            foreach (var use in SqlRelationScanner.Scan(text))
                if (ForeignSurface(readerNamespace, use.Relation) is { } surface)
                    return surface;

            return null;
        }

        private string? ModuleOf(string ns) {
            if (AssemblyModule is not null) return AssemblyModule;

            ModuleScope? best = null;
            foreach (var module in Modules)
                if ((module.Namespace.Length == 0 || ns == module.Namespace
                                                  || ns.StartsWith(module.Namespace + ".", StringComparison.Ordinal))
                    && (best is null || module.Namespace.Length > best.Namespace.Length))
                    best = module;

            return best?.Name;
        }
    }

    /// <summary>The surfaces this compilation, its references and its contract references publish.</summary>
    private static IncrementalValueProvider<ReadSurfaceInput> CollectReadSurfaces(IncrementalGeneratorInitializationContext context) {
        var classSurfaces = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ReadSurfaceAttributeName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => ReadClassSurface(ctx))
            .Collect()
            .Select(static (all, _) => all.SelectMany(static entries => entries).ToImmutableArray().ToEquatableArray());

        var modules = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ElarionGeneratorConventions.AppModuleAttribute,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => ReadModuleScope(ctx))
            .Where(static module => module is not null)
            .Collect()
            .Select(static (all, _) => all.Select(static module => module!).Distinct()
                .OrderBy(static module => module.Name, StringComparer.Ordinal)
                .ThenBy(static module => module.Namespace, StringComparer.Ordinal).ToImmutableArray().ToEquatableArray());

        // The manifests of referenced implementation assemblies, cached per reference.
        var manifests = context.MetadataReferencesProvider
            .Select(static (reference, ct) => ReadManifestSurfaces(reference, ct))
            .Collect()
            .Select(static (all, _) => all.SelectMany(static entries => entries).ToImmutableArray().ToEquatableArray());

        // A contract assembly runs no generator, so its [assembly: ReadSurface] is read off its attributes; the current
        // assembly's own, and the module it names, the same way. A cheap probe projected to an equatable value.
        var assembly = context.CompilationProvider
            .Select(static (compilation, ct) => ReadAssemblySurfaces(compilation, ct));

        var strict = context.AnalyzerConfigOptionsProvider
            .Select(static (options, _) => !(options.GlobalOptions.TryGetValue(SnapshotBuildProperty, out var value)
                                             && string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase)));

        return classSurfaces.Combine(manifests).Combine(assembly).Combine(modules).Combine(strict)
            .Select(static (pair, _) => {
                var ((((own, referenced), (assemblyModule, assemblySurfaces)), scopes), strict) = pair;
                var relations = new List<SurfaceRelation>();
                foreach (var surface in own.Concat(assemblySurfaces).Concat(referenced))
                    if (!relations.Any(r => r.Relation == surface.Relation))
                        relations.Add(surface);

                return new ReadSurfaceInput(
                    relations.OrderBy(static r => r.Relation, StringComparer.Ordinal).ToImmutableArray().ToEquatableArray(),
                    scopes, assemblyModule, strict);
            })
            .WithTrackingName("SqlReadSurfaces");
    }

    private static EquatableArray<SurfaceRelation> ReadClassSurface(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ModuleNameOf(type) is not { } module)
            return EquatableArray<SurfaceRelation>.Empty;

        return Relations(ctx.Attributes, module);
    }

    private static ModuleScope? ReadModuleScope(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ModuleNameOf(type) is not { } module) return null;

        return new ModuleScope(module,
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : "");
    }

    private static string? ModuleNameOf(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == ElarionGeneratorConventions.AppModuleAttribute
                && attribute.ConstructorArguments.Length > 0
                && attribute.ConstructorArguments[0].Value is string { Length: > 0 } name)
                return name;

        return null;
    }

    private static EquatableArray<SurfaceRelation> Relations(IEnumerable<AttributeData> attributes, string module) {
        var relations = new List<SurfaceRelation>();
        foreach (var attribute in attributes)
        foreach (var argument in attribute.ConstructorArguments) {
            var values = argument.Kind == TypedConstantKind.Array ? argument.Values : ImmutableArray.Create(argument);
            foreach (var value in values)
                if (value.Value is string entry && SqlRelationScanner.ParseRelation(entry) is { } relation)
                    relations.Add(new SurfaceRelation(relation, module));
        }

        return relations.ToImmutableArray().ToEquatableArray();
    }

    private static EquatableArray<SurfaceRelation> ReadManifestSurfaces(MetadataReference reference, CancellationToken ct) {
        List<SurfaceRelation>? relations = null;
        foreach (var (key, value) in AssemblyMetadataReader.ReadRawEntries(reference, ct))
            if (key == ReadSurfaceManifestKey && DecodeSurface(value) is { } surface)
                (relations ??= []).Add(surface);

        return relations is null ? EquatableArray<SurfaceRelation>.Empty : relations.ToImmutableArray().ToEquatableArray();
    }

    /// <summary>A manifest entry <c>Module|schema.name</c> in the manifest codec: each field <c>length:text</c>.</summary>
    private static SurfaceRelation? DecodeSurface(string value) {
        var fields = new List<string>();
        var index = 0;
        while (index < value.Length && fields.Count < 3) {
            var colon = value.IndexOf(':', index);
            if (colon <= index || !int.TryParse(value.Substring(index, colon - index), out var length)
                               || length < 0 || colon + 1 + length > value.Length)
                return null;

            fields.Add(value.Substring(colon + 1, length));
            index = colon + 1 + length;
        }

        return fields.Count == 2 && index == value.Length && fields[0].Length > 0
               && SqlRelationScanner.ParseRelation(fields[1]) is { } relation
            ? new SurfaceRelation(relation, fields[0])
            : null;
    }

    private static (string? AssemblyModule, EquatableArray<SurfaceRelation> Surfaces) ReadAssemblySurfaces(
        Compilation compilation, CancellationToken ct) {
        var own = AssemblyModuleOf(compilation.Assembly);
        var surfaces = new List<SurfaceRelation>();
        if (own is not null) surfaces.AddRange(Relations(SurfaceAttributes(compilation.Assembly), own.Value.Name));

        foreach (var referenced in compilation.SourceModule.ReferencedAssemblySymbols) {
            ct.ThrowIfCancellationRequested();
            if (AssemblyModuleOf(referenced) is { IsContracts: true } contracts)
                surfaces.AddRange(Relations(SurfaceAttributes(referenced), contracts.Name));
        }

        return (own?.Name, surfaces.Distinct().OrderBy(static s => s.Relation, StringComparer.Ordinal)
            .ToImmutableArray().ToEquatableArray());

        static IEnumerable<AttributeData> SurfaceAttributes(IAssemblySymbol assembly) {
            return assembly.GetAttributes().Where(static a => a.AttributeClass?.ToDisplayString() == ReadSurfaceAttributeName);
        }
    }

    /// <summary>The module an assembly names with <c>[assembly: ModulePart]</c> (first) or <c>[assembly: ModuleContracts]</c>.</summary>
    private static (string Name, bool IsContracts)? AssemblyModuleOf(IAssemblySymbol assembly) {
        (string, bool)? contracts = null;
        foreach (var attribute in assembly.GetAttributes()) {
            if (attribute.ConstructorArguments.Length != 1
                || attribute.ConstructorArguments[0].Kind == TypedConstantKind.Array
                || attribute.ConstructorArguments[0].Value is not string { Length: > 0 } name)
                continue;

            switch (attribute.AttributeClass?.ToDisplayString()) {
                case ElarionGeneratorConventions.ModulePartAttribute:
                    return (name, false);
                case ElarionGeneratorConventions.ModuleContractsAttribute:
                    contracts ??= (name, true);
                    break;
            }
        }

        return contracts;
    }

    /// <summary>
    /// One warning for a project without a schema snapshot that reads another module's surface (ELSQL045): the
    /// relations its records and statements read, a record from the schema left out, which ELSQL044 reports.
    /// </summary>
    private static void ReportSurfaceReadsWithoutSnapshot(SourceProductionContext context, EquatableArray<string> relations,
        bool snapshotPresent) {
        if (snapshotPresent || relations.Count == 0) return;

        var named = string.Join(", ", relations.Take(3).Select(static relation => "'" + relation + "'"))
                    + (relations.Count > 3 ? " and " + (relations.Count - 3) + " more" : "");
        context.ReportDiagnostic(DiagnosticInfo.Create(SurfaceReadsWithoutSnapshot, (Location?)null, named).ToDiagnostic());
    }
}
