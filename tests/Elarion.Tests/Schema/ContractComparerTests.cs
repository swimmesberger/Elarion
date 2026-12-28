using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Schema.Contracts;
using Xunit;

namespace Elarion.Tests.Schema;

/// <summary>
/// The rows of spec 0161, FR-001, that are about a contract and not about its payload, on written documents: operations,
/// endpoints, client events, session sections, the prefix, and HTTP APIs.
/// </summary>
public sealed class ContractComparerTests {
    [Theory]
    // The operation itself.
    [InlineData("""{ "a.b": {} }""", "{}", "B It is gone")]
    [InlineData("""{ "a.b": {} }""", """{ "a.b": {}, "a.c": {} }""", "")]
    [InlineData("""{ "a.b": {} }""", """{ "a.c": { "aliases": ["a.b"] } }""", "")]
    [InlineData("""{ "a.c": { "aliases": ["a.b"] } }""", """{ "a.c": {} }""", "n It no longer answers to its former name 'a.b'")]
    [InlineData("""{ "a.c": { "aliases": ["a.b"] } }""", """{ "a.d": { "aliases": ["a.c", "a.b"] } }""", "")]
    // Who may call.
    [InlineData("""{ "a.b": { "requires": { "authenticated": true } } }""",
        """{ "a.b": { "requires": { "authenticated": true, "permissions": ["x.read"] } } }""",
        "n The call asks for the permission 'x.read'")]
    [InlineData("""{ "a.b": { "requires": { "anonymous": true } } }""", """{ "a.b": { "requires": { "authenticated": true } } }""",
        "n The call asks for a sign-in")]
    [InlineData("""{ "a.b": { "requires": { "permissions": ["x.read", "y.read"] } } }""",
        """{ "a.b": { "requires": { "permissions": ["x.read"] } } }""", "")]
    [InlineData("""{ "a.b": { "requires": { "permissions": ["x.read"] } } }""",
        """{ "a.b": { "requires": { "anyOfPermissions": [["x.read", "x.write"]] } } }""", "")]
    [InlineData("""{ "a.b": { "requires": { "anyOfPermissions": [["x.read", "x.write"]] } } }""",
        """{ "a.b": { "requires": { "permissions": ["x.read"] } } }""", "n The call asks for the permission 'x.read'")]
    [InlineData("""{ "a.b": { "requires": { "roles": ["user"] } } }""", """{ "a.b": { "requires": { "roles": ["user", "admin"] } } }""",
        "n The call asks for the role 'admin'")]
    // Errors.
    [InlineData("""{ "a.b": {} }""", """{ "a.b": { "errors": { "stock.low": { "kind": "conflict" } } } }""",
        "n It declares the new error code 'stock.low'")]
    [InlineData("""{ "a.b": { "errors": { "stock.low": { "kind": "conflict" } } } }""", """{ "a.b": {} }""", "")]
    [InlineData("""{ "a.b": { "errors": { "x": { "kind": "conflict", "data": { "type": "object", "properties": { "left": { "type": "integer" } }, "required": ["left"] } } } } }""",
        """{ "a.b": { "errors": { "x": { "kind": "conflict", "data": { "type": "object", "properties": {} } } } } }""",
        "B 'left' of the data of the error code 'x' is gone")]
    // Idempotency, queries, limits, sorting.
    [InlineData("""{ "a.b": {} }""", """{ "a.b": { "idempotent": true, "keyRequired": true } }""", "B It needs an idempotency key now")]
    [InlineData("""{ "a.b": {} }""", """{ "a.b": { "idempotent": true } }""", "")]
    [InlineData("""{ "a.b": { "idempotent": true } }""", """{ "a.b": { "idempotent": true, "keyRequired": true } }""",
        "B It needs an idempotency key now")]
    [InlineData("""{ "a.b": { "idempotent": true, "keyRequired": true } }""", """{ "a.b": {} }""", "B It is no longer idempotent")]
    [InlineData("""{ "a.b": { "readOnly": true } }""", """{ "a.b": {} }""", "B It is a command now and no longer a query")]
    [InlineData("""{ "a.b": {} }""", """{ "a.b": { "readOnly": true } }""", "")]
    [InlineData("""{ "a.b": { "maxRequestBytes": 100 } }""", """{ "a.b": { "maxRequestBytes": 50 } }""",
        "n The request is validated more strictly (maxRequestBytes 100 to 50)")]
    [InlineData("""{ "a.b": { "maxRequestBytes": 100 } }""", """{ "a.b": {} }""", "")]
    [InlineData("""{ "a.b": { "sortKeys": [{ "key": "name", "direction": "ascending" }, { "key": "due", "direction": "ascending" }] } }""",
        """{ "a.b": { "sortKeys": [{ "key": "name", "direction": "ascending" }] } }""", "B The call can no longer sort by 'due'")]
    [InlineData("""{ "a.b": { "sortKeyFamilies": [{ "prefix": "field.", "direction": "ascending" }] } }""", """{ "a.b": {} }""",
        "B The call can no longer sort by 'field.…'")]
    // Words for a person say nothing; what the table does not name is a note.
    [InlineData("""{ "a.b": { "tags": { "x": "1" }, "result": { "type": "string", "description": "Before." } } }""",
        """{ "a.b": { "tags": { "x": "2" }, "result": { "type": "string", "description": "After." } } }""", "")]
    [InlineData("""{ "a.b": { "presets": { "today": {} } } }""", """{ "a.b": { "presets": {} } }""",
        "n 'presets' of the operation is different")]
    [InlineData("""{ "a.b": { "x-new": 1 } }""", """{ "a.b": {} }""", "n 'x-new' of the operation is different")]
    public void Spec0161_FR001_Operations(string released, string current, string expected) {
        Compare($$"""{ "methods": {{released}} }""", $$"""{ "methods": {{current}} }""").Should().Equal(Lines(expected));
    }

