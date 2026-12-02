---
type: Architecture Decision Record
title: "ADR-0130: A refused request body names its members, and an enum member holds a declared value"
description: "JSON-RPC and MCP answer a body the serializer refuses with the refused members and a reason, shaped like a failed validation; the canonical options fail a read whose enum member is no declared member."
status: stable
---
# ADR-0130: A refused request body names its members, and an enum member holds a declared value

- Status: Accepted (implemented 2026-12-02)
- Date: 2026-12-02
- Related: [ADR-0082](0082-requiredness-comes-from-nullability-in-both-directions.md) (the serializer enforces the
  wire contract the schema exports), [ADR-0027](0027-declarative-request-validation.md) (the shape of a failed
  validation), [ADR-0080](0080-errors-are-a-declared-contract-with-a-stable-code.md) (stable error codes)

## Context

ADR-0082 made the canonical serializer the enforcer of the exported contract: a missing required member and a `null`
for a non-nullable one are refused before a handler runs. Two things about that refusal did not hold up in use.

**The answer said nothing.** JSON-RPC answered every refused body with `-32602`, "Invalid params: could not
deserialize", and logged the `JsonException`. A caller that leaves one member out of a large command, by hand or
through MCP, learned neither which member nor why, while a tier-1 validation failure of the same request names the
field. MCP answered with the exception's message instead, which names CLR types and is no contract. An application
that could not see the refusal assumed an omitted list reached its handlers as `null` and checked for it by hand in
every handler; none of those checks was reachable.

**Enums were not enforced at all.** The schema, the Zod client and MCP list an enum's member names. System.Text.Json's
enum converters, the source-generated string converter included, also read any number of the underlying type, a
numeric string and a comma list. So `"kind": 99` passed the serializer and the tier-1 validation and reached the
handler as an undefined value, to be stored by name or to fall through a `switch`. Only an unknown name was refused.
Handlers repeated `Enum.IsDefined` per member, and a handler that forgot it failed no test, because the generated
client never sends such a value.

## Decision

1. **A refused body is described from the body and the request type's JSON metadata.**
   `RequestBodyRefusal.Describe(body, typeInfo, exception)` (`Elarion.Abstractions.Serialization`) walks the JSON
   against the metadata and reports a required member that is missing (`RequestBodyRefusal.Required`) and a `null` for
   a member that does not admit it (`NullNotAllowed`). When the walk finds neither, the refused value sits at the
   path the exception carries (`InvalidValue`: a wrong JSON type, an unknown or undeclared enum value, a malformed id
   or date). The exception's message is never used.
2. **The answer has the shape of a failed validation under its own code.** The result is a `ValidationErrorData`:
   member paths in the notation of `FieldErrors` (`items[1].kind`), one fixed English message each. JSON-RPC keeps
   `-32602` and `data.code = "invalid_params"` and carries it as `data.data`; the message lists the members
   ("Invalid params: items: A value is required."). MCP answers the same text and data instead of the serializer's
   message. The order stays: a caller the operation would reject learns the authentication or permission error first.
3. **An enum member holds a declared value, or the read fails.** A type-info modifier on every resolver of the
   canonical chain (`WireEnums`, next to `WireRequiredness`) checks, when an object has been read, each member whose
   type is an enum, a nullable enum, or an array, list or dictionary of them. A `[Flags]` enum admits every
   combination of its declared members. A value that is none fails the read with a `JsonException` naming the member,
   which decision 1 reports as `InvalidValue` at that member.
4. **A declared value stays accepted however it was written.** `2` and `"cash"` still read as the member they
   denote. The guarantee is about what a handler receives.

## Consequences

- A handler needs no `Enum.IsDefined` check for a request member and no null check for a required one; both are
  refused before the pipeline, on JSON-RPC, MCP and HTTP alike (the modifier is part of the canonical options).
- A client that maps `fieldErrors` to form fields can do so for a refused body; one that switches on `data.code`
  still sees `invalid_params`. A client that matched the old message text must change.
- The check costs one delegate call per deserialized object of a type that has an enum member, and one boxed read
  per such member. Types without an enum member are untouched.
- **Behavior change.** A request that sent an undefined enum value and relied on the handler to accept or refuse it
  is now refused by the transport. Stored JSON read through the canonical options (settings, outbox payloads) is
  checked the same way: a value written by a version that declared the member and read by one that removed it fails
  to read, where it used to arrive undefined.
- HTTP endpoints (`[HttpEndpoint]`) refuse the same bodies and keep their problem response without member names: the
  body is read from the stream, and the walk needs the parsed JSON. Revisable.
- Enum values nested deeper than a member (a list of lists) and enums in derived types reached only through a
  polymorphic base are not checked.

## Rejected alternatives

- **A strict enum converter in the canonical chain.** It would refuse numbers and numeric strings as well, which is
  closer to the schema. A converter for an enum is a closed generic over a value type; creating one for every enum of
  an application without runtime code generation needs a generated list of the enums, a second registration channel
  for what a getter on existing metadata already gives. The spelling is not what handlers were checking.
- **A definedness rule in the generated tier-1 validation.** It would run after deserialization for handler requests
  only and miss stored JSON and events; it also splits "the wire contract" between the serializer and the validator.
- **Parsing the `JsonException` message** for the missing member names. The text is a resource string of the runtime,
  not a contract, and it names CLR types.
- **A new payload type with reason codes.** Clients already read `ValidationErrorData`; the three messages are public
  constants, so an application that wants its own wording maps them.
