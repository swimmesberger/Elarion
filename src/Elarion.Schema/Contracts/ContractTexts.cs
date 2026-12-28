namespace Elarion.Schema.Contracts;

/// <summary>
/// The words of a change (spec 0161, FR-002): what is different, who is hurt, and what keeps the contract. The command that
/// accepts it belongs to the whole warning, so it is not here.
/// </summary>
internal static class ContractTexts {
    /// <summary>The change in one or two sentences, without the name of the contract.</summary>
    public static string Describe(ContractFinding finding) {
        var what = What(finding);
        if (finding.Level == ContractLevel.Fine) return $"{what}.";

        var hurt = Hurt(finding);
        var keep = finding.Level == ContractLevel.Break ? Keep(finding) : null;
        return string.Join(' ', new[] { $"{what}.", hurt, keep }.Where(static part => part is not null));
    }

    private static string What(ContractFinding finding) {
        var member = finding.Path.Length == 0 ? finding.Place : $"'{finding.Path}' of {finding.Place}";
        var inside = finding.Path.Length == 0 ? finding.Place : $"{finding.Place} at '{finding.Path}'";
        var detail = finding.Detail;
        return Sentence(finding.Kind switch {
            ContractChangeKind.MemberAdded or ContractChangeKind.MemberAddedWithDefault => $"{member} is new and may be missing",
            ContractChangeKind.MemberAddedRequired => $"{member} is new and required",
            ContractChangeKind.MemberAddedFilled => $"{member} is new and is read as its type's default when it is missing",
            ContractChangeKind.MemberRemoved or ContractChangeKind.OptionalMemberRemoved => $"{member} is gone",
            ContractChangeKind.MemberBecameRequired => $"{member} is required now",
            ContractChangeKind.MemberBecameFilled => $"{member} is read as its type's default when it is missing, no longer as null",
            ContractChangeKind.MemberBecameOptional => $"{member} may be missing now",
            ContractChangeKind.NullNoLongerRead => $"{member} may no longer be null",
            ContractChangeKind.MayBeNull => $"{member} may be null now",
            ContractChangeKind.TypeChanged or ContractChangeKind.TypeNarrowed or ContractChangeKind.TypeWidened
                or ContractChangeKind.IntegerToNumber or ContractChangeKind.NumberToInteger
                or ContractChangeKind.IntegerNarrowed or ContractChangeKind.IntegerWidened => $"{member} changed from {detail}",
            ContractChangeKind.EnumValueAdded => $"{member} may be {detail} now",
            ContractChangeKind.KindAdded => $"{inside} has the new kind {detail}",
            ContractChangeKind.CaseAdded => $"{inside} has the new case {detail}",
            ContractChangeKind.CaseMemberAdded => $"{member} is new in one case of the union, and another case has it already",
            ContractChangeKind.EnumValueRemoved => $"{member} may no longer be {detail}",
            ContractChangeKind.KindRemoved => $"{inside} no longer has the kind {detail}",
            ContractChangeKind.CaseRemoved => $"{inside} no longer has the case {detail}",
            ContractChangeKind.SortKeyRemoved => $"{finding.Place} can no longer sort by {detail}",
            ContractChangeKind.ValidationStricter => $"{member} is validated more strictly ({detail})",
            ContractChangeKind.ValidationLooser => $"{member} is validated less strictly ({detail})",
            ContractChangeKind.TextFormatChanged => $"{member} has another format ({detail})",
            ContractChangeKind.DefaultChanged => $"the default of {member} changed from {detail}",
            ContractChangeKind.MemberOrderChanged => $"the members of {inside} are in another order",
            ContractChangeKind.ContractRemoved => finding.Place.Length == 0 ? "it is gone" : $"{finding.Place} is gone",
            ContractChangeKind.FormerNameDropped => $"it no longer answers to its former name {detail}",
            ContractChangeKind.AccessStricter => $"{finding.Place} asks for {detail}",
            ContractChangeKind.ErrorAdded => $"it declares the new error code {detail}",
            ContractChangeKind.IdempotencyKeyRequired => $"{finding.Place} needs an idempotency key now",
            ContractChangeKind.IdempotencyRemoved => $"{finding.Place} is no longer idempotent",
            ContractChangeKind.QueryBecameCommand => "it is a command now and no longer a query",
            ContractChangeKind.AddressChanged => $"{finding.Place} changed from {detail}",
            _ => $"'{Join(finding.Path, detail)}' of {finding.Place} is different"
        });
    }

