using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Validation;
using Elarion.Schema;
using Elarion.Schema.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Schema;

/// <summary>
/// The table of spec 0161, FR-001 (SC-001): each row is a change between two C# types, which go through the exporter and
/// the comparer in all five positions. Where the application reads the payload, the test also reads the JSON of the released
/// type as the current one, so that a cell says what the serializer does.
/// </summary>
public sealed class ContractRulesTests {
    private static readonly JsonSerializerOptions Options = CreateOptions();

    /// <summary>One row: what is expected in params, in a row, in an answer, from an outsider and to an outsider.</summary>
    /// <param name="Name">The change, as the table names it.</param>
    /// <param name="Expected">Five letters: <c>.</c> is fine, <c>n</c> a note, <c>B</c> a break.</param>
    private sealed record Row(string Name, string Expected, Type Released, Type Current) {
        /// <summary>A value of the released type, for the reader; without one the reader is not asked.</summary>
        public object? Sample { get; init; }

        public ContractTraits Traits { get; init; }
    }

    private static readonly Row[] Table = [
        new("Add a nullable member", ".....", typeof(Plain), typeof(WithNote)) { Sample = new Plain(1) },
        new("Add a nullable member inside a durable object's state", ".n...", typeof(Nested<Plain>), typeof(Nested<WithNote>)) {
            Sample = new Nested<Plain>(new Plain(1)), Traits = ContractTraits.CannotWait | ContractTraits.ObjectState
        },
        // Its first level is the state, where an old node keeps the member, and further in it is lost.
        new("Add a nullable member to a durable object's state that holds itself", ".n...", typeof(Tree), typeof(TreeWithNote)) {
            Sample = new Tree([new Tree([])]), Traits = ContractTraits.CannotWait | ContractTraits.ObjectState
        },
        new("Add a nullable member inside a setting", ".....", typeof(Nested<Plain>), typeof(Nested<WithNote>)) {
            Sample = new Nested<Plain>(new Plain(1)), Traits = ContractTraits.CannotWait
        },
        new("Add a member with a default", ".....", typeof(Plain), typeof(WithDefault)) { Sample = new Plain(1) },
        new("Add a member with a default to an idempotent command", "n....", typeof(Plain), typeof(WithDefault)) {
            Sample = new Plain(1), Traits = ContractTraits.Idempotent
        },
        new("Add a parameter without a default", "BB.B.", typeof(Plain), typeof(WithParameter)) { Sample = new Plain(1) },
        new("Add a required member", "BB.B.", typeof(Plain), typeof(WithRequired)) { Sample = new Plain(1) },
        new("Add a member the reader fills in", "nn.n.", typeof(Plain), typeof(WithFilled)) { Sample = new Plain(1) },
        new("Remove a member", "BBBBB", typeof(WithParameter), typeof(Plain)) { Sample = new WithParameter(1, "a") },
        new("Remove a member that could be missing", "BBnBB", typeof(WithNote), typeof(Plain)) { Sample = new WithNote(1, "a") },
        new("Rename a member", "BBBBB", typeof(WithParameter), typeof(Renamed)) { Sample = new WithParameter(1, "a") },
        new("Rename a property and keep its name on the wire", ".....", typeof(WithParameter), typeof(RenamedOnly)) {
            Sample = new WithParameter(1, "a")
        },
        new("Make an optional member required", "BB.B.", typeof(WithNote), typeof(WithRequiredNote)) { Sample = new WithNote(1, null) },
        new("Make a required member optional", "..B.B", typeof(WithParameter), typeof(WithName)) { Sample = new WithParameter(1, "a") },
        new("Change the type of a member", "BBBBB", typeof(Value<string>), typeof(Value<bool>)) { Sample = new Value<string>("a") },
        new("Change a member to a list of it", "BBBBB", typeof(Value<string>), typeof(Value<string[]>)) { Sample = new Value<string>("a") },
        new("Change a text to an id", "BB.B.", typeof(Value<string>), typeof(Value<Guid>)) { Sample = new Value<string>("a") },
        new("Whole number to number", "....B", typeof(Value<int>), typeof(Value<decimal>)) { Sample = new Value<int>(3) },
        new("Number to whole number", "BB.B.", typeof(Value<decimal>), typeof(Value<int>)) { Sample = new Value<decimal>(1.5m) },
        new("long to int", "nB.B.", typeof(Value<long>), typeof(Value<int>)) { Sample = new Value<long>(5_000_000_000) },
        new("int to long", "....n", typeof(Value<int>), typeof(Value<long>)) { Sample = new Value<int>(3) },
        new("Add an enum value", "..n.B", typeof(Value<Two>), typeof(Value<Three>)) { Sample = new Value<Two>(Two.A) },
        new("Add an enum value to a state or a setting", ".nn.B", typeof(Value<Two>), typeof(Value<Three>)) {
            Sample = new Value<Two>(Two.A), Traits = ContractTraits.CannotWait
        },
        new("Remove an enum value", "BB.B.", typeof(Value<Three>), typeof(Value<Two>)) { Sample = new Value<Three>(Three.C) },
        new("Add an allowed value", "..n.B", typeof(Allowed), typeof(AllowedMore)),
        new("Add a kind", "..n.B", typeof(Value<OneKind>), typeof(Value<TwoKinds>)) { Sample = new Value<OneKind>(new OneKind.Mail("a")) },
        new("Remove a kind", "BB.B.", typeof(Value<TwoKinds>), typeof(Value<OneKind>)) { Sample = new Value<TwoKinds>(new TwoKinds.Call(1)) },
        new("Add a required member to a kind", "BB.B.", typeof(Value<TwoKinds>), typeof(Value<StricterKinds>)) {
            Sample = new Value<TwoKinds>(new TwoKinds.Call(1))
        },
        new("Validate a length more strictly", "n..B.", typeof(Length20), typeof(Length10)),
        new("Validate a length less strictly", "....B", typeof(Length10), typeof(Length20)),
        new("Validate a payload that is validated when it is handled", "nB.B.", typeof(Length20), typeof(Length10)) {
            Traits = ContractTraits.Validated
        },
        new("Validate a range more strictly", "n..B.", typeof(Range1To9), typeof(Range2To8)),
        new("Validate a range less strictly", "....B", typeof(Range2To8), typeof(Range1To9)),
        new("Ask for an e-mail address", "n..B.", typeof(Text), typeof(Mail)),
        new("No longer ask for an e-mail address", "..n.B", typeof(Mail), typeof(Text)),
        new("Add a pattern", "n..B.", typeof(Text), typeof(Pattern)),
        new("Ask for fewer decimal places", "n..B.", typeof(Places4), typeof(Places2)),
        new("Allow more decimal places", "....B", typeof(Places2), typeof(Places4)),
        new("Change a default", "nn.n.", typeof(WithDefault), typeof(WithOtherDefault)),
        new("Change the order of the members", ".....", typeof(WithParameter), typeof(OtherOrder)) { Sample = new WithParameter(1, "a") },
        new("Change the order of the members of an idempotent command", "n....", typeof(WithParameter), typeof(OtherOrder)) {
            Sample = new WithParameter(1, "a"), Traits = ContractTraits.Idempotent
        },
        new("Change a description", ".....", typeof(Described), typeof(DescribedAnew)) { Sample = new Described("a") },
        new("Add a case to a union without a discriminator", "BBBBB", typeof(Value<MailOrCall>), typeof(Value<MailCallOrVisit>)),
        new("Remove a case of a union without a discriminator", "BB.B.", typeof(Value<MailCallOrVisit>), typeof(Value<MailOrCall>)),
        new("Make a member of such a case optional", "BBBBB", typeof(Value<MailOrCall>), typeof(Value<LooseMailOrCall>)),
        new("Give such a case a member another case has", "BBBBB", typeof(Value<MailOrCall>), typeof(Value<LetterWithNumberOrCall>)),
        new("Give such a case a member no other case has", ".....", typeof(Value<MailOrCall>), typeof(Value<LetterWithNoteOrCall>)),
        new("Remove a value of an enum that is written as a number", "BB.B.", typeof(Value<ThreeNumbers>), typeof(Value<TwoNumbers>)) {
            Sample = new Value<ThreeNumbers>(ThreeNumbers.C)
        },
        new("Remove a flag of an enum that is written as a number", "BB.B.", typeof(Value<ThreeFlags>), typeof(Value<TwoFlags>)) {
            Sample = new Value<ThreeFlags>(ThreeFlags.A | ThreeFlags.C)
        },
        new("Remove the name of a combination of flags", ".....", typeof(Value<NamedFlags>), typeof(Value<TwoFlags>)) {
            Sample = new Value<NamedFlags>(NamedFlags.Both)
        },
        new("Change a list of numbers to one of texts", "BBBBB", typeof(Value<int[]>), typeof(Value<string[]>)) { Sample = new Value<int[]>([1]) },
        new("Change a dictionary to an object", "BBBBB", typeof(Value<Dictionary<string, int>>), typeof(Value<Plain>)),
        new("Change a recursive type below the first level", "BB.B.", typeof(Tree), typeof(TreeWithName))
    ];

