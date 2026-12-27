using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

// [ConsumeJournal] (ADR-0275, spec 0113): the handler of a journal's entries, alone or as a Batch<T>, gets a unit of work and
// the completion stage as a queue's does, and a JournalConsumerDescriptor in its module's registration.
public sealed partial class HandlerRegistrationGenerator {
    internal const string ConsumeJournalAttributeMetadataName = "Elarion.Abstractions.Journals.ConsumeJournalAttribute";
    private const string ConsumeEventAttributeMetadataName = "Elarion.Abstractions.Messaging.ConsumeEventAttribute";

    // The consumer as the generator emits it: its name, its journal, the type it takes, the names of the entries it gets when
    // it does not take every one, and its tuning.
    internal sealed record JournalInfo(
        string Name,
        EquatableArray<string> Aliases,
        string Journal,
        string EntryFqn,
        EquatableArray<string>? EntryNames,
        bool IsBatch,
        int BatchSize,
        int MaxAttempts,
        int StartValue,
        LocationInfo Location,
        // The role of an entry read as `request`, from `services`; null for a consumer that runs on any node.
        string? RoleExpression = null);

    internal static readonly DiagnosticDescriptor ConsumeJournalDescriptor = new(
        "ELJRN003",
        "[ConsumeJournal] cannot be used",
        "'{0}' cannot consume a journal: {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor DuplicateConsumerDescriptor = new(
        "ELJRN004",
        "Two consumers of a journal share a name",
        "The name '{0}' stands on more than one consumer of this compilation ({1}), and a consumer's position is stored under "
        + "its name. Give each its own.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// Reads <c>[ConsumeJournal]</c> and the journal of the entries the handler takes. Returns <see langword="null"/> for a
    /// handler of no journal's entries, or when the declaration is unusable (<c>ELJRN003</c>).
    /// </summary>
    private static JournalInfo? ParseJournal(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        ITypeSymbol requestType,
        string handlerFqn,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        var consume = FindAttribute(classSymbol, ConsumeJournalAttributeMetadataName);
        var entry = Unwrap(requestType, BatchDisplay);
        var journal = JournalRegistrationGenerator.JournalOf(entry);
        // An entry may be an integration event too, which the event bus hands to its consumers (spec 0127).
        var consumesEvent = FindAttribute(classSymbol, ConsumeEventAttributeMetadataName) is not null;
        if (consume is null && (journal is null || consumesEvent)) return null;

        var location = consume is null ? classDecl.Identifier.GetLocation() : AttributeLocation(consume, classDecl);
        if (consume is null)
            return Problem($"it takes '{Short(entry)}', an entry of the journal '{Short(journal!)}', and has no [ConsumeJournal], so nothing would "
                           + "ever call it; add [ConsumeJournal(\"name\")]");
        if (consumesEvent)
            return Problem(ConsumesTwice);

        var consumer = ReadJournalConsumer(consume, requestType, location, out var problem);
        return problem is null ? consumer : Problem(problem);

        JournalInfo? Problem(string problem) {
            diagnostics.Add(DiagnosticInfo.Create(ConsumeJournalDescriptor, location, handlerFqn, problem));
            return null;
        }

        static string Short(ITypeSymbol type) {
            return type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        }
    }

    internal const string ConsumesTwice =
        "it has [ConsumeEvent] too, so it would get every event twice; [ConsumeJournal] reads in order, [ConsumeEvent] one by one";

    /// <summary>
    /// Reads a <c>[ConsumeJournal]</c> for what takes <paramref name="requestType"/>: a handler, or a method of an actor.
    /// </summary>
    /// <returns>
    /// The consumer, or <see langword="null"/> with the problem of the declaration, which is <see langword="null"/> too when
    /// the journal has one that is reported already (<c>ELJRN001</c>).
    /// </returns>
    internal static JournalInfo? ReadJournalConsumer(AttributeData consume, ITypeSymbol requestType, Location location, out string? problem) {
        problem = null;
        var entry = Unwrap(requestType, BatchDisplay);
        var journal = JournalRegistrationGenerator.JournalOf(entry);
        if (journal is null)
            return Problem(out problem, $"'{Short(entry)}' is no entry of a journal; take the type with [Journal], or one of its types with [JournalEntry]");

        var name = JournalRegistrationGenerator.NameOf(consume);
        if (JobNameProblem(name) is { } bad) return Problem(out problem, $"its name '{name}' cannot be used: {bad}");
        var aliases = JournalRegistrationGenerator.AliasesOf(consume);
        foreach (var alias in aliases)
            if (JobNameProblem(alias) is { } unusable) return Problem(out problem, $"its former name '{alias}' cannot be used: {unusable}");
        if (JournalRegistrationGenerator.NameOf(JournalRegistrationGenerator.AttributeOf(journal, JournalRegistrationGenerator.JournalAttributeMetadataName)!)
            is not { } journalName) return null; // ELJRN001

        EquatableArray<string>? names = null;
        if (!SymbolEqualityComparer.Default.Equals(entry, journal)) {
            if (JournalRegistrationGenerator.AttributeOf(entry, JournalRegistrationGenerator.EntryAttributeMetadataName) is not { } declared
                || JournalRegistrationGenerator.NameOf(declared) is not { } entryName)
                return Problem(out problem, $"'{Short(entry)}' is neither the journal '{Short(journal)}' nor one of its types with [JournalEntry]; take one of these");

            names = JournalRegistrationGenerator.AliasesOf(declared).Insert(0, entryName);
        }

        var isBatch = !SymbolEqualityComparer.Default.Equals(entry, requestType);
        var batchSize = isBatch ? DefaultBatchSize : 1;
        var maxAttempts = DefaultMaxAttempts;
        var start = 0;
        foreach (var named in consume.NamedArguments)
            switch (named.Key) {
                case "BatchSize" when !isBatch:
                    return Problem(out problem, $"it takes one entry at a time, so BatchSize has no effect; take a Batch<{entry.Name}>, or remove BatchSize");
                case "BatchSize" or "MaxAttempts" when named.Value.Value is not (int and > 0):
                    return Problem(out problem, $"{named.Key} is not above zero");
                case "BatchSize":
                    batchSize = (int)named.Value.Value!;
                    break;
                case "MaxAttempts":
                    maxAttempts = (int)named.Value.Value!;
                    break;
                case "Start" when named.Value.Value is int value:
                    start = value;
                    break;
            }

        return new JournalInfo(name!, aliases, journalName, entry.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), names, isBatch, batchSize,
            maxAttempts, start, LocationInfo.From(location));

        static JournalInfo? Problem(out string? problem, string text) {
            problem = text;
            return null;
        }

        static string Short(ITypeSymbol type) {
            return type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        }
    }