    // Who meets the old form, and what happens to them.
    private static string Hurt(ContractFinding finding) {
        var (who, holds, has) = finding.Position switch {
            ContractPosition.Params => ("A page of the last release", "sends", "does not send"),
            ContractPosition.Stored => ("A stored row of the last release", "holds", "does not hold"),
            ContractPosition.Answer => ("A page of the last release", "reads", ""),
            ContractPosition.OutsiderRequest => ("An outsider", "sends", "does not send"),
            _ => ("An outsider", "reads", "")
        };
        if (finding.Kind == ContractChangeKind.ContractRemoved)
            return finding.Position switch {
                ContractPosition.Params => "A page of the last release still calls it.",
                ContractPosition.Stored => "A row of the last release still names it.",
                ContractPosition.Answer => "A page of the last release still reads it.",
                _ => "An outsider still uses it."
            };
        if (finding is { Kind: ContractChangeKind.AccessStricter, Place: AccessComparer.Subscription })
            return "A page of the last release loses its whole event stream when it may not subscribe.";

        return finding.Kind switch {
            ContractChangeKind.FormerNameDropped => finding.Position == ContractPosition.Stored
                ? "A stored row may still have it: 'contracts check' says whether one does."
                : "A page older than the last release may still call it.",
            ContractChangeKind.MemberAddedRequired or ContractChangeKind.MemberBecameRequired => $"{who} {has} it and is refused.",
            ContractChangeKind.MemberAddedFilled or ContractChangeKind.MemberBecameFilled => $"{who} {has} it.",
            ContractChangeKind.MemberAddedWithDefault when finding.Position == ContractPosition.Params =>
                "A retry over the deployment is refused, because its request is no longer the same.",
            ContractChangeKind.MemberOrderChanged =>
                "A retry over the deployment is refused, because its request is no longer the same.",
            ContractChangeKind.MemberAdded or ContractChangeKind.MemberAddedWithDefault =>
                "A node of the last release that writes the state loses it.",
            ContractChangeKind.MemberRemoved or ContractChangeKind.OptionalMemberRemoved when ContractRules.Reads(finding.Position) =>
                $"What {Lower(who)} {holds} there is dropped without a word.",
            ContractChangeKind.CaseAdded or ContractChangeKind.CaseMemberAdded or ContractChangeKind.CaseRemoved
                or ContractChangeKind.MemberBecameOptional when ContractRules.Reads(finding.Position) => $"What {Lower(who)} {holds} may fit no case, or two, and is refused.",
            ContractChangeKind.ValidationStricter when finding.Position == ContractPosition.Params =>
                $"{who} shows the message.",
            ContractChangeKind.IntegerNarrowed when finding.Position == ContractPosition.Params =>
                $"{who} shows the message for a larger value.",
            ContractChangeKind.EnumValueAdded or ContractChangeKind.KindAdded when finding.Position == ContractPosition.Stored =>
                "A node of the last release cannot read it, and it cannot wait for another node.",
            ContractChangeKind.EnumValueAdded or ContractChangeKind.KindAdded when finding.Position == ContractPosition.Answer =>
                $"{who} passes it through without knowing it.",
            ContractChangeKind.CaseMemberAdded => $"{who} tells the cases apart by it, and may refuse it here.",
            ContractChangeKind.ErrorAdded => $"{who} shows it as an error it does not know.",
            ContractChangeKind.DefaultChanged => $"Where {Lower(who)} leaves it out, the new one counts.",
            ContractChangeKind.AccessStricter when finding.Position == ContractPosition.Params =>
                $"{who} shows the refusal. A grant of a renamed permission has to be moved.",
            ContractChangeKind.AccessStricter => $"{who} without it is refused.",
            ContractChangeKind.IdempotencyKeyRequired => $"{who} sends none and is refused.",
            ContractChangeKind.IdempotencyRemoved => $"A retry of {Lower(who)} runs it twice.",
            ContractChangeKind.QueryBecameCommand => $"{who} calls it as a query and may repeat the call.",
            ContractChangeKind.AddressChanged => $"{who} uses the old one.",
            ContractChangeKind.Other => $"{who} may depend on it.",
            _ => ContractRules.Reads(finding.Position)
                ? $"What {Lower(who)} {holds} there may be refused."
                : $"{who} {holds} it as it was."
        };
    }