    public static TheoryData<string> Rows => [.. Table.Select(static row => row.Name)];

    [Theory]
    [MemberData(nameof(Rows))]
    public void Spec0161_FR001_EachCell_IsJudgedAsTheTableSays(string name) {
        var row = Table.Single(row => row.Name == name);
        var actual = string.Concat(Enum.GetValues<ContractPosition>().Select(position => Letter(Judge(row, position))));

        actual.Should().Be(row.Expected);
    }

    // A cell that is fine or a note where the application reads: the reader takes the JSON of the last release, and every
    // value it held is there. A break: the reader refuses it, or loses something.
    [Theory]
    [MemberData(nameof(Rows))]
    public void Spec0161_FR001_WhereTheApplicationReads_TheSerializerDoesWhatTheCellSays(string name) {
        var row = Table.Single(row => row.Name == name);
        if (row.Sample is not { } sample) return;

        var released = JsonSerializer.SerializeToNode(sample, row.Released, Options)!;
        var survives = Survives(released, row.Current);

        survives.Should().Be(row.Expected[(int)ContractPosition.Stored] != 'B', "the JSON was {0}", released.ToJsonString());
    }

    private static bool Survives(JsonNode released, Type current) {
        try {
            var read = JsonSerializer.Deserialize(released, current, Options);
            return Contains(JsonSerializer.SerializeToNode(read, current, Options), released);
        }
        catch (JsonException) {
            return false;
        }
    }

