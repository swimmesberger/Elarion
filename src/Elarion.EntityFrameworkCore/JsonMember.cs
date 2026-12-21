using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Elarion.EntityFrameworkCore;

/// <summary>
/// Reads one top-level member of a JSON object an entity holds as text in a PostgreSQL <c>jsonb</c> column, as text,
/// a number, a date or a Boolean, with the same answer in a query on PostgreSQL and in memory (ADR-0122).
/// </summary>
/// <remarks>
/// <para>
/// The first argument is the entity's <see cref="string"/> property mapped to a <c>jsonb</c> column
/// (<c>builder.Property(e =&gt; e.FieldValues).HasColumnType("jsonb")</c>); the second is the member's name. A captured
/// value is sent as a parameter and a constant of the query is written as a quoted literal, so a name is never spliced
/// into the statement; a name that comes from a request is looked up first and passed as a value. A call is an
/// ordinary expression: it goes into an <c>OrderBy</c>, a <c>Where</c> or a projection.
/// </para>
/// <para>
/// <b>Reading never fails.</b> No JSON, JSON that is not an object, no such member, JSON <c>null</c>, or a value that
/// does not read as the type answers <see langword="null"/>; one hand-edited row costs that row its value, not the query.
/// Each method reads a member's <i>text</i> the way PostgreSQL's <c>jsonb_extract_path_text</c> prints it, so a scalar
/// stored as canonical text (<c>"12.50"</c>, <c>"2026-03-01"</c>, <c>"true"</c>) and one stored as a native JSON number
/// or Boolean read alike:
/// </para>
/// <list type="table">
///   <listheader><term>Method</term><description>Answers</description></listheader>
///   <item>
///     <term><see cref="Text"/></term>
///     <description>A string as itself; a number as <c>jsonb</c> prints it (without an exponent: <c>1e5</c> is
///     <c>100000</c>); a Boolean as <c>true</c> or <c>false</c>; an object or an array <see langword="null"/>.</description>
///   </item>
///   <item>
///     <term><see cref="Number"/></term>
///     <description>A text of an optional sign, digits and an optional fraction of a point and digits, with at most
///     <see cref="MaxNumberDigits"/> digits in all, which a <see cref="decimal"/> holds exactly. <c>"1e5"</c>, <c>"12,5"</c>
///     and <c>" 5"</c> are not numbers; the JSON number <c>1e5</c> is.</description>
///   </item>
///   <item>
///     <term><see cref="Date"/></term>
///     <description>A text <c>yyyy-MM-dd</c> that is a calendar date.</description>
///   </item>
///   <item>
///     <term><see cref="Boolean"/></term>
///     <description>The text <c>true</c> or <c>false</c>: a JSON Boolean, or a string that holds exactly that.</description>
///   </item>
/// </list>
/// <para>
/// <b>Where it runs.</b> With <see cref="JsonMembersDbContextOptionsExtensions.UseElarionJsonMembers(Microsoft.EntityFrameworkCore.DbContextOptionsBuilder)"/>
/// on the context's options, EF Core translates the calls to SQL that tests a member's text before it casts it, so a
/// cast never raises. Without that call an order or a filter that reaches a call fails to translate. Another relational
/// provider than PostgreSQL is refused by name. The bodies of these methods are the in-memory meaning: a rule applied to
/// loaded objects, LINQ to objects in a unit test, and a provider that evaluates in memory run them and get the
/// PostgreSQL answer.
/// </para>
/// <para>
/// <b>What still differs.</b> Texts compare by the database's collation on PostgreSQL and by ordinal in memory, as for
/// any text column, so an order by <see cref="Text"/> can differ for strings the collation ranks differently.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // FieldValues: string?, mapped with HasColumnType("jsonb"), holding { "built": "1998", "listed": "2026-03-01" }
/// var rows = await db.Properties
///     .Where(p =&gt; JsonMember.Date(p.FieldValues, "listed") &gt;= new DateOnly(2026, 1, 1))
///     .OrderBy(p =&gt; JsonMember.Number(p.FieldValues, key) == null)   // rows without a value last
///     .ThenBy(p =&gt; JsonMember.Number(p.FieldValues, key))
///     .Select(p =&gt; new { p.Id, Built = JsonMember.Number(p.FieldValues, key) })
///     .ToListAsync(ct);
/// </code>
/// </example>
public static partial class JsonMember {
    /// <summary>
    /// The most digits a text may have to read as a <see cref="Number"/>, counting every digit before and after the
    /// point: 28 digits always fit a <see cref="decimal"/> exactly, so PostgreSQL's <c>numeric</c> and the in-memory
    /// value agree and reading the value back never overflows.
    /// </summary>
    public const int MaxNumberDigits = 28;

