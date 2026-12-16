using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;

namespace Elarion.Schema;

/// <summary>
/// The request schema of an <c>[HttpEndpoint]</c> handler that is not on the operation wire (ADR-0214). It is the schema
/// an operation's request has, with the differences of the wire: a member may be a form file, and a value that travels
/// outside the JSON body is read by its C# form.
/// </summary>
internal static class HttpEndpointSchemas {
    private const string FormFileTypeName = "Microsoft.AspNetCore.Http.IFormFile";
    private const string FormFileCollectionTypeName = "Microsoft.AspNetCore.Http.IFormFileCollection";

    /// <summary>
    /// The options request schemas are read with. A member-wise bound request is never JSON, so no source-generated
    /// context needs to list it or its files: the reflection resolver closes the chain, and a form file, whose type this
    /// package does not reference, is opaque to the exporter.
    /// </summary>
    [RequiresUnreferencedCode(OperationSchemaExporter.SchemaReflectionMessage)]
    [RequiresDynamicCode(OperationSchemaExporter.SchemaReflectionMessage)]
    public static JsonSerializerOptions CreateOptions(JsonSerializerOptions options) {
        var endpointOptions = new JsonSerializerOptions(options);
        endpointOptions.Converters.Add(new FormFileConverterFactory());
        endpointOptions.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        return endpointOptions;
    }

    /// <summary>
    /// The <c>bindings</c> of a member-wise bound request: each member by its name in the params schema, with where it
    /// travels and under which name. Adjusts the schema of the members that do not travel as JSON.
    /// </summary>
    [RequiresUnreferencedCode(OperationSchemaExporter.SchemaReflectionMessage)]
    [RequiresDynamicCode(OperationSchemaExporter.SchemaReflectionMessage)]
    public static JsonObject BuildBindings(
        HttpEndpointContract endpoint, JsonNode requestSchema, JsonSerializerOptions options) {
        var bindings = new JsonObject();
        var properties = (requestSchema as JsonObject)?["properties"] as JsonObject;
        foreach (var member in endpoint.Members) {
            var property = options.GetTypeInfo(endpoint.RequestType).Properties
                .FirstOrDefault(p => p.AttributeProvider is MemberInfo info && info.Name.Equals(member.Member, StringComparison.OrdinalIgnoreCase));
            // A member the serializer ignores has no name in the params: a client cannot send it, and the server binds
            // it as missing.
            if (property is null || properties?[property.Name] is not { } schema)
                continue;

            if (member.Source != HttpMemberSource.Body)
                properties[property.Name] = ValueSchema(property.PropertyType, schema);
            bindings[property.Name] = new JsonObject {
                ["in"] = JsonNamingPolicy.CamelCase.ConvertName(member.Source.ToString()),
                ["name"] = member.Name
            };
        }

        return bindings;
    }

    private static JsonNode ValueSchema(Type type, JsonNode schema) {
        if (type.FullName == FormFileTypeName)
            return Annotated(OperationSchemaExporter.FileNode(), schema);
        if (type.FullName == FormFileCollectionTypeName)
            return Annotated(
                new JsonObject { ["type"] = "array", ["items"] = OperationSchemaExporter.FileNode() }, schema);

        // The binder parses an enum by its C# name, whatever the JSON form of the enum is.
        if (schema.DeepClone() is not JsonObject node)
            return schema.DeepClone();
        if (EnumType(type) is { } enumType)
            return EnumNode(node, enumType);
        if (type.IsArray && EnumType(type.GetElementType()!) is { } elementType && node["items"] is JsonObject items)
            node["items"] = EnumNode((JsonObject)items.DeepClone(), elementType);

        return node;
    }

    private static Type? EnumType(Type type) {
        var value = Nullable.GetUnderlyingType(type) ?? type;
        return value.IsEnum ? value : null;
    }

    private static JsonObject EnumNode(JsonObject node, Type enumType) {
        var nullable = node["type"] is JsonArray types && types.Any(static type => type?.GetValue<string>() == "null")
                       || node["enum"] is JsonArray old && old.Any(static value => value is null);
        node.Remove("type");
        var values = new JsonArray(Enum.GetNames(enumType).Select(static name => (JsonNode?)JsonValue.Create(name)).ToArray());
        if (nullable) values.Add((JsonNode?)null);
        node["enum"] = values;
        return node;
    }

    private static JsonObject Annotated(JsonObject node, JsonNode schema) {
        // A file without annotations exports as the schema "true".
        if (schema is JsonObject annotated && annotated["description"] is { } description) node["description"] = description.DeepClone();
        return node;
    }

    // A form file exports as "anything" and is replaced by name; its interface members must never be walked.
    private sealed class FormFileConverterFactory : JsonConverterFactory {
        public override bool CanConvert(Type typeToConvert) {
            return typeToConvert.FullName is FormFileTypeName or FormFileCollectionTypeName;
        }

        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reached only through the build-time schema export, which declares the requirement.")]
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reached only through the build-time schema export, which declares the requirement.")]
        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) {
            return (JsonConverter)Activator.CreateInstance(typeof(OpaqueConverter<>).MakeGenericType(typeToConvert))!;
        }
    }

    private sealed class OpaqueConverter<T> : JsonConverter<T> {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
            throw new NotSupportedException($"{typeToConvert} is a form file; it has no JSON form.");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) {
            throw new NotSupportedException($"{typeof(T)} is a form file; it has no JSON form.");
        }
    }
}