    private static bool Contains(JsonNode? now, JsonNode? before) {
        return (now, before) switch {
            (JsonObject a, JsonObject b) => b.All(entry => Contains(a[entry.Key], entry.Value)),
            (JsonArray a, JsonArray b) => a.Count == b.Count && a.Zip(b).All(static pair => Contains(pair.First, pair.Second)),
            _ => JsonNode.DeepEquals(now, before)
        };
    }

    private static ContractLevel Judge(Row row, ContractPosition position) {
        var direction = ContractRules.Reads(position) ? SchemaDirection.Request : SchemaDirection.Response;
        var findings = new List<ContractFinding>();
        SchemaComparer.Compare(
            OperationSchemaExporter.BuildPayloadSchema(row.Released, Options, direction),
            OperationSchemaExporter.BuildPayloadSchema(row.Current, Options, direction),
            position, "the payload", findings.Add, row.Traits);
        return findings.Select(static finding => finding.Level).DefaultIfEmpty(ContractLevel.Fine).Max();
    }

    private static char Letter(ContractLevel level) {
        return level switch { ContractLevel.Fine => '.', ContractLevel.Note => 'n', _ => 'B' };
    }

    private static JsonSerializerOptions CreateOptions() {
        var services = new ServiceCollection();
        services.AddElarionJson();
        services.ConfigureElarionJson(static options => options.EnableReflectionFallback = true);
        return services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>().Options;
    }

