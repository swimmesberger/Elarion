namespace Elarion.Schema.Contracts;

/// <summary>Where a payload stands: who wrote the one of the last release, and who reads the one of this build.</summary>
internal enum ContractPosition {
    /// <summary>What the application's own client sends; this build reads what an old page sent.</summary>
    Params,

    /// <summary>What a row holds; this build reads what the last release stored.</summary>
    Stored,

    /// <summary>What the application's own client gets; an old page reads what this build sends.</summary>
    Answer,

    /// <summary>What an outsider sends to an HTTP API, or answers to a client command.</summary>
    OutsiderRequest,

    /// <summary>What an outsider gets: from an HTTP API, as a webhook, as a client command.</summary>
    OutsiderAnswer
}

/// <summary>How a change of a released contract is judged.</summary>
internal enum ContractLevel {
    /// <summary>Nothing is said.</summary>
    Fine,

    /// <summary>An old reader copes, and the developer should know.</summary>
    Note,

    /// <summary>An old reader fails, or drops something without a word.</summary>
    Break
}

/// <summary>What a payload is besides its position, where the table asks for it.</summary>
[Flags]
internal enum ContractTraits {
    None = 0,

    /// <summary>The operation is idempotent: a retry over the deployment is compared with the request of the first try.</summary>
    Idempotent = 1,

    /// <summary>The stored payload is validated when it is handled.</summary>
    Validated = 2,

    /// <summary>A node that cannot read it cannot leave it to another one: the state of a durable object, a setting.</summary>
    CannotWait = 4,

    /// <summary>Inside an object of a durable object's state: an old node that writes the state back loses what it does not know.</summary>
    InsideState = 8,

    /// <summary>In a case of a union without a discriminator, which is told from the others by its members.</summary>
    InUntaggedCase = 16,

    /// <summary>The state of a durable object, which every call reads and writes back.</summary>
    ObjectState = 32
}

/// <summary>A sort of change, a row of the table of spec 0161, FR-001.</summary>
internal enum ContractChangeKind {
    MemberAdded,
    MemberAddedWithDefault,
    MemberAddedRequired,
    MemberAddedFilled,
    MemberRemoved,
    OptionalMemberRemoved,
    MemberBecameRequired,
    MemberBecameFilled,
    MemberBecameOptional,
    NullNoLongerRead,
    MayBeNull,
    TypeChanged,
    TypeNarrowed,
    TypeWidened,
    IntegerToNumber,
    NumberToInteger,
    IntegerNarrowed,
    IntegerWidened,
    EnumValueAdded,
    KindAdded,
    CaseAdded,
    CaseMemberAdded,
    EnumValueRemoved,
    KindRemoved,
    CaseRemoved,
    SortKeyRemoved,
    ValidationStricter,
    ValidationLooser,
    TextFormatChanged,
    DefaultChanged,
    MemberOrderChanged,
    ContractRemoved,
    FormerNameDropped,
    AccessStricter,
    ErrorAdded,
    IdempotencyKeyRequired,
    IdempotencyRemoved,
    QueryBecameCommand,
    AddressChanged,
    Other
}

/// <summary>
/// The table of spec 0161, FR-001, as data: for each sort of change and each position, how the change is judged.
/// <c>docs/concepts/changing-contracts.mdx</c> shows the same table, and <c>ContractRulesTests</c> runs every row of it.
/// </summary>
internal static class ContractRules {
    private static readonly Cell Fine = new(ContractLevel.Fine);
    private static readonly Cell Note = new(ContractLevel.Note);
    private static readonly Cell Break = new(ContractLevel.Break);