    [Theory]
    [InlineData("GET", "/a/{id}", "id", "GET", "/a/{id}", "id", "")]
    // A page fills in its own copy of the route, so the name of a parameter may change.
    [InlineData("GET", "/a/{id}", "id", "GET", "/a/{key}", "key", "")]
    [InlineData("GET", "/a/{id}", "id", "POST", "/a/{id}", "id", "B The route changed from 'GET /a/{id}' to 'POST /a/{id}'")]
    [InlineData("GET", "/a/{id}", "id", "GET", "/b/{id}", "id", "B The route changed from 'GET /a/{id}' to 'GET /b/{id}'")]
    public void Spec0161_FR001_Endpoints(
        string verb, string route, string name, string newVerb, string newRoute, string newName, string expected) {
        Compare(Endpoint(verb, route, "route", name), Endpoint(newVerb, newRoute, "route", newName)).Should().Equal(Lines(expected));
    }

    [Fact]
    public void Spec0161_FR001_AMemberThatTravelsElsewhere_IsABreak() {
        Compare(Endpoint("GET", "/a", "query", "id"), Endpoint("GET", "/a", "header", "X-Id")).Should()
            .Equal("B The place of 'id' in the request changed from query 'id' to header 'X-Id'");
    }

    [Fact]
    public void Spec0161_FR001_AnEndpointOfAnHttpApi_JudgesItsPermissionsForOutsiders() {
        const string before = """{ "methods": {}, "endpoints": { "a.b": { "httpApi": "public", "requires": { "authenticated": true } } } }""";
        const string now = """{ "methods": {}, "endpoints": { "a.b": { "httpApi": "public", "requires": { "authenticated": true, "permissions": ["a.b"] } } } }""";

        Compare(before, now).Should().Equal("B The call asks for the permission 'a.b'");
    }

