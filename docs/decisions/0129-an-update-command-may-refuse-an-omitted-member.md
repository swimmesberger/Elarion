---
type: Architecture Decision Record
title: "ADR-0129: An update command may refuse an omitted member"
description: "[PresenceRequired] on a request type or member keeps System.Text.Json's requiredness for nullable members, so a caller that leaves one out is refused instead of clearing data; the default of ADR-0082 is unchanged."
status: stable
---
# ADR-0129: An update command may refuse an omitted member

- Status: Accepted (implemented 2026-11-30)
- Date: 2026-11-30
- Amends: [ADR-0082](0082-requiredness-comes-from-nullability-in-both-directions.md) (adds an opt-in; the default stays)

## Context

ADR-0082 makes a nullable member optional on the wire, at run time as well as in the schema: the canonical options'
`WireRequiredness` modifier clears System.Text.Json's `IsRequired` for every nullable member, so an omitted one binds
`null`. For a command that replaces a stored record, `null` means "clear", and the two cannot be told apart. When such
a command gains a nullable member (`cylinders.update` gains `decimal? LengthMm`), every caller that predates the
member — a browser tab still running the old bundle, an API script, a cached client — leaves it out, the call
succeeds, and the handler clears the stored value. Nothing reports it. A test in
`tests/Elarion.Tests/JsonRpc/PresenceRequiredTests.cs` reproduces it.

The handler cannot protect itself: the request it receives is already the bound record. The protection has to sit
where omission is still visible, in deserialization.

## Decision

1. **`[PresenceRequired]`** (`Elarion.Abstractions`) on a request type, or on one member (property, field, or the
   constructor parameter of a positional record), keeps the requiredness System.Text.Json derives for nullable
   members: a constructor parameter without a default, a C# `required` member and a `[JsonRequired]` member must be
   sent, as a value or as an explicit `null`. `WireRequiredness` reads the marker from the type's and the member's
   attributes when it builds the type's metadata. A call that leaves such a member out fails as every missing required
   member does, with invalid params (`-32602`, a 400 over HTTP), before the pipeline runs, and the stored value stays.
2. **A member with a default stays optional**, also on a marked type: a constructor parameter default (`= null`) or a
   plain `init` property is the author's statement that leaving it out is harmless (decision answers, filters). The
   marker never adds requiredness System.Text.Json would not have.
3. **The schema agrees.** For request schemas the exporter lists such a member in `required` with a type that still
   admits `null`; MCP input schemas share the exporter. The TypeScript generator types a required params member that
   admits `null` as `T | null` (no `undefined`, which `JSON.stringify` would drop) and its Zod schema as `.nullable()`.
   Result schemas are untouched: the server omits a null member there.
4. **The default does not change.** Commands without the marker keep ADR-0082's rule, so no existing caller breaks.
   Migration path for an application: mark its full-replace update commands; regenerate the client; its own callers
   then send every member. Callers outside the application that predate a member are refused until they are updated —
   which is the point. An application that adds a nullable member to a command it does not mark keeps the old risk.

## Consequences

- An update command marked once is protected for every member added later, which is when the risk arises; a member
  marker serves a single new member of an otherwise lenient command.
- Marked commands are stricter for every client, including partial-update style callers; a command that is meant to
  patch uses no marker (or optional members with defaults).
- The generated client changes for a params member that is both required and nullable (`T | null`, `.nullable()`).
  The exporter produced that shape for no member before this record, so only hand-written schemas notice.
- Reading the marker costs one attribute lookup per type and options instance.

## Rejected alternatives

- **An `Optional<T>` wrapper (or a "fields set" bag) so the handler tells omitted from null.** Exact, and the right
  tool for a patch command, but it changes every handler that reads the member, the schema, the client types and the
  validation walker; the problem here is a full-replace command, which should simply be sent in full.
- **Honouring `[JsonRequired]` on nullable members again.** ADR-0082 removed that on purpose, and turning it back on
  would change existing commands that carry it without being asked to; a dedicated marker is opt-in by construction.
- **Making every nullable constructor parameter of a command required by default.** It would break every caller that
  relies on ADR-0082, with no migration beyond touching every call; the task was the least invasive protection.
- **Detecting omission in the pipeline from the raw JSON.** The dispatcher would have to keep and re-read the payload
  for every request, per transport, to recover what the serializer already knows.