    // ELJRN004: reported at each consumer of a name but the first.
    private static void ReportDuplicateConsumers(SourceProductionContext spc, EquatableArray<HandlerInfo> handlers) {
        foreach (var name in handlers.Where(static handler => handler.Journal is not null).OrderBy(static handler => handler.HandlerFqn, StringComparer.Ordinal)
                     .SelectMany(static handler => handler.Journal!.Aliases.Prepend(handler.Journal.Name).Distinct(), static (handler, name) => (handler, name))
                     .GroupBy(static pair => pair.name, static pair => pair.handler, StringComparer.Ordinal))
            foreach (var handler in name.Skip(1))
                spc.ReportDiagnostic(DiagnosticInfo.Create(DuplicateConsumerDescriptor, handler.Journal!.Location, name.Key,
                    string.Join(", ", name.Select(static h => h.HandlerName))).ToDiagnostic());
    }

    private static void AppendJournalMembers(StringBuilder sb, HandlerInfo handler) {
        if (handler.Journal is not { } journal) return;

        const string journals = "global::Elarion.Abstractions.Journals";
        sb.AppendLine();
        sb.AppendLine($"    internal static {journals}.JournalConsumerDescriptor __JournalDescriptor() => new()");
        sb.AppendLine("    {");
        sb.AppendLine($"        Name = {FormatStringLiteral(journal.Name)},");
        if (journal.Aliases.Count > 0) sb.AppendLine($"        Aliases = {FormatStringArray(journal.Aliases.AsImmutableArray)},");
        sb.AppendLine($"        Journal = {FormatStringLiteral(journal.Journal)},");
        if (journal.EntryNames is { } names) sb.AppendLine($"        EntryNames = {FormatStringArray(names.AsImmutableArray)},");
        if (journal.StartValue != 0)
            sb.AppendLine($"        Start = ({journals}.JournalStart){journal.StartValue.ToString(CultureInfo.InvariantCulture)},");
        sb.AppendLine($"        BatchSize = {journal.BatchSize.ToString(CultureInfo.InvariantCulture)},");
        sb.AppendLine($"        MaxAttempts = {journal.MaxAttempts.ToString(CultureInfo.InvariantCulture)},");
        if (journal.RoleExpression is not null) sb.AppendLine("        RoleOf = __JournalRoleOf,");
        sb.AppendLine("        OpenAsync = __JournalOpenAsync,");
        sb.AppendLine("        DispatchAsync = __JournalDispatchAsync,");
        sb.AppendLine("    };");
        sb.AppendLine();
        sb.AppendLine("    private static global::System.Threading.Tasks.ValueTask<object> __JournalOpenAsync(");
        sb.AppendLine(
            $"        global::System.IServiceProvider services, global::System.Collections.Generic.IReadOnlyList<{journals}.StoredEntry> stored, global::System.Threading.CancellationToken ct)");
        sb.AppendLine("    {");
        sb.AppendLine($"        var journal = services.GetRequiredService<{journals}.IJournalStore>();");
        if (journal.IsBatch) {
            sb.AppendLine($"        var entries = new {journal.EntryFqn}[stored.Count];");
            sb.AppendLine("        var ids = new global::System.Guid[stored.Count];");
            sb.AppendLine("        for (var i = 0; i < entries.Length; i++)");
            sb.AppendLine("        {");
            sb.AppendLine($"            entries[i] = ({journal.EntryFqn})journal.Read({FormatStringLiteral(journal.Journal)}, stored[i]);");
            sb.AppendLine("            ids[i] = stored[i].MessageId;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        return new(new {handler.RequestFqn}(entries, ids));");
        }
        else sb.AppendLine($"        return new(journal.Read({FormatStringLiteral(journal.Journal)}, stored[0]));");

        sb.AppendLine("    }");
        sb.AppendLine();
        if (journal.RoleExpression is not null) {
            sb.AppendLine($"    private static string? __JournalRoleOf(global::System.IServiceProvider services, {journals}.StoredEntry stored)");
            sb.AppendLine("    {");
            sb.AppendLine($"        {journal.RoleExpression}");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        AppendDispatchMember(sb, handler, "__JournalDispatchAsync");
    }
}