    // The user story "A break is reported where it is made": a permission added to a client event.
    [Fact]
    public void Spec0161_APermissionAddedToAClientEvent_IsABreakThatNamesTheStream() {
        var change = Changes("""{ "events": { "stock.changed": { "payload": {}, "requires": { "authenticated": true } } } }""",
            """{ "events": { "stock.changed": { "payload": {}, "requires": { "authenticated": true, "permissions": ["stock.read"] } } } }""")
            .Should().ContainSingle().Subject;

        change.Level.Should().Be(ContractLevel.Break);
        change.Contract.Should().Be(new ContractIdentity("Client event", "stock.changed"));
        ContractTexts.Describe(change.Finding).Should().Contain("the permission 'stock.read'").And.Contain("loses its whole event stream");
    }

    [Theory]
    [InlineData("""{ "events": { "a": { "payload": {} } } }""", "{}", "B It is gone")]
    [InlineData("""{ "capabilities": { "sections": { "a": {} } } }""", "{}", "B It is gone")]
    [InlineData("""{ "prefix": "/rpc" }""", "{}", "")]
    [InlineData("""{ "prefix": "/rpc" }""", """{ "prefix": "/api" }""", "B The prefix of the operations changed from '/rpc' to '/api'")]
    // The vocabulary: what is new is not mentioned, what is gone is a note.
    [InlineData("""{ "capabilities": { "roles": ["a"] } }""", """{ "capabilities": { "roles": ["a", "b"] } }""", "")]
    [InlineData("""{ "capabilities": { "roles": ["a", "b"] } }""", """{ "capabilities": { "roles": ["a"] } }""",
        "n 'capabilities.roles.b' of the vocabulary is gone")]
    [InlineData("""{ "capabilities": { "permissions": [{ "permission": "a.read", "resource": "a", "verb": "read" }] } }""", "{}",
        "n 'capabilities.permissions' of the vocabulary is gone")]
    [InlineData("""{ "constants": { "Billing": { "MaxLines": 10 } } }""", """{ "constants": { "Billing": { "MaxLines": 20 } } }""",
        "n 'constants.Billing.MaxLines' of the vocabulary is different")]
    [InlineData("""{ "$schema": "a", "title": "b", "packages": { "Jobs": "Elarion.Jobs" } }""", """{ "$schema": "c", "title": "d" }""", "")]
    [InlineData("""{ "somethingLater": 1 }""", """{ "somethingLater": 2 }""", "n 'somethingLater' of the vocabulary is different")]
    public void Spec0161_FR001_TheRestOfTheOperationSchema(string released, string current, string expected) {
        Compare(released, current).Should().Equal(Lines(expected));
    }

    [Theory]
    [InlineData("{}", "B GET /a is gone")]
    [InlineData("""{ "/a": { "get": {}, "post": {} } }""", "")]
    [InlineData("""{ "/a": { "get": { "summary": "Other.", "tags": ["x"] } } }""", "")]
    [InlineData("""{ "/a": { "get": { "operationId": "other" } } }""", "n 'operationId' of GET /a is different")]
    [InlineData("""{ "/a": { "get": { "parameters": [{ "name": "q", "in": "query" }] } } }""", "")]
    [InlineData("""{ "/a": { "get": { "parameters": [{ "name": "q", "in": "query", "required": true }] } } }""",
        "B 'q' of the query of GET /a is new and required")]
    [InlineData("""{ "/a": { "get": { "requestBody": { "required": true, "content": {} } } } }""",
        "B The body of GET /a is new and required")]
    [InlineData("""{ "/a": { "get": { "security": [{ "Bearer": [] }] } } }""", "B GET /a asks for a sign-in with 'Bearer'")]
    public void Spec0161_FR001_AnHttpApi_FromOneBareOperation(string paths, string expected) {
        CompareApi("""{ "/a": { "get": {} } }""", paths).Should().Equal(Lines(expected));
    }

