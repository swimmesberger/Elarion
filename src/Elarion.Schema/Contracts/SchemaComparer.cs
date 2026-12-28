using System.Globalization;
using System.Text.Json.Nodes;

namespace Elarion.Schema.Contracts;

/// <summary>
/// Walks two JSON Schemas of one payload, the released and the current one, and reports what differs as rows of
/// <see cref="ContractRules"/>. It judges nothing itself, except which row a difference is where that depends on who reads.
/// </summary>
internal sealed class SchemaComparer {
    private readonly JsonNode _releasedRoot;
    private readonly JsonNode _currentRoot;
    private readonly ContractPosition _position;
    private readonly string _place;
    private readonly Action<ContractFinding> _report;
    // A type is compared once, where it is reached first: a recursive one ends, and a shared one is reported once.
    private readonly HashSet<(JsonObject Released, JsonObject Current)> _visited = [];
    // Whether the state of a durable object was met again inside itself.
    private bool _stateInsideItself;

    // Formats the serializer itself reads, and not only the validation: a text in another format does not become the value.
    private static readonly HashSet<string> TypeFormats = ["uuid", "date", "time", "date-time", "duration"];

    private static readonly Dictionary<string, (decimal Minimum, decimal Maximum)> Integers = new(StringComparer.Ordinal) {
        ["uint8"] = (byte.MinValue, byte.MaxValue), ["int8"] = (sbyte.MinValue, sbyte.MaxValue),
        ["int16"] = (short.MinValue, short.MaxValue), ["uint16"] = (ushort.MinValue, ushort.MaxValue),
        ["int32"] = (int.MinValue, int.MaxValue), ["uint32"] = (uint.MinValue, uint.MaxValue),
        ["int64"] = (long.MinValue, long.MaxValue), ["uint64"] = (ulong.MinValue, ulong.MaxValue)
    };

    // Limits a larger value of which allows more, and the ones a larger value of which allows less.
    private static readonly string[] Maxima = ["maximum", "exclusiveMaximum", "maxLength", "maxItems", "maxProperties", "x-elarion-max-bytes"];
    private static readonly string[] Minima = ["minimum", "exclusiveMinimum", "minLength", "minItems", "minProperties"];
    // Lists of what is allowed; without the keyword, everything is.
    private static readonly string[] AllowedLists = ["x-elarion-content-types", "x-elarion-file-extensions"];

    // Keywords the walk reads, and those that are words for a person (FR-003).
    private static readonly HashSet<string> Known = [
        "type", "enum", "const", "nullable", "anyOf", "oneOf", "allOf", "$ref", "properties", "required", "items", "additionalProperties",
        "format", "pattern", "multipleOf", "default", "x-elarion-file", "x-elarion-upload", OperationSchemaExporter.ReaderFillsKeyword,
        OperationSchemaExporter.EnumNumbersKeyword, .. Maxima, .. Minima, .. AllowedLists,
        "discriminator", "title", "description", "example", "examples", "$comment", "$schema", "$id", "$defs", "definitions",
        "x-elarion-error-messages"
    ];

    private SchemaComparer(
        JsonNode releasedRoot, JsonNode currentRoot, ContractPosition position, string place, Action<ContractFinding> report) {
        _releasedRoot = releasedRoot;
        _currentRoot = currentRoot;
        _position = position;
        _place = place;
        _report = report;
    }

    /// <summary>Compares two schemas; references are read from the two roots, which are the schemas or their documents.</summary>
    public static void Compare(
        JsonNode? released, JsonNode? current, ContractPosition position, string place, Action<ContractFinding> report,
        ContractTraits traits = ContractTraits.None, string path = "", JsonNode? releasedRoot = null, JsonNode? currentRoot = null) {
        if (released is null || current is null) return;
        if (releasedRoot is null && currentRoot is null && JsonNode.DeepEquals(released, current)) return;

        var comparer = new SchemaComparer(releasedRoot ?? released, currentRoot ?? current, position, place, report);
        comparer.CompareNodes(released, current, path, traits);
    }

