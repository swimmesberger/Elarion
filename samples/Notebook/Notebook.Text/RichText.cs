using System.Text.Json.Serialization;

namespace Notebook.Text;

/// <summary>Formatted text: the body of a page and of a comment, a list of blocks.</summary>
public sealed record RichText(IReadOnlyList<Block> Blocks);

/// <summary>One block of formatted text, written to JSON with its kind in <c>type</c>.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Paragraph), "paragraph")]
[JsonDerivedType(typeof(Heading), "heading")]
[JsonDerivedType(typeof(Quotation), "quotation")]
public abstract record Block;

/// <summary>A paragraph of runs.</summary>
public sealed record Paragraph(IReadOnlyList<Run> Runs) : Block;

/// <summary>A heading of level one to three.</summary>
public sealed record Heading(int Level, string Text) : Block;

/// <summary>A quotation, with the source it is taken from when one is named.</summary>
public sealed record Quotation(IReadOnlyList<Run> Runs, string? Source = null) : Block;

/// <summary>A piece of text in one style, a link when <see cref="Link"/> is set.</summary>
public sealed record Run(string Text, RunStyle Style = RunStyle.None, Uri? Link = null);

/// <summary>The style of a run, a combination of its flags; written to JSON by name (<c>"Bold, Italic"</c>).</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<RunStyle>))]
public enum RunStyle {
    None = 0,
    Bold = 1,
    Italic = 2,
    Code = 4
}

/// <summary>How a reader responds to a text; written to JSON by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Reaction>))]
public enum Reaction {
    Like,
    Insightful,
    Question
}