    private static readonly Dictionary<ContractChangeKind, Row> Table = new() {
        // What a client sends, what a row holds, what a client gets; then outsiders: what they send, what they get.
        [ContractChangeKind.MemberAdded] = new(Fine, NoteIf(ContractTraits.InsideState), Fine, Fine, Fine),
        [ContractChangeKind.MemberAddedWithDefault] =
            new(NoteIf(ContractTraits.Idempotent), NoteIf(ContractTraits.InsideState), Fine, Fine, Fine),
        [ContractChangeKind.MemberAddedRequired] = new(Break, Break, Fine, Break, Fine),
        [ContractChangeKind.MemberAddedFilled] = new(Note, Note, Fine, Note, Fine),
        [ContractChangeKind.MemberRemoved] = new(Break, Break, Break, Break, Break),
        [ContractChangeKind.OptionalMemberRemoved] = new(Break, Break, Note, Break, Break),
        [ContractChangeKind.MemberBecameRequired] = new(Break, Break, Fine, Break, Fine),
        [ContractChangeKind.MemberBecameFilled] = new(Note, Note, Fine, Note, Fine),
        [ContractChangeKind.MemberBecameOptional] = new(BreakIf(ContractTraits.InUntaggedCase),
            BreakIf(ContractTraits.InUntaggedCase), Break, BreakIf(ContractTraits.InUntaggedCase), Break),
        // A row holds no null: what is null is not written.
        [ContractChangeKind.NullNoLongerRead] = new(Break, Note, Fine, Break, Fine),
        [ContractChangeKind.MayBeNull] = new(Fine, Fine, Break, Fine, Break),
        [ContractChangeKind.TypeChanged] = new(Break, Break, Break, Break, Break),
        [ContractChangeKind.TypeNarrowed] = new(Break, Break, Fine, Break, Fine),
        [ContractChangeKind.TypeWidened] = new(Fine, Fine, Break, Fine, Break),
        [ContractChangeKind.IntegerToNumber] = new(Fine, Fine, Fine, Fine, Break),
        [ContractChangeKind.NumberToInteger] = new(Break, Break, Fine, Break, Fine),
        [ContractChangeKind.IntegerNarrowed] = new(Note, Break, Fine, Break, Fine),
        [ContractChangeKind.IntegerWidened] = new(Fine, Fine, Fine, Fine, Note),
        [ContractChangeKind.EnumValueAdded] = new(Fine, NoteIf(ContractTraits.CannotWait), Note, Fine, Break),
        [ContractChangeKind.KindAdded] = new(Fine, NoteIf(ContractTraits.CannotWait), Note, Fine, Break),
        [ContractChangeKind.CaseAdded] = new(Break, Break, Break, Break, Break),
        // A member another case has: it told the two apart.
        [ContractChangeKind.CaseMemberAdded] = new(Break, Break, Break, Break, Break),
        [ContractChangeKind.EnumValueRemoved] = new(Break, Break, Fine, Break, Fine),
        [ContractChangeKind.KindRemoved] = new(Break, Break, Fine, Break, Fine),
        [ContractChangeKind.CaseRemoved] = new(Break, Break, Fine, Break, Fine),
        [ContractChangeKind.SortKeyRemoved] = new(Break, Break, Fine, Break, Fine),
        [ContractChangeKind.ValidationStricter] = new(Note, BreakIf(ContractTraits.Validated), Fine, Break, Fine),
        [ContractChangeKind.ValidationLooser] = new(Fine, Fine, Fine, Fine, Break),
        [ContractChangeKind.TextFormatChanged] = new(Fine, Fine, Note, Fine, Break),
        [ContractChangeKind.DefaultChanged] = new(Note, Note, Fine, Note, Fine),
        [ContractChangeKind.MemberOrderChanged] = new(NoteIf(ContractTraits.Idempotent), Fine, Fine, Fine, Fine),
        [ContractChangeKind.ContractRemoved] = new(Break, Break, Break, Break, Break),
        [ContractChangeKind.FormerNameDropped] = new(Note, Break, Note, Note, Note),
        // A client event is an answer: an old page loses its whole event stream over one topic it may not have.
        [ContractChangeKind.AccessStricter] = new(Note, Fine, Break, Break, Break),
        [ContractChangeKind.ErrorAdded] = new(Note, Fine, Note, Fine, Fine),
        [ContractChangeKind.IdempotencyKeyRequired] = new(Break, Fine, Fine, Break, Fine),
        [ContractChangeKind.IdempotencyRemoved] = new(Break, Fine, Fine, Break, Fine),
        [ContractChangeKind.QueryBecameCommand] = new(Break, Fine, Fine, Break, Fine),
        [ContractChangeKind.AddressChanged] = new(Break, Break, Break, Break, Break),
        [ContractChangeKind.Other] = new(Note, Note, Note, Note, Note)
    };

    /// <summary>How a change is judged at a position.</summary>
    public static ContractLevel Judge(ContractChangeKind kind, ContractPosition position, ContractTraits traits = ContractTraits.None) {
        var row = Table[kind];
        var cell = position switch {
            ContractPosition.Params => row.Params,
            ContractPosition.Stored => row.Stored,
            ContractPosition.Answer => row.Answer,
            ContractPosition.OutsiderRequest => row.OutsiderRequest,
            _ => row.OutsiderAnswer
        };

        return cell.When == ContractTraits.None || (traits & cell.When) != 0 ? cell.Level : ContractLevel.Fine;
    }

    /// <summary>Whether this build reads at the position what the last release wrote, and does not write what it reads.</summary>
    public static bool Reads(ContractPosition position) {
        return position is ContractPosition.Params or ContractPosition.Stored or ContractPosition.OutsiderRequest;
    }

    private static Cell NoteIf(ContractTraits trait) {
        return new Cell(ContractLevel.Note, trait);
    }

    private static Cell BreakIf(ContractTraits trait) {
        return new Cell(ContractLevel.Break, trait);
    }

    private sealed record Row(Cell Params, Cell Stored, Cell Answer, Cell OutsiderRequest, Cell OutsiderAnswer);

    /// <summary>A cell: its level, which with a trait holds only for a payload that has it and is fine for every other.</summary>
    private readonly record struct Cell(ContractLevel Level, ContractTraits When = ContractTraits.None);
}