    /// <summary>A copy of a schema that allows what only the validation refuses; the types stay.</summary>
    public static JsonNode? WithoutRules(JsonNode? node) {
        if (node is not JsonObject schema) return node?.DeepClone();

        var copy = new JsonObject();
        foreach (var (keyword, value) in schema)
            if (keyword is "pattern" or "multipleOf" || Maxima.Contains(keyword) || Minima.Contains(keyword) || AllowedLists.Contains(keyword)
                || (keyword == "format" && SchemaShape.Text(value) is { } format && !TypeFormats.Contains(format) && !Integers.ContainsKey(format)))
                continue;
            else
                copy[keyword] = value switch {
                    JsonObject children when keyword is "properties" or "$defs" or "definitions" =>
                        new JsonObject(children.Select(static child => KeyValuePair.Create(child.Key, WithoutRules(child.Value)))),
                    JsonArray cases when keyword is "anyOf" or "oneOf" or "allOf" => new JsonArray([.. cases.Select(WithoutRules)]),
                    JsonObject when keyword is "items" or "additionalProperties" => WithoutRules(value),
                    _ => value?.DeepClone()
                };

        return copy;
    }

    private bool Reads => ContractRules.Reads(_position);

    private void Report(ContractChangeKind kind, string path, ContractTraits traits, string detail = "") {
        _report(new ContractFinding {
            Kind = kind, Position = _position, Traits = traits, Place = _place, Path = path, Detail = detail
        });
    }

    private void CompareNodes(JsonNode? releasedNode, JsonNode? currentNode, string path, ContractTraits traits) {
        var released = SchemaShape.Of(releasedNode, _releasedRoot);
        var current = SchemaShape.Of(currentNode, _currentRoot);
        CompareNull(released, current, path, traits);
        CompareShapes(released, current, path, traits);
    }

    private void CompareNull(SchemaShape released, SchemaShape current, string path, ContractTraits traits) {
        if (released.Nullable && !current.Nullable) Report(ContractChangeKind.NullNoLongerRead, path, traits);
        if (!released.Nullable && current.Nullable) Report(ContractChangeKind.MayBeNull, path, traits);
    }

    private void CompareShapes(SchemaShape released, SchemaShape current, string path, ContractTraits traits) {
        if (!_visited.Add((released.Source, current.Source))) {
            CompareStateInsideItself(released, current, path, traits);
            return;
        }

        if (released.Cases is not null || current.Cases is not null) {
            CompareCases(released, current, path, traits);
            return;
        }

        if (!CompareTypes(released, current, path, traits)) return;

        CompareValues(released, current, path, traits);
        CompareFormat(released, current, path, traits);
        CompareLimits(released.Node, current.Node, path, traits);
        CompareObject(released, current, path, traits);
        if (released.Node["items"] is { } releasedItems && current.Node["items"] is { } currentItems)
            CompareNodes(releasedItems, currentItems, path + "[]", traits);

        foreach (var keyword in released.Node.Select(static entry => entry.Key).Union(current.Node.Select(static entry => entry.Key)))
            if (!Known.Contains(keyword) && !JsonNode.DeepEquals(released.Node[keyword], current.Node[keyword]))
                Report(ContractChangeKind.Other, path, traits, keyword);
    }

    // A tree is compared at its first level, where an old node keeps what it does not know. Below, it loses that.
    private void CompareStateInsideItself(SchemaShape released, SchemaShape current, string path, ContractTraits traits) {
        if ((traits & ContractTraits.ObjectState) == 0 || _stateInsideItself || released.Source != SchemaShape.Of(_releasedRoot, _releasedRoot).Source)
            return;

        _stateInsideItself = true;
        var required = current.Names("required");
        foreach (var (name, _) in current.Properties ?? [])
            if (released.Properties?.ContainsKey(name) != true && !required.Contains(name))
                Report(ContractChangeKind.MemberAdded, $"{path}.{name}", traits | ContractTraits.InsideState);
    }