    [Theory]
    [InlineData("""{ "name": "q", "in": "query", "schema": { "type": "string" } }""", "", "B 'q' of the query of GET /a is gone")]
    [InlineData("""{ "name": "q", "in": "query", "schema": { "type": "string" } }""",
        """{ "name": "q", "in": "query", "required": true, "schema": { "type": "string" } }""", "B 'q' of the query of GET /a is required now")]
    [InlineData("""{ "name": "q", "in": "query", "schema": { "$ref": "#/components/schemas/Two" } }""",
        """{ "name": "q", "in": "query", "schema": { "$ref": "#/components/schemas/Three" } }""", "")]
    [InlineData("""{ "name": "q", "in": "query", "schema": { "$ref": "#/components/schemas/Three" } }""",
        """{ "name": "q", "in": "query", "schema": { "$ref": "#/components/schemas/Two" } }""",
        "B 'q' of the query of GET /a may no longer be 'c'")]
    [InlineData("""{ "name": "X-Key", "in": "header" }""", """{ "name": "x-key", "in": "header" }""", "")]
    public void Spec0161_FR001_AParameterOfAnHttpApi(string released, string current, string expected) {
        CompareApi($$"""{ "/a": { "get": { "parameters": [{{released}}] } } }""", $$"""{ "/a": { "get": { "parameters": [{{current}}] } } }""")
            .Should().Equal(Lines(expected));
    }

    [Fact]
    public void Spec0161_FR001_AParameterOfThePath_IsKnownByItsPosition() {
        CompareApi("""{ "/a/{id}/b/{line}": { "get": { "parameters": [{ "name": "id", "in": "path", "required": true, "schema": { "type": "string" } }, { "name": "line", "in": "path", "required": true, "schema": { "type": "integer" } }] } } }""",
                """{ "/a/{key}/b/{no}": { "get": { "parameters": [{ "name": "no", "in": "path", "required": true, "schema": { "type": "integer" } }, { "name": "key", "in": "path", "required": true, "schema": { "type": "string" } }] } } }""")
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("Two", "Three", "B The answer 200 of GET /a may be 'c' now")]
    [InlineData("Three", "Two", "")]
    public void Spec0161_FR001_AnAnswerOfAnHttpApi(string released, string current, string expected) {
        CompareApi(Answer("200", "application/json", released), Answer("200", "application/json", current)).Should().Equal(Lines(expected));
    }

    [Fact]
    public void Spec0161_FR001_AnotherStatusOrContentTypeOfAnHttpApi_IsABreak() {
        CompareApi(Answer("200", "application/json", "Two"), Answer("201", "application/json", "Two")).Should()
            .Equal("B The answer 200 of GET /a is gone", "n 'the answer 201' of GET /a is different");
        CompareApi(Answer("200", "application/json", "Two"), Answer("200", "text/plain", "Two")).Should()
            .Equal("B The answer 200 of GET /a changed from application/json to text/plain");
    }

    // The document lists the codes of a status as cases, or as values in OpenAPI 3.0.
    [Theory]
    [InlineData("""{ "allOf": [{ "$ref": "#/components/schemas/Problem" }, { "type": "object", "properties": { "code": { "type": "string", "const": "a" } }, "required": ["code"] }] }""",
        """
        { "oneOf": [
          { "allOf": [{ "$ref": "#/components/schemas/Problem" }, { "type": "object", "properties": { "code": { "type": "string", "const": "a" } }, "required": ["code"] }] },
          { "allOf": [{ "$ref": "#/components/schemas/Problem" }, { "type": "object", "properties": { "code": { "type": "string", "const": "b" } }, "required": ["code"] }] }
        ] }
        """)]
    [InlineData("""{ "allOf": [{ "$ref": "#/components/schemas/Problem" }, { "type": "object", "properties": { "code": { "type": "string", "enum": ["a"] } }, "required": ["code"] }] }""",
        """{ "allOf": [{ "$ref": "#/components/schemas/Problem" }, { "type": "object", "properties": { "code": { "type": "string", "enum": ["a", "b"] } }, "required": ["code"] }] }""")]
    public void Spec0161_FR001_ANewErrorCodeOfAnHttpApi_IsFine(string released, string current) {
        CompareApi(Problem(released), Problem(current)).Should().BeEmpty();

        static string Problem(string schema) {
            return $$"""{ "/a": { "get": { "responses": { "409": { "content": { "application/problem+json": { "schema": {{schema}} } } } } } } }""";
        }
    }

