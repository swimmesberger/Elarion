namespace Elarion.Schema.Contracts;

/// <summary>
/// The lines a comparison prints: one warning of the build per contract with a break (spec 0161, FR-008), or per module that
/// comes in a package (FR-015), and one plain line for each note and for each change a warning had no room for.
/// </summary>
internal static class ContractWarnings {
    public const string Code = "ELCON001";

    // More than this in one line is read by nobody; the others follow as plain lines.
    private const int Shown = 3;

    public static IReadOnlyList<string> Describe(
        string project, IReadOnlyList<ContractChange> changes, IReadOnlyDictionary<string, string> packages) {
        var lines = new List<string>();
        var shared = ReleasedContracts.SharedNames(changes).Select(static contracts => contracts.Key).ToHashSet(StringComparer.Ordinal);
        var groups = changes.GroupBy(change => change.Contract.Module is { } module && packages.ContainsKey(module)
            ? new ContractIdentity("Module", module, module)
            : change.Contract with { Module = null });
        foreach (var group in groups) {
            var breaks = group.Where(static change => change.Level == ContractLevel.Break).ToList();
            var isPackage = group.Key.Kind == "Module";
            var plain = group.Where(static change => change.Level == ContractLevel.Note).Select(static change => $"note: {Sentence(change)}");
            if (breaks.Count > 0) {
                lines.Add($"{project} : warning {Code}: {(isPackage
                    ? $"Package '{packages[group.Key.Name]}' changed {Count(breaks)} of its module '{group.Key.Name}' that a page or a row of your last release still uses. Its changelog says what to do."
                    : Warn(group.Key, breaks))} To accept: {Command(!isPackage && shared.Contains(group.Key.Name) ? group.Key.Qualified : group.Key.Name)}");
                plain = (isPackage ? breaks : breaks.Skip(Shown)).Select(static change => $"break: {Sentence(change)}").Concat(plain);
            }

            lines.AddRange(plain.Select(line => $"  {Code} {line}"));
        }

        return lines;
    }

    /// <summary>The command that accepts a contract.</summary>
    public static string Command(string name) {
        return $"dotnet build -t:AcceptElarionContracts -p:Contracts=\"{name}\"";
    }

    private static string Warn(ContractIdentity contract, List<ContractChange> breaks) {
        var text = $"{contract.Kind} '{contract.Name}': "
                   + string.Join(' ', breaks.Take(Shown).Select(static change => ContractTexts.Describe(change.Finding)));
        return breaks.Count > Shown ? $"{text} And {breaks.Count - Shown} more, listed below." : text;
    }

    private static string Count(List<ContractChange> breaks) {
        var contracts = breaks.Select(static change => change.Contract).Distinct().Count();
        return contracts == 1 ? "1 contract" : $"{contracts} contracts";
    }

    private static string Sentence(ContractChange change) {
        return $"{change.Contract.Kind} '{change.Contract.Name}': {ContractTexts.Describe(change.Finding)}";
    }
}