    // Whether the walk goes on: below another type nothing can be compared.
    private bool CompareTypes(SchemaShape released, SchemaShape current, string path, ContractTraits traits) {
        // A file and the reference of an uploaded file are types of their own, which the JSON type does not tell.
        foreach (var marker in (ReadOnlySpan<string>)["x-elarion-file", "x-elarion-upload"])
            if (released.Node.ContainsKey(marker) != current.Node.ContainsKey(marker)) {
                Report(ContractChangeKind.TypeChanged, path, traits, $"{TypeName(released)} to {TypeName(current)}");
                return false;
            }

        // An object with named members and a dictionary are both "object" and have nothing in common.
        if (IsDictionary(released) != IsDictionary(current) && released.Types is ["object"] && current.Types is ["object"]) {
            Report(ContractChangeKind.TypeChanged, path, traits, $"{TypeName(released)} to {TypeName(current)}");
            return false;
        }

        var wider = Covers(current, released);
        var narrower = Covers(released, current);
        if (wider && narrower) return true;

        var numbersOnly = released.Types.Concat(current.Types).All(static type => type is "integer" or "number")
                          && released.Types.Count == 1 && current.Types.Count == 1;
        Report((wider, narrower) switch {
            (true, _) => numbersOnly ? ContractChangeKind.IntegerToNumber : ContractChangeKind.TypeWidened,
            (_, true) => numbersOnly ? ContractChangeKind.NumberToInteger : ContractChangeKind.TypeNarrowed,
            _ => ContractChangeKind.TypeChanged
        }, path, traits, $"{TypeName(released)} to {TypeName(current)}");
        return false;
    }

    // Whether every value of the types of one is a value of the types of the other; a whole number is a number.
    private static bool Covers(SchemaShape wide, SchemaShape narrow) {
        if (wide.Types.Count == 0) return true;

        return narrow.Types.Count > 0
               && narrow.Types.All(type => wide.Types.Contains(type) || (type == "integer" && wide.Types.Contains("number")));
    }

    private static bool IsDictionary(SchemaShape shape) {
        return shape.Properties is null && shape.Node["additionalProperties"] is JsonObject;
    }

    private static string TypeName(SchemaShape shape) {
        if (shape.Node.ContainsKey("x-elarion-file")) return "file";
        if (shape.Node.ContainsKey("x-elarion-upload")) return "uploaded file";
        if (IsDictionary(shape)) return "dictionary";

        return shape.Types.Count == 0 ? "any" : string.Join(" or ", shape.Types);
    }

    private void CompareValues(SchemaShape released, SchemaShape current, string path, ContractTraits traits) {
        if (released.Values is null && current.Values is null) return;

        if (released.Values is null) {
            Report(ContractChangeKind.EnumValueRemoved, path, traits, "every value but " + string.Join(", ", current.Values!.Select(Show)));
            return;
        }

        if (current.Values is null) {
            Report(ContractChangeKind.EnumValueAdded, path, traits, "any value");
            return;
        }

        foreach (var value in released.Values.Where(value => !current.Values.Any(other => JsonNode.DeepEquals(value, other))))
            Report(ContractChangeKind.EnumValueRemoved, path, traits, Show(value));
        foreach (var value in current.Values.Where(value => !released.Values.Any(other => JsonNode.DeepEquals(value, other))))
            Report(ContractChangeKind.EnumValueAdded, path, traits, Show(value));
    }

    private static string Show(JsonNode value) {
        return $"'{SchemaShape.Text(value) ?? value.ToJsonString()}'";
    }