    public sealed record Plain(int Id);

    public sealed record WithNote(int Id, string? Name);

    public sealed record WithName(int Id, string? Name);

    public sealed record WithRequiredNote(int Id, string Name);

    public sealed record WithDefault(int Id, string Name = "a");

    public sealed record WithOtherDefault(int Id, string Name = "b");

    public sealed record WithParameter(int Id, string Name);

    public sealed record OtherOrder(string Name, int Id);

    public sealed record WithRequired(int Id) {
        public required string Name { get; init; }
    }

    public sealed record WithFilled(int Id) {
        public int Count { get; init; }
    }

    public sealed record Renamed(int Id, string Title);

    public sealed record RenamedOnly(int Id, [property: JsonPropertyName("name")] string Title);

    public sealed record Value<T>(T Item);

    public sealed record Nested<T>(T Inner);

    [JsonConverter(typeof(JsonStringEnumConverter<Two>))]
    public enum Two { A, B }

    [JsonConverter(typeof(JsonStringEnumConverter<Three>))]
    public enum Three { A, B, C }

    public sealed record Allowed([property: AllowedValues("a", "b")] string Name);

    public sealed record AllowedMore([property: AllowedValues("a", "b", "c")] string Name);

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Mail), "mail")]
    public abstract record OneKind {
        public sealed record Mail(string To) : OneKind;
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Mail), "mail")]
    [JsonDerivedType(typeof(Call), "call")]
    public abstract record TwoKinds {
        public sealed record Mail(string To) : TwoKinds;

        public sealed record Call(int Number) : TwoKinds;
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
    [JsonDerivedType(typeof(Mail), "mail")]
    [JsonDerivedType(typeof(Call), "call")]
    public abstract record StricterKinds {
        public sealed record Mail(string To) : StricterKinds;

        public sealed record Call(int Number, int Prefix) : StricterKinds;
    }

    public sealed record Letter1(string To, string Subject);

    public sealed record LooseLetter(string To, string? Subject);

    public sealed record PhoneCall(int Number);

    public sealed record Visit(DateOnly Day);

    public union MailOrCall(Letter1, PhoneCall);

    public union MailCallOrVisit(Letter1, PhoneCall, Visit);

    public union LooseMailOrCall(LooseLetter, PhoneCall);

    public sealed record LetterWithNumber(string To, string Subject, int? Number = null);

    public union LetterWithNumberOrCall(LetterWithNumber, PhoneCall);

    public sealed record LetterWithNote(string To, string Subject, string? Note = null);

    public union LetterWithNoteOrCall(LetterWithNote, PhoneCall);

    public enum TwoNumbers { A, B }

    public enum ThreeNumbers { A, B, C }

    [Flags]
    public enum TwoFlags { None = 0, A = 1, B = 2 }

    [Flags]
    public enum ThreeFlags { None = 0, A = 1, B = 2, C = 4 }

    [Flags]
    public enum NamedFlags { None = 0, A = 1, B = 2, Both = 3 }

    public sealed record Text(string Name);

    public sealed record Length20([property: StringLength(20)] string Name);

    public sealed record Length10([property: StringLength(10)] string Name);

    public sealed record Range1To9([property: Range(1, 9)] int Name);

    public sealed record Range2To8([property: Range(2, 8)] int Name);

    public sealed record Mail([property: EmailAddress] string Name);

    public sealed record Pattern([property: RegularExpression("[a-z]+")] string Name);

    public sealed record Places4([property: MaxDecimalPlaces(4)] decimal Name);

    public sealed record Places2([property: MaxDecimalPlaces(2)] decimal Name);

    public sealed record Described([property: System.ComponentModel.Description("Before.")] string Name);

    public sealed record DescribedAnew([property: System.ComponentModel.Description("After.")] string Name);

    public sealed record Tree(IReadOnlyList<Tree> Children);

    public sealed record TreeWithName(IReadOnlyList<TreeWithName> Children, string Name);

    public sealed record TreeWithNote(IReadOnlyList<TreeWithNote> Children, string? Note = null);
}