    // The way out that keeps the contract.
    private static string? Keep(ContractFinding finding) {
        var reads = ContractRules.Reads(finding.Position);
        return finding.Kind switch {
            ContractChangeKind.MemberAddedRequired or ContractChangeKind.MemberBecameRequired => "Give it a default, or make it nullable.",
            ContractChangeKind.MemberRemoved or ContractChangeKind.OptionalMemberRemoved => reads
                ? "Keep the member, or keep its name on the wire with [JsonPropertyName] when it was renamed."
                : "Keep the member until nobody reads it, or keep its name on the wire with [JsonPropertyName] when it was renamed.",
            ContractChangeKind.MemberBecameOptional when !reads => "Keep it required.",
            ContractChangeKind.NullNoLongerRead => "Keep it nullable.",
            ContractChangeKind.MayBeNull => "Keep it non-nullable, or add a second member that may be null.",
            ContractChangeKind.TypeChanged or ContractChangeKind.TypeNarrowed or ContractChangeKind.TypeWidened
                or ContractChangeKind.IntegerToNumber or ContractChangeKind.NumberToInteger
                or ContractChangeKind.IntegerNarrowed => "Add a second member with the new type beside this one.",
            ContractChangeKind.EnumValueRemoved or ContractChangeKind.KindRemoved => "Stop writing it first, and remove it one release later.",
            ContractChangeKind.SortKeyRemoved => "Keep the key one release longer.",
            ContractChangeKind.CaseMemberAdded => "Give the member a name no other case has, or the union a discriminator.",
            ContractChangeKind.CaseAdded or ContractChangeKind.CaseRemoved or ContractChangeKind.MemberBecameOptional =>
                "Give the union a discriminator, or add a second contract with the new shape.",
            ContractChangeKind.ValidationStricter => "Keep the rule, and check the stricter one in the handler for what is new.",
            ContractChangeKind.ContractRemoved when finding.Place.Length == 0 => finding.KeepName ?? Removed(finding.Position),
            ContractChangeKind.ContractRemoved => "Keep it one release longer.",
            ContractChangeKind.FormerNameDropped => "Keep the former name in Aliases until none does.",
            ContractChangeKind.IdempotencyKeyRequired => "Set KeyRequired = false.",
            ContractChangeKind.IdempotencyRemoved => "Keep [Idempotent].",
            ContractChangeKind.AccessStricter when finding.Place == AccessComparer.Subscription => "Add a second topic that asks for it.",
            ContractChangeKind.EnumValueAdded or ContractChangeKind.KindAdded or ContractChangeKind.ValidationLooser
                or ContractChangeKind.TextFormatChanged => NewVersion(finding),
            ContractChangeKind.AddressChanged or ContractChangeKind.AccessStricter or ContractChangeKind.QueryBecameCommand
                when finding.Position is ContractPosition.OutsiderRequest or ContractPosition.OutsiderAnswer => NewVersion(finding),
            _ => null
        };
    }

    private static string NewVersion(ContractFinding finding) {
        return finding.NewVersion ?? "Publish it in a new version of the API.";
    }

    private static string Removed(ContractPosition position) {
        return position switch {
            ContractPosition.Params => "Keep its former name with Aliases when it was renamed.",
            ContractPosition.Stored => "Keep its former name with Aliases when it was renamed.",
            ContractPosition.Answer => "Keep it one release longer.",
            _ => "Publish the change in a new version of the API."
        };
    }

    private static string Join(string path, string detail) {
        return path.Length == 0 ? detail : detail.Length == 0 ? path : $"{path}.{detail}";
    }

    private static string Lower(string who) {
        return char.ToLowerInvariant(who[0]) + who[1..];
    }

    private static string Sentence(string text) {
        return char.ToUpperInvariant(text[0]) + text[1..];
    }
}