    private void CompareFormat(SchemaShape released, SchemaShape current, string path, ContractTraits traits) {
        var before = SchemaShape.Text(released.Node["format"]);
        var now = SchemaShape.Text(current.Node["format"]);
        if (before == now) return;

        if (current.Types.Contains("integer")) {
            if (before is null || now is null || !Integers.TryGetValue(before, out var old) || !Integers.TryGetValue(now, out var size)) return;

            Report(size.Minimum <= old.Minimum && size.Maximum >= old.Maximum
                ? ContractChangeKind.IntegerWidened
                : ContractChangeKind.IntegerNarrowed, path, traits, $"{before} to {now}");
            return;
        }

        var change = $"{before ?? "any text"} to {now ?? "any text"}";
        if (!current.Types.Contains("string")) {
            Report(ContractChangeKind.Other, path, traits, "format");
            return;
        }

        if (!Reads) {
            // An old reader of this build's text: any text where it knew a format, or another format.
            if (before is not null) Report(ContractChangeKind.TextFormatChanged, path, traits, change);
            return;
        }

        // A day is read as a point in time as well.
        if (now is null || (before == "date" && now == "date-time")) return;

        Report(TypeFormats.Contains(now) ? ContractChangeKind.TypeNarrowed : ContractChangeKind.ValidationStricter, path, traits, change);
    }

    private void CompareLimits(JsonObject released, JsonObject current, string path, ContractTraits traits) {
        foreach (var keyword in Maxima) CompareLimit(keyword, 1);
        foreach (var keyword in Minima) CompareLimit(keyword, -1);

        foreach (var keyword in AllowedLists) {
            var before = List(released[keyword]);
            var now = List(current[keyword]);
            if (before is null && now is null) continue;

            if (before is null || (now is not null && !before.IsSubsetOf(now)))
                Report(ContractChangeKind.ValidationStricter, path, traits, keyword);
            if (now is null || (before is not null && !now.IsSubsetOf(before)))
                Report(ContractChangeKind.ValidationLooser, path, traits, keyword);
        }

        // Of two patterns nobody can say which allows more, so another one is both.
        CompareRule("pattern", static (_, _) => (true, true));
        CompareRule("multipleOf", static (before, now) => {
            var old = Number(before);
            var step = Number(now);
            return old is not > 0 || step is not > 0 ? (true, true) : (old % step != 0, step % old != 0);
        });

        if (!JsonNode.DeepEquals(released["default"], current["default"]) && released.ContainsKey("default"))
            Report(ContractChangeKind.DefaultChanged, path, traits,
                $"{released["default"]?.ToJsonString() ?? "null"} to {current["default"]?.ToJsonString() ?? "null"}");

        void CompareLimit(string keyword, int moreAllows) {
            var before = Number(released[keyword]);
            var now = Number(current[keyword]);
            if (before == now) return;

            var change = $"{keyword} {before?.ToString(CultureInfo.InvariantCulture) ?? "none"} to {now?.ToString(CultureInfo.InvariantCulture) ?? "none"}";
            var stricter = before is null || (now is not null && Math.Sign(now.Value.CompareTo(before.Value)) == -moreAllows);
            Report(stricter ? ContractChangeKind.ValidationStricter : ContractChangeKind.ValidationLooser, path, traits, change);
        }

        void CompareRule(string keyword, Func<JsonNode, JsonNode, (bool Stricter, bool Looser)> compare) {
            var before = released[keyword];
            var now = current[keyword];
            if (JsonNode.DeepEquals(before, now)) return;

            var (stricter, looser) = before is null ? (true, false) : now is null ? (false, true) : compare(before, now);
            if (stricter) Report(ContractChangeKind.ValidationStricter, path, traits, keyword);
            if (looser) Report(ContractChangeKind.ValidationLooser, path, traits, keyword);
        }
    }

