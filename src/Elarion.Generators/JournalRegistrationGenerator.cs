using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Registers the types with <c>[Journal]</c> and their entries with <c>[JournalEntry]</c> (ADR-0275, spec 0113, FR-001,
/// FR-003, FR-004): per journal a <c>JournalDescriptor</c> with the key of an entry and how each entry type is written and
/// read, as content of the journal's module. Its consumers are handlers, and <see cref="HandlerRegistrationGenerator"/>'s.
/// </summary>
/// <remarks>
/// A journal the build cannot store is <c>ELJRN001</c>, an entry type it cannot store <c>ELJRN002</c>. A type that derives
/// from a journal and has no <c>[JournalEntry]</c> is <see cref="JournalEntryAnalyzer"/>'s.
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class JournalRegistrationGenerator : IIncrementalGenerator {
    internal const string JournalAttributeMetadataName = "Elarion.Abstractions.Journals.JournalAttribute";
    internal const string EntryAttributeMetadataName = "Elarion.Abstractions.Journals.JournalEntryAttribute";
    private const string IntegrationEventMetadataName = "Elarion.Abstractions.Messaging.IIntegrationEvent";
    private const string Abstractions = "global::Elarion.Abstractions.Journals";
    private const int DefaultKeepDays = 7; // JournalAttribute.DefaultKeepDays

    internal static readonly DiagnosticDescriptor InvalidJournal = new(
        "ELJRN001",
        "[Journal] cannot be used",
        "The journal '{0}' cannot be used: {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor InvalidEntry = new(
        "ELJRN002",
        "A type cannot be an entry of a journal",
        "'{0}' cannot be an entry of a journal: {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private sealed record JournalInfo(string Name, int KeepDays, string TypeFqn, string Namespace, string? KeyExpression, bool IsEntry,
        LocationInfo Location);

    private sealed record EntryInfo(string Name, EquatableArray<string> Aliases, string TypeFqn, string JournalFqn, LocationInfo Location);

    private sealed record JournalResult(JournalInfo? Journal, DiagnosticInfo? Problem);

    // Neither for an integration event without a journal of its own: its attribute only names it, for the durable bus.
    private sealed record EntryResult(EntryInfo? Entry, DiagnosticInfo? Problem);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var journals = context.SyntaxProvider
            .ForAttributeWithMetadataName(JournalAttributeMetadataName, static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => ReadJournal(ctx))
            .Collect().WithTrackingName("Journals");
        var entries = context.SyntaxProvider
            .ForAttributeWithMetadataName(EntryAttributeMetadataName, static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => ReadEntry(ctx))
            .Collect().WithTrackingName("JournalEntries");
        var combined = journals.Combine(entries).Combine(ModuleProviders.CollectModules(context)).Combine(ModuleProviders.GenerationEnabled(context))
            .WithTrackingName("JournalsCombined");
        context.RegisterSourceOutput(combined, static (spc, source) => {
            var (((journals, entries), modules), enabled) = source;
            if (enabled) Emit(spc, journals, entries, modules);
        });
    }

    /// <summary>The journal <paramref name="type"/> is, or the nearest one it derives from.</summary>
    internal static INamedTypeSymbol? JournalOf(ITypeSymbol type) {
        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
            if (AttributeOf(current, JournalAttributeMetadataName) is not null) return current;

        return null;
    }

    internal static AttributeData? AttributeOf(ITypeSymbol type, string metadataName) {
        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == metadataName) return attribute;

        return null;
    }

    internal static string? NameOf(AttributeData attribute) {
        return attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
    }

    /// <summary>The member that <c>[Journal(Key = …)]</c> of <paramref name="journal"/> names, or <see langword="null"/>.</summary>
    internal static string? KeyOf(INamedTypeSymbol journal) {
        foreach (var named in AttributeOf(journal, JournalAttributeMetadataName)?.NamedArguments ?? [])
            if (named.Key == "Key") return named.Value.Value as string;

        return null;
    }

    internal static ImmutableArray<string> AliasesOf(AttributeData attribute) {
        foreach (var named in attribute.NamedArguments)
            if (named is { Key: "Aliases", Value.Kind: TypedConstantKind.Array })
                return named.Value.Values.Select(static alias => alias.Value as string ?? "").ToImmutableArray();

        return ImmutableArray<string>.Empty;
    }

    private static JournalResult ReadJournal(GeneratorAttributeSyntaxContext ctx) {
        var type = (INamedTypeSymbol)ctx.TargetSymbol;
        var location = ((TypeDeclarationSyntax)ctx.TargetNode).Identifier.GetLocation();
        var attribute = ctx.Attributes[0];
        var name = NameOf(attribute);
        var keepDays = DefaultKeepDays;
        string? keyMember = null, key = null;
        foreach (var named in attribute.NamedArguments)
            switch (named.Key) {
                case "KeepDays" when named.Value.Value is int days:
                    keepDays = days;
                    break;
                case "Key":
                    keyMember = named.Value.Value as string;
                    break;
            }

        var problem = HandlerRegistrationGenerator.JobNameProblem(name) is { } bad ? $"the name '{name}' cannot be used: {bad}" : TypeProblem(type);
        if (problem is null && keepDays < 1) problem = "KeepDays is not above zero";
        if (problem is null && type.BaseType is { } parent && JournalOf(parent) is { } other)
            problem = $"it derives from the journal '{Short(other)}', and an entry belongs to one journal; mark it with [JournalEntry(\"name\")] instead";
        if (problem is null && AttributeOf(type, HandlerRegistrationGenerator.QueueAttributeMetadataName) is not null)
            problem = "it is the message of a queue too; give each a type of its own";
        if (problem is null && keyMember is not null) {
            key = HandlerRegistrationGenerator.MemberKeyExpression(type, keyMember);
            if (key is null)
                problem = $"'{keyMember}' is no readable member of a type a key can have; a key is a non-nullable string, Guid, integral type or "
                          + "enum, named with nameof (a key of several values is a computed property)";
        }

        return problem is null
            ? new JournalResult(new JournalInfo(name!, keepDays, Full(type), NamespaceOf(type), key,
                !type.IsAbstract && AttributeOf(type, EntryAttributeMetadataName) is null, LocationInfo.From(location)), null)
            : new JournalResult(null, DiagnosticInfo.Create(InvalidJournal, location, Short(type), problem));
    }

    private static EntryResult ReadEntry(GeneratorAttributeSyntaxContext ctx) {
        var type = (INamedTypeSymbol)ctx.TargetSymbol;
        var location = ((TypeDeclarationSyntax)ctx.TargetNode).Identifier.GetLocation();
        var name = NameOf(ctx.Attributes[0]);
        var aliases = AliasesOf(ctx.Attributes[0]);
        var journal = JournalOf(type);
        var problem = TypeProblem(type);
        foreach (var one in aliases.Insert(0, name ?? ""))
            if (HandlerRegistrationGenerator.JobNameProblem(one) is { } bad) problem ??= $"the name '{one}' cannot be used: {bad}";
        if (journal is null) {
            if (!type.AllInterfaces.Any(static @interface => @interface.ToDisplayString() == IntegrationEventMetadataName))
                problem ??= "it derives from no type with [Journal], and is no IIntegrationEvent";
            else if (problem is null && !type.IsAbstract) return new EntryResult(null, null);
        }
        else if (!SymbolEqualityComparer.Default.Equals(journal.ContainingAssembly, type.ContainingAssembly))
            problem ??= $"its journal '{Short(journal)}' is of another assembly, and a journal's entries are declared beside it, so everyone who reads "
                        + "the journal knows them";
        if (type.IsAbstract) problem ??= "it is abstract; mark the types that derive from it";
        return problem is null
            ? new EntryResult(new EntryInfo(name!, aliases, Full(type), Full(journal!), LocationInfo.From(location)), null)
            : new EntryResult(null, DiagnosticInfo.Create(InvalidEntry, location, Short(type), problem));
    }

    private static string? TypeProblem(INamedTypeSymbol type) {
        for (var current = type; current is not null; current = current.ContainingType) {
            if (current.TypeParameters.Length > 0) return "it is generic, and its entries are stored under one name";
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                return "the generated registration cannot see it; make it internal or public";
        }

        return null;
    }

    private static void Emit(SourceProductionContext spc, ImmutableArray<JournalResult> journals, ImmutableArray<EntryResult> entries,
        IReadOnlyList<ModuleScanner.Module> modules) {
        foreach (var problem in journals.Select(static result => result.Problem).Concat(entries.Select(static result => result.Problem)))
            if (problem is not null) spc.ReportDiagnostic(problem.ToDiagnostic());

        // Two of one name would share their entries, so the second one is refused.
        var names = new Dictionary<string, JournalInfo>(StringComparer.Ordinal);
        var byModule = new Dictionary<ModuleScanner.Module, List<string>>();
        foreach (var journal in journals.Select(static result => result.Journal).OfType<JournalInfo>()
                     .OrderBy(static journal => journal.TypeFqn, StringComparer.Ordinal)) {
            if (names.TryGetValue(journal.Name, out var other)) {
                Refuse(journal, $"its name '{journal.Name}' is also the name of '{Display(other.TypeFqn)}'; give each journal its own");
                continue;
            }

            names.Add(journal.Name, journal);
            if (ModuleScanner.FindBest(journal.Namespace, modules) is not { } module) {
                Refuse(journal, "its namespace is under no [AppModule]; a journal is registered with its module, so move it into a module's namespace");
                continue;
            }

            if (!byModule.TryGetValue(module, out var list)) byModule[module] = list = [];
            list.Add(Descriptor(journal, EntriesOf(spc, journal, entries)));
        }

        foreach (var pair in byModule.OrderBy(static pair => pair.Key.Name, StringComparer.Ordinal)) {
            var module = pair.Key;
            var className = $"{module.Name}JournalExtensions";
            var methodName = $"Add{module.Name}Journals";
            spc.AddSource($"{className}.g.cs", SourceText.From(Registration(module, className, methodName, pair.Value), Encoding.UTF8));
            var prefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(spc, module.Namespace, module.TypeName, ModuleDefaultsEmitter.AddJournalsMethod, "Journals",
                $"{prefix}{className}.{methodName}(services);");
        }

        void Refuse(JournalInfo journal, string problem) {
            spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidJournal, journal.Location, Display(journal.TypeFqn), problem).ToDiagnostic());
        }
    }

    // The entry types of a journal by name; one whose name another one has is refused.
    private static List<EntryInfo> EntriesOf(SourceProductionContext spc, JournalInfo journal, ImmutableArray<EntryResult> entries) {
        var own = entries.Select(static result => result.Entry).OfType<EntryInfo>().Where(entry => entry.JournalFqn == journal.TypeFqn).ToList();
        if (journal.IsEntry) own.Add(new EntryInfo(journal.Name, ImmutableArray<string>.Empty, journal.TypeFqn, journal.TypeFqn, journal.Location));
        var owners = new Dictionary<string, EntryInfo>(StringComparer.Ordinal);
        var kept = new List<EntryInfo>();
        foreach (var entry in own.OrderBy(static entry => entry.TypeFqn, StringComparer.Ordinal)) {
            var taken = false;
            foreach (var name in entry.Aliases.AsImmutableArray.Insert(0, entry.Name).Distinct())
                if (owners.TryGetValue(name, out var other)) {
                    taken = true;
                    spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidEntry, entry.Location, Display(entry.TypeFqn),
                        $"the journal '{journal.Name}' stores '{Display(other.TypeFqn)}' under '{name}' too; give each type names of its own").ToDiagnostic());
                }
                else owners.Add(name, entry);

            if (!taken) kept.Add(entry);
        }

        return [.. kept.OrderBy(static entry => entry.Name, StringComparer.Ordinal)];
    }

    private static string Registration(ModuleScanner.Module module, string className, string methodName, List<string> descriptors) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.JournalRegistrationGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine();
        if (module.Namespace.Length > 0) {
            sb.AppendLine($"namespace {module.Namespace};");
            sb.AppendLine();
        }

        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine($"    public static {ModuleDefaultsEmitter.ServiceCollectionFqn} {methodName}(this {ModuleDefaultsEmitter.ServiceCollectionFqn} services)");
        sb.AppendLine("    {");
        foreach (var descriptor in descriptors) sb.Append(descriptor);
        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string Descriptor(JournalInfo journal, List<EntryInfo> entries) {
        const string json = "global::System.Text.Json";
        var sb = new StringBuilder();
        sb.AppendLine($"        services.AddSingleton(new {Abstractions}.JournalDescriptor");
        sb.AppendLine("        {");
        sb.AppendLine($"            Name = {SourceLiterals.String(journal.Name)},");
        sb.AppendLine($"            KeepDays = {journal.KeepDays.ToString(CultureInfo.InvariantCulture)},");
        sb.AppendLine($"            JournalType = typeof({journal.TypeFqn}),");
        if (journal.KeyExpression is not null) {
            sb.AppendLine("            KeyOf = static entry =>");
            sb.AppendLine("            {");
            sb.AppendLine($"                var request = ({journal.TypeFqn})entry;");
            sb.AppendLine($"                return {journal.KeyExpression};");
            sb.AppendLine("            },");
        }

        sb.AppendLine($"            Entries = new {Abstractions}.JournalEntryType[]");
        sb.AppendLine("            {");
        foreach (var entry in entries) {
            var typeInfo = $"({json}.Serialization.Metadata.JsonTypeInfo<{entry.TypeFqn}>)options.GetTypeInfo(typeof({entry.TypeFqn}))";
            sb.AppendLine("                new()");
            sb.AppendLine("                {");
            sb.AppendLine($"                    Name = {SourceLiterals.String(entry.Name)},");
            if (entry.Aliases.Count > 0)
                sb.AppendLine($"                    Aliases = new[] {{ {string.Join(", ", entry.Aliases.Select(SourceLiterals.String))} }},");
            sb.AppendLine($"                    Type = typeof({entry.TypeFqn}),");
            sb.AppendLine($"                    Serialize = static (entry, options) => {json}.JsonSerializer.Serialize(({entry.TypeFqn})entry, {typeInfo}),");
            sb.AppendLine($"                    Deserialize = static (stored, options) => {json}.JsonSerializer.Deserialize(stored, {typeInfo})");
            sb.AppendLine($"                        ?? throw new {json}.JsonException({SourceLiterals.String($"A stored entry of the journal '{journal.Name}' is null.")}),");
            sb.AppendLine("                },");
        }

        sb.AppendLine("            },");
        sb.AppendLine("        });");
        return sb.ToString();
    }

    private static string NamespaceOf(INamedTypeSymbol type) {
        return type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty;
    }

    private static string Full(ITypeSymbol type) {
        return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    private static string Short(ITypeSymbol type) {
        return type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
    }

    private static string Display(string fqn) {
        return fqn.Replace("global::", string.Empty);
    }
}