    // The texts PostgreSQL tests (see JsonMemberTranslator); `\z` here and `$` there both anchor at the very end, where
    // .NET's `$` would also match before a final line feed.
    internal const string NumberPatternSql = @"^[+-]?[0-9]+(\.[0-9]+)?$";

    internal const string DatePatternSql = "^[0-9]{4}-[0-9]{2}-[0-9]{2}$";

    // PostgreSQL's numeric holds at most 131072 digits before the point and 16383 after; jsonb refuses a number beyond
    // them, so no stored member has one and the in-memory reading need not build its text.
    private const int MaxNumericIntegerDigits = 131072;

    private const int MaxNumericFractionDigits = 16383;

    // No depth limit of the reader's own: PostgreSQL stores what its stack allows (thousands of levels), and the parser
    // keeps its nesting on the heap, so a deep document costs time linear in its length, never the stack.
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = int.MaxValue };

    /// <summary>
    /// Reads a member as text: a string as itself, a number or a Boolean as its text, anything else as
    /// <see langword="null"/>.
    /// </summary>
    /// <param name="json">The JSON text of an object: an entity's <see cref="string"/> property mapped to a <c>jsonb</c> column.</param>
    /// <param name="member">The name of one of the object's top-level members, compared by ordinal.</param>
    /// <returns>The member's text, or <see langword="null"/>.</returns>
    /// <example>
    /// <code>
    /// query.Where(p =&gt; EF.Functions.ILike(JsonMember.Text(p.FieldValues, "city")!, "%wien%"));
    /// query.Where(p =&gt; choices.Contains(JsonMember.Text(p.FieldValues, key)));
    /// </code>
    /// </example>
    public static string? Text(string? json, string member) {
        return ReadText(json, member);
    }

    /// <summary>
    /// Reads a member as a number: a JSON number, or a string of an optional sign, digits and an optional fraction of
    /// a point and digits, with at most <see cref="MaxNumberDigits"/> digits in all.
    /// </summary>
    /// <param name="json">The JSON text of an object: an entity's <see cref="string"/> property mapped to a <c>jsonb</c> column.</param>
    /// <param name="member">The name of one of the object's top-level members, compared by ordinal.</param>
    /// <returns>The member's value, or <see langword="null"/> when it does not read as a number.</returns>
    /// <example>
    /// <code>
    /// query.Where(p =&gt; JsonMember.Number(p.FieldValues, key) &gt;= from)
    ///     .OrderBy(p =&gt; JsonMember.Number(p.FieldValues, key) == null)
    ///     .ThenByDescending(p =&gt; JsonMember.Number(p.FieldValues, key));
    /// </code>
    /// </example>
    public static decimal? Number(string? json, string member) {
        return ReadText(json, member) is { } text && IsNumber(text)
            ? decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture)
            : null;
    }

    /// <summary>Reads a member as a date: a string <c>yyyy-MM-dd</c> that is a calendar date.</summary>
    /// <param name="json">The JSON text of an object: an entity's <see cref="string"/> property mapped to a <c>jsonb</c> column.</param>
    /// <param name="member">The name of one of the object's top-level members, compared by ordinal.</param>
    /// <returns>The member's date, or <see langword="null"/> when it does not read as one.</returns>
    /// <example>
    /// <code>
    /// query.Where(p =&gt; JsonMember.Date(p.FieldValues, key) &gt;= fromDate
    ///                 &amp;&amp; JsonMember.Date(p.FieldValues, key) &lt;= toDate);
    /// </code>
    /// </example>
    public static DateOnly? Date(string? json, string member) {
        return ReadText(json, member) is { } text
               && DatePattern().IsMatch(text)
               && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                   out var date)
            ? date
            : null;
    }

    /// <summary>Reads a member as a Boolean: a JSON Boolean, or the string <c>true</c> or <c>false</c>.</summary>
    /// <param name="json">The JSON text of an object: an entity's <see cref="string"/> property mapped to a <c>jsonb</c> column.</param>
    /// <param name="member">The name of one of the object's top-level members, compared by ordinal.</param>
    /// <returns>The member's value, or <see langword="null"/> when it is neither <c>true</c> nor <c>false</c>.</returns>
    /// <example>
    /// <code>
    /// query.Where(p =&gt; JsonMember.Boolean(p.FieldValues, "listed") == true);
    /// </code>
    /// </example>
    public static bool? Boolean(string? json, string member) {
        return ReadText(json, member) switch {
            "true" => true,
            "false" => false,
            _ => null
        };
    }

    /// <summary>
    /// The member's text as <c>jsonb_extract_path_text</c> prints it for a scalar, or <see langword="null"/>: the one
    /// reading the four methods build on, as their translations build on that function.
    /// </summary>
    private static string? ReadText(string? json, string member) {
        // A null member reads as nothing, as the SQL does for a NULL parameter.
        if (json is null || member is null) return null;

        try {
            using var document = JsonDocument.Parse(json, DocumentOptions);
            var root = document.RootElement;
            // TryGetProperty answers the last of repeated names, which is the one jsonb keeps.
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(member, out var value)) return null;

            return value.ValueKind switch {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => NumericText(value.GetRawText()),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null
            };
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException) {
            // Not JSON (JsonException), text that is not valid UTF-16 (ArgumentException), or a string member that
            // escapes an unpaired surrogate (InvalidOperationException): none of them is a value, and PostgreSQL stores
            // none of them in a jsonb column.
            return null;
        }
    }

    private static bool IsNumber(string text) {
        if (!NumberPattern().IsMatch(text)) return false;

        var digits = 0;
        foreach (var character in text) {
            if (char.IsAsciiDigit(character)) digits++;
        }

        return digits <= MaxNumberDigits;
    }

    /// <summary>
    /// The text PostgreSQL prints for a JSON number, which <c>jsonb</c> stores as <c>numeric</c>: no exponent, the scale
    /// of the written fraction less the exponent (never below zero), no minus sign on zero. <c>1.50E1</c> is <c>15.0</c>,
    /// <c>123e-5</c> is <c>0.00123</c>, <c>-0</c> is <c>0</c>.
    /// </summary>
    /// <param name="raw">A number as JSON writes it, which the parser has already checked.</param>
    internal static string? NumericText(string raw) {
        var span = raw.AsSpan();
        var negative = span[0] == '-';
        if (negative) span = span[1..];

        var exponent = 0;
        var exponentAt = span.IndexOfAny('e', 'E');
        if (exponentAt >= 0) {
            if (!int.TryParse(span[(exponentAt + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                    out exponent))
                return null;

            span = span[..exponentAt];
        }

        var pointAt = span.IndexOf('.');
        var integerPart = pointAt < 0 ? span : span[..pointAt];
        var fractionPart = pointAt < 0 ? [] : span[(pointAt + 1)..];

        // The value is digits × 10^shift, written with `scale` digits after the point.
        var shift = (long)exponent - fractionPart.Length;
        var scale = shift < 0 ? -shift : 0;
        var digitCount = integerPart.Length + fractionPart.Length;
        if (scale > MaxNumericFractionDigits || digitCount + Math.Max(shift, 0) - scale > MaxNumericIntegerDigits)
            return null;

        var digits = new StringBuilder(digitCount + (int)Math.Max(shift, 0) + 2);
        digits.Append(integerPart).Append(fractionPart);
        if (shift > 0) digits.Append('0', (int)shift);
        // At least one digit before the point.
        if (digits.Length <= scale) digits.Insert(0, "0", (int)(scale - digits.Length + 1));

        var integerLength = digits.Length - (int)scale;
        var leadingZeros = 0;
        while (leadingZeros < integerLength - 1 && digits[leadingZeros] == '0') leadingZeros++;
        digits.Remove(0, leadingZeros);
        if (scale > 0) digits.Insert(digits.Length - (int)scale, '.');

        var isZero = true;
        foreach (var chunk in digits.GetChunks()) {
            if (chunk.Span.ContainsAnyExcept('0', '.')) {
                isZero = false;
                break;
            }
        }

        if (negative && !isZero) digits.Insert(0, '-');
        return digits.ToString();
    }

    [GeneratedRegex(@"^[+-]?[0-9]+(\.[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DatePattern();
}