    [Fact]
    public void Spec0161_FR001_TheDataOfAnError_IsReadByOutsiders() {
        CompareApi(Case("""{ "left": { "type": "integer" } }""", "left"), Case("{}", null)).Should()
            .Equal("B 'data.left' of the answer 409 of GET /a is gone");

        static string Case(string data, string? required) {
            var list = required is null ? "" : $$""", "required": ["{{required}}"]""";
            return $$"""
                     { "/a": { "get": { "responses": { "409": { "content": { "application/problem+json": { "schema": { "allOf": [
                       { "$ref": "#/components/schemas/Problem" },
                       { "type": "object", "properties": { "code": { "const": "a" }, "data": { "type": "object", "properties": {{data}}{{list}} } }, "required": ["code", "data"] }
                     ] } } } } } } } }
                     """;
        }
    }

    [Theory]
    [InlineData("""[{ "Bearer": [] }]""", """[{ "Bearer": [] }, { "Key": [] }]""", "")]
    [InlineData("""[{ "Bearer": [] }, { "Key": [] }]""", """[{ "Bearer": [] }]""", "B GET /a asks for a sign-in with 'Bearer'")]
    [InlineData("""[{ "Bearer": [] }]""", "[]", "")]
    public void Spec0161_FR001_AWayToSignInThatWorked_WorksStill(string released, string current, string expected) {
        CompareApi($$"""{ "/a": { "get": { "security": {{released}} } } }""", $$"""{ "/a": { "get": { "security": {{current}} } } }""")
            .Should().Equal(Lines(expected));
    }

    private static string Endpoint(string verb, string route, string place, string name) {
        return $$"""
                 { "methods": {}, "endpoints": { "a.b": { "verb": "{{verb}}", "route": "{{route}}", "params": {},
                   "bindings": { "id": { "in": "{{place}}", "name": "{{name}}" } } } } }
                 """;
    }

    private static string Answer(string status, string type, string schema) {
        return $$"""{ "/a": { "get": { "responses": { "{{status}}": { "content": { "{{type}}": { "schema": { "$ref": "#/components/schemas/{{schema}}" } } } } } } } }""";
    }

    private static string[] Lines(string expected) {
        return expected.Length == 0 ? [] : [expected];
    }

    private static IEnumerable<string> Compare(string released, string current) {
        return Short(Changes(released, current));
    }

    private static IReadOnlyList<ContractChange> Changes(string released, string current) {
        return ContractComparer.CompareOperations(Parse(released), Parse(current));
    }

    private static IEnumerable<string> CompareApi(string released, string current) {
        return Short(ContractComparer.CompareHttpApi("public", Document(released), Document(current)));

        static JsonObject Document(string paths) {
            return Parse($$"""
                           { "openapi": "3.1.1", "paths": {{paths}}, "components": { "schemas": {
                             "Two": { "enum": ["a", "b"] }, "Three": { "enum": ["a", "b", "c"] },
                             "Problem": { "type": "object", "properties": { "title": { "type": ["null", "string"] }, "code": { "type": "string" } } }
                           } } }
                           """);
        }
    }

    // The level and the first sentence, which says what is different.
    private static IEnumerable<string> Short(IReadOnlyList<ContractChange> changes) {
        return changes.Select(static change => {
            var text = ContractTexts.Describe(change.Finding);
            var end = text.IndexOf(". ", StringComparison.Ordinal);
            return $"{(change.Level == ContractLevel.Break ? 'B' : 'n')} {(end < 0 ? text.TrimEnd('.') : text[..end])}";
        });
    }

    private static JsonObject Parse(string json) {
        return JsonNode.Parse(json)!.AsObject();
    }
}
