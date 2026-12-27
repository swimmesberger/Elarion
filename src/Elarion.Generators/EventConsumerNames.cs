using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// The name the deliveries of an integration-event consumer are stored under (spec 0104, FR-006, FR-007): the one its
/// <c>[ConsumeEvent]</c> declares, or one made of the declaration, with its former names. Shared by the consumers on
/// services and handlers and by those on actors.
/// </summary>
internal static class EventConsumerNames {
    private const int MaxLength = 128;

    internal static readonly DiagnosticDescriptor WithoutEffect = new(
        "ELEVT007",
        "A setting of an event consumer has no effect",
        "'{0}' on the event consumer '{1}' has no effect: {2}",
        "Elarion.Generators",
        DiagnosticSeverity.Warning,
        true);

    internal static readonly DiagnosticDescriptor UnusableName = new(
        "ELEVT008",
        "The name of an event consumer cannot be used",
        "The name '{0}' of the event consumer '{1}' cannot be used: {2}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// Reads <c>Name</c> and <c>Aliases</c> of <paramref name="attribute"/>, and reports what is unusable or without
    /// effect. The name is empty for a consumer of domain events, which has no stored delivery.
    /// </summary>
    internal static (string Name, EquatableArray<string> Aliases) Read(AttributeData attribute, string declaration,
        bool isIntegration, Location? location, Action<DiagnosticInfo> report) {
        string? declared = null;
        var aliases = new List<string>();
        foreach (var named in attribute.NamedArguments)
            switch (named.Key) {
                case "Order" when isIntegration:
                    report(DiagnosticInfo.Create(WithoutEffect, location, "Order", declaration,
                        "each consumer of an integration event gets a delivery of its own, which waits for no other. "
                        + "Remove it, or publish an event at the end of the consumer that has to come first"));
                    break;
                case "Name" or "Aliases" when !isIntegration:
                    report(DiagnosticInfo.Create(WithoutEffect, location, named.Key, declaration,
                        "a domain event is handled inside the publisher's transaction and nothing of it is stored. Remove it"));
                    break;
                case "Name":
                    declared = named.Value.Value as string ?? "";
                    Check(declared);
                    break;
                case "Aliases" when named.Value.Kind == TypedConstantKind.Array:
                    foreach (var value in named.Value.Values) {
                        var alias = value.Value as string ?? "";
                        Check(alias);
                        if (!aliases.Contains(alias)) aliases.Add(alias);
                    }

                    break;
            }

        if (!isIntegration) return (string.Empty, EquatableArray<string>.Empty);

        var name = declared ?? DefaultName(declaration);
        aliases.Remove(name);
        return (name, aliases.ToImmutableArray());

        void Check(string name) {
            if (HandlerRegistrationGenerator.JobNameProblem(name) is { } problem)
                report(DiagnosticInfo.Create(UnusableName, location, name, declaration, problem));
        }
    }

    /// <summary>
    /// The name of a consumer that declares none: <c>events.</c> and its declaration, with the characters a name cannot
    /// have replaced. One that is too long is cut and ends with a hash of the whole, so two of them stay apart.
    /// </summary>
    internal static string DefaultName(string declaration) {
        var name = new StringBuilder("events");
        foreach (var segment in declaration.Split('.')) {
            name.Append('.');
            if (segment.Length == 0 || !IsLetter(segment[0])) name.Append('x');
            foreach (var c in segment)
                name.Append(IsLetter(c) || c is >= '0' and <= '9' or '_' or '-' ? c : '_');
        }

        return name.Length <= MaxLength ? name.ToString() : HandlerRegistrationGenerator.TruncateOwner(name.ToString());
    }

    private static bool IsLetter(char c) {
        return c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    }
}
