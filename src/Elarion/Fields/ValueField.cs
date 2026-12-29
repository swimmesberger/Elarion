using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elarion.Fields;

/// <summary>What a form asks for to get a value (<see cref="ValueField"/>). Written to JSON by its member name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ValueFieldKind>))]
public enum ValueFieldKind {
    /// <summary>A text.</summary>
    Text,

    /// <summary>A whole number.</summary>
    Integer,

    /// <summary>A number that may have decimal places.</summary>
    Decimal,

    /// <summary>Yes or no.</summary>
    Boolean,

    /// <summary>One of the values <see cref="ValueShape.Choices"/> lists.</summary>
    Choice,

    /// <summary>A day, written as <c>2026-12-28</c>.</summary>
    Date,

    /// <summary>A time of the day, written as <c>14:30:00</c>.</summary>
    Time,

    /// <summary>A moment, written as ISO 8601.</summary>
    DateTime,

    /// <summary>A length of time, written as <c>[d.]hh:mm:ss</c>.</summary>
    Duration,

    /// <summary>Several values with a name each: <see cref="ValueField.Members"/>.</summary>
    Record,

    /// <summary>Anything else, written as JSON.</summary>
    Json
}

/// <summary>One value of <see cref="ValueFieldKind.Choice"/>.</summary>
public sealed record ValueChoice {
    /// <summary>The value as it is written in JSON.</summary>
    public required JsonElement Value { get; init; }

    /// <summary>What it is called: the name of the enum's member, or the value itself.</summary>
    public required string Name { get; init; }
}

/// <summary>
/// The kind of a value and the limits its declaration states, in terms a form can be built from. The limits describe; what
/// takes the value checks them itself.
/// </summary>
public abstract record ValueShape {
    /// <summary>What a form asks for.</summary>
    public required ValueFieldKind Kind { get; init; }

    /// <summary>Whether a value must be given: <c>null</c> is refused.</summary>
    public bool IsRequired { get; init; }

    /// <summary>The smallest value, as text in the form the value has in JSON; <see langword="null"/> for none.</summary>
    public string? Minimum { get; init; }

    /// <summary>The largest value, as text in the form the value has in JSON; <see langword="null"/> for none.</summary>
    public string? Maximum { get; init; }

    /// <summary>Whether a value must lie above <see cref="Minimum"/>, which itself is refused.</summary>
    public bool MinimumIsExclusive { get; init; }

    /// <summary>Whether a value must lie below <see cref="Maximum"/>, which itself is refused.</summary>
    public bool MaximumIsExclusive { get; init; }

    /// <summary>How many characters a text, or how many items a list, must have; <see langword="null"/> for no limit.</summary>
    public int? MinLength { get; init; }

    /// <summary>How many characters a text, or how many items a list, may have; <see langword="null"/> for no limit.</summary>
    public int? MaxLength { get; init; }

    /// <summary>How many decimal places a number may have; <see langword="null"/> for no limit.</summary>
    public int? MaxDecimalPlaces { get; init; }

    /// <summary>The regular expression a text must match as a whole; <see langword="null"/> for none.</summary>
    public string? Pattern { get; init; }

    /// <summary>The values to choose from, for <see cref="ValueFieldKind.Choice"/>; otherwise <see langword="null"/>.</summary>
    public IReadOnlyList<ValueChoice>? Choices { get; init; }
}

/// <summary>
/// The field of a value whose type a form does not know: a setting, or the value of a workflow's signal. It says what to
/// ask for and which limits the declaration states. Made by <see cref="ValueFields.Describe"/>.
/// </summary>
public sealed record ValueField : ValueShape {
    /// <summary>
    /// The members of a <see cref="ValueFieldKind.Record"/>, in the order of its declaration, one level deep; otherwise
    /// <see langword="null"/>. A member that is a record or a list itself has the kind <see cref="ValueFieldKind.Json"/>.
    /// </summary>
    public IReadOnlyList<ValueFieldMember>? Members { get; init; }
}

/// <summary>One member of a record's <see cref="ValueField"/>.</summary>
public sealed record ValueFieldMember : ValueShape {
    /// <summary>The member's name as it is written in JSON.</summary>
    public required string Name { get; init; }

    /// <summary>What the member is, from its <c>[Description]</c>; <see langword="null"/> without one.</summary>
    public string? Description { get; init; }
}