    private static decimal? Number(JsonNode? node) {
        return node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.Number
                                       && decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    private static HashSet<string>? List(JsonNode? node) {
        return node is JsonArray values ? values.Select(SchemaShape.Text).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
    }

    private void CompareObject(SchemaShape released, SchemaShape current, string path, ContractTraits traits) {
        if (IsDictionary(released) && IsDictionary(current)) {
            CompareNodes(released.Node["additionalProperties"], current.Node["additionalProperties"], path + "{}", traits);
            return;
        }

        if (released.Node["additionalProperties"] is JsonValue || current.Node["additionalProperties"] is JsonValue)
            if (!JsonNode.DeepEquals(released.Node["additionalProperties"], current.Node["additionalProperties"]))
                Report(ContractChangeKind.Other, path, traits, "additionalProperties");

        var before = released.Properties ?? [];
        var now = current.Properties ?? [];
        var beforeRequired = released.Names("required");
        var nowRequired = current.Names("required");
        var filled = current.Names(OperationSchemaExporter.ReaderFillsKeyword);
        // Below the first level of a durable object's state an old node loses what it does not know (spec 0161, FR-001).
        var inside = path.Length > 0 && (traits & ContractTraits.ObjectState) != 0 ? traits | ContractTraits.InsideState : traits;

        foreach (var (name, schema) in before) {
            var member = path.Length == 0 ? name : $"{path}.{name}";
            if (!now.TryGetPropertyValue(name, out var currentSchema)) {
                Report(beforeRequired.Contains(name) ? ContractChangeKind.MemberRemoved : ContractChangeKind.OptionalMemberRemoved, member, inside);
                continue;
            }

            CompareMember(schema, currentSchema, member, traits,
                (beforeRequired.Contains(name), nowRequired.Contains(name)), filled.Contains(name));
        }

        foreach (var (name, schema) in now) {
            if (before.ContainsKey(name)) continue;

            var member = path.Length == 0 ? name : $"{path}.{name}";
            var shape = SchemaShape.Of(schema, _currentRoot);
            Report(nowRequired.Contains(name)
                ? filled.Contains(name) ? ContractChangeKind.MemberAddedFilled : ContractChangeKind.MemberAddedRequired
                : !shape.Nullable || shape.Node["default"] is not null
                    ? ContractChangeKind.MemberAddedWithDefault
                    : ContractChangeKind.MemberAdded, member, inside);
        }

        if ((traits & ContractTraits.Idempotent) == 0) return;

        var common = before.Select(static entry => entry.Key).Where(now.ContainsKey);
        if (!common.SequenceEqual(now.Select(static entry => entry.Key).Where(before.ContainsKey), StringComparer.Ordinal))
            Report(ContractChangeKind.MemberOrderChanged, path, traits);
    }

    private void CompareMember(
        JsonNode? releasedSchema, JsonNode? currentSchema, string path, ContractTraits traits, (bool Before, bool Now) required, bool filled) {
        var released = SchemaShape.Of(releasedSchema, _releasedRoot);
        var current = SchemaShape.Of(currentSchema, _currentRoot);
        switch (required) {
            case (false, true) when !filled:
                Report(ContractChangeKind.MemberBecameRequired, path, traits);
                break;
            case (false, true):
                Report(ContractChangeKind.MemberBecameFilled, path, traits);
                if (released.Nullable && !current.Nullable) Report(ContractChangeKind.NullNoLongerRead, path, traits);
                break;
            case (true, false):
                Report(ContractChangeKind.MemberBecameOptional, path, traits);
                break;
            default:
                CompareNull(released, current, path, traits);
                break;
        }

        CompareShapes(released, current, path, traits);
    }

    private void CompareCases(SchemaShape released, SchemaShape current, string path, ContractTraits traits) {
        var before = released.Cases ?? [released];
        var now = current.Cases ?? [current];
        // One side may be a single object that carries the constant already: its kinds are told by the other side's member.
        var kindsNow = now.Count > 1 ? KindsOf(current, now, _currentRoot) : null;
        var kindsBefore = KindsOf(released, before, _releasedRoot, kindsNow?.Member);
        kindsNow ??= KindsOf(current, now, _currentRoot, kindsBefore?.Member);

        if (kindsBefore is not null && kindsNow is not null) {
            if (kindsBefore.Value.Member != kindsNow.Value.Member) {
                Report(ContractChangeKind.TypeChanged, path, traits, $"kinds named by '{kindsBefore.Value.Member}' to kinds named by '{kindsNow.Value.Member}'");
                return;
            }

            foreach (var (kind, shape) in kindsBefore.Value.Cases)
                if (kindsNow.Value.Cases.TryGetValue(kind, out var other)) CompareShapes(shape, other, $"{path}({kind})", traits);
                else Report(ContractChangeKind.KindRemoved, path, traits, $"'{kind}'");
            foreach (var kind in kindsNow.Value.Cases.Keys.Where(kind => !kindsBefore.Value.Cases.ContainsKey(kind)))
                Report(ContractChangeKind.KindAdded, path, traits, $"'{kind}'");
            return;
        }

        if (kindsBefore is not null || kindsNow is not null) {
            Report(ContractChangeKind.TypeChanged, path, traits,
                kindsNow is not null ? "one shape to a union with a kind" : "a union with a kind to one without");
            return;
        }

        CompareUntaggedCases(before, now, path, traits);
    }

    // Cases without a name: the equal ones belong together, then the ones that share the most members.
    private void CompareUntaggedCases(IReadOnlyList<SchemaShape> before, IReadOnlyList<SchemaShape> now, string path, ContractTraits traits) {
        var open = now.ToList();
        var left = new List<SchemaShape>();
        foreach (var shape in before) {
            if (open.FirstOrDefault(other => JsonNode.DeepEquals(shape.Node, other.Node)) is not { } same) {
                left.Add(shape);
                continue;
            }

            // Equal as written: what a reference in it points to may still differ.
            open.Remove(same);
            CompareShapes(shape, same, path, traits | ContractTraits.InUntaggedCase);
        }

        foreach (var shape in left) {
            var closest = open.Where(other => Shared(shape, other) > 0).MaxBy(other => Shared(shape, other));
            if (closest is null) {
                Report(ContractChangeKind.CaseRemoved, path, traits, CaseName(shape));
                continue;
            }

            open.Remove(closest);
            // A member that told this case from another one tells it no longer. A required one is a break of its own where this
            // build reads.
            var required = closest.Names("required");
            foreach (var (name, _) in closest.Properties ?? [])
                if (shape.Properties?.ContainsKey(name) != true && !(Reads && required.Contains(name))
                                                                && before.Any(other => other.Properties?.ContainsKey(name) == true))
                    Report(ContractChangeKind.CaseMemberAdded, path.Length == 0 ? name : $"{path}.{name}", traits);
            CompareShapes(shape, closest, path, traits | ContractTraits.InUntaggedCase);
        }

        foreach (var shape in open) Report(ContractChangeKind.CaseAdded, path, traits, CaseName(shape));

        static double Shared(SchemaShape one, SchemaShape other) {
            if (one.Properties is not { Count: > 0 } a || other.Properties is not { Count: > 0 } b)
                return one.Properties is null && other.Properties is null && one.Types.SequenceEqual(other.Types) ? 1 : 0;

            var shared = a.Count(entry => b.ContainsKey(entry.Key));
            return shared / (double)(a.Count + b.Count - shared);
        }

        static string CaseName(SchemaShape shape) {
            return shape.Properties is { Count: > 0 } members
                ? "{ " + string.Join(", ", members.Select(static entry => entry.Key)) + " }"
                : TypeName(shape);
        }
    }

    // The cases by the constant one member has in each; null when no member tells them apart.
    private static (string Member, IReadOnlyDictionary<string, SchemaShape> Cases)? KindsOf(
        SchemaShape union, IReadOnlyList<SchemaShape> cases, JsonNode root, string? member = null) {
        var declared = member ?? SchemaShape.Text((union.Node["discriminator"] as JsonObject)?["propertyName"]);
        var candidates = declared is not null
            ? [declared]
            : cases[0].Properties?.Select(static entry => entry.Key).ToList() ?? [];
        foreach (var candidate in candidates) {
            var kinds = new Dictionary<string, SchemaShape>(StringComparer.Ordinal);
            if (cases.All(shape => shape.ConstantOf(candidate, root) is { } kind && kinds.TryAdd(kind, shape))) return (candidate, kinds);
        }

        return null;
    }
}
