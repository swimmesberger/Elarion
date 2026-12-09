---
type: Architecture Decision Record
title: "ADR-0184: A request member's initializer is read from source"
description: "A non-nullable request member declared with an initializer that states a value is optional to send, also when the value equals the CLR default (= false, = Kind.First): the generated JSON metadata publishes the members declared with one (IJsonMemberInitializers) and the schema export reads it before probing an instance; = null and = default state no value; ELRPC023 warns about a settable value-type member without an initializer, required or [Required], which the schema lists as required while the serializer binds its default; amends ADR-0082."
status: draft
---
# ADR-0184: A request member's initializer is read from source

- Status: Proposed
- Date: 2026-12-09
- Amends: [ADR-0082](0082-requiredness-comes-from-nullability-in-both-directions.md) (how an initializer is found)
- Related: [ADR-0149](0149-json-metadata-is-found-and-checked-per-module.md) (generated JSON metadata),
  [ADR-0180](0180-shared-json-metadata-is-described-once.md), [ADR-0006](0006-incremental-source-generator-conventions.md)

## Context

ADR-0082 makes a non-nullable request member optional to send when it has a default, and finds an initializer by
constructing one instance of the request and comparing each member with the CLR default. Moving an application onto the
next generation showed two ways that disagrees with the wire:

- **No instance.** A request with a `required` member, or a positional record, is built by System.Text.Json through a
  parameterized creator, so its metadata has no parameterless creator, and the probe was skipped: every initialized
  member (`int Take { get; init; } = 50`) was exported as required, although the server accepts it missing. Fixed
  separately: the export now builds the probe through the type's constructor with each parameter's default.
- **An initializer equal to the CLR default.** `bool StartRaising { get; set; } = false` and
  `Condition Condition { get; set; } = Condition.Strong` (the first member) are indistinguishable from no initializer on
  an instance, so they were required. ADR-0082 documented the limit and asked for a constructor default or a nullable
  member instead, which surprised a developer who had written the default down.

Beneath both lies a drift ADR-0082 did not name: a settable value-type member without an initializer (`bool
StartRaising { get; set; }`) is required in the schema, but the serializer does not require it (it is neither a
constructor parameter, nor `required`, nor `[JsonRequired]`) and binds `false` when it is left out. The schema is
stricter than the wire, without the developer having chosen either.

ADR-0082 rejected reading defaults from the generator because it needed "a per-type metadata table for the whole request
graph and a second registration channel". Since ADR-0149 the generator writes that table anyway: every request type is
described by the module's generated JSON metadata, which the module's registration already contributes, and every
`JsonTypeInfo` it creates names it as its `OriginatingResolver`.

## Decision

**A declared initializer is a default.** A non-nullable request member declared with an initializer that states a value
is optional to send, whatever the value: `= 50`, `= []`, `= false`, `= Kind.First`. An initializer that states none —
`= null`, `= default`, `= default(T)`, each with or without `!` — is not a default: `string Name { get; set; } = null!`
stays required, as its author meant.

**The generated metadata says which members have one.** Elarion's generated JSON metadata (module and shared) implements
`IJsonMemberInitializers` from `Elarion.Abstractions.Serialization`: `HasInitializer(type, property)` answers per
described type and CLR property name, read from the declaration's syntax. A declaration not in source (a type of a
referenced assembly without shared metadata) is not listed.

**The export decides in this order**, for a non-nullable request member: a member the serializer requires (`required`,
`[JsonRequired]`) is required, even with an initializer, because a call without it is refused; a constructor parameter is
optional when it has a default; a member the type's originating resolver lists as initialized is optional; otherwise one
constructed instance is probed as before, which covers a hand-written `JsonSerializerContext`, the reflection resolver and
a default set in a constructor body. There, an initializer equal to the CLR default stays indistinguishable from none.

**`ELRPC023` (warning) names the drift.** A member of a handler's request graph, on the operation wire or MCP, that is a
settable, non-nullable value type, declared in source without an initializer, not `required`, `[JsonRequired]` or
`[Required]`, not ignored and not bound to a constructor parameter, is reported: the schema lists it as required while a
caller that leaves it out gets its default value. The message offers the three ways out: an initializer or a nullable
type makes it optional, `required` makes the serializer refuse a call without it.

## Consequences

- `= false` and `= Kind.First` on request members are optional in `rpc-schema.json`, so generated clients may leave
  them out; schemas built from generated metadata change for such members.
- The warning fires only where schema and serializer disagree. On this repository's samples and tests it fires nowhere:
  their requests are positional records, whose parameters the serializer requires itself. An application with class
  request types gets one warning per such member, each fixed in the declaration.
- Metadata without the interface keeps ADR-0082's probe and its limit, documented on the schema page.
- A default assigned in a constructor body is still found by the probe for a type with a parameterless creator, but
  `ELRPC023` reports the member, which reads only the declaration. Write the default as an initializer.
- Generated metadata gains one method per class; `Elarion.Abstractions` gains one interface, written only by the
  generator.

## Rejected alternatives

- **Documentation only.** It leaves a written-down default required on the wire and keeps the drift silent.
- **Make every settable value-type member optional, since the serializer accepts it missing.** It turns a member the
  developer forgot to mark into one clients silently leave out, binding `false` or `0`, the failure ADR-0082 set out to
  prevent. The warning asks for the choice instead.
- **Read `[DefaultValue]`.** A third way to declare what an initializer already says, and System.Text.Json ignores it, so
  the schema would promise a value the server does not apply.
- **Carry the fact in the property's attribute provider** (a wrapping `ICustomAttributeProvider` adding a marker). The
  provider is what validation, descriptions and the schema read for attributes; replacing the `PropertyInfo` there
  changes what every reader sees, for a fact only the export needs.
- **An error instead of a warning.** The schema has always listed such a member as required, so nothing a client sees
  breaks; the warning points at the gap and leaves the timing of the fix to the application (a build with
  `TreatWarningsAsErrors` fails on it, as on any warning, and the deliberate case is suppressed where it is declared).
