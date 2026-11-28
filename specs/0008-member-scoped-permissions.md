---
type: Specification
title: "Spec 0008: member-scoped permissions and member limits"
description: "What a handler gate whose permission depends on a request member must do, end to end from attribute to generated client, and how a client reads one params member's declared limits by path."
generated: { by: claude-code/claude-opus-5-5, at: 2026-11-28T19:40:00Z }
status: draft
---
# Spec 0008: member-scoped permissions and member limits

This spec changes two features that shipped before `specs/` existed. The baseline for the first is the published
[authorization](../docs/concepts/authorization.mdx) page (`[RequirePermission]`, `IPermissionChecker`, the
`requires` block a client reads); for the second, the `rpcLimits` export on the
[TypeScript client](../docs/capabilities/transports/typescript-client.mdx) page. Why it is shaped this way, and what
was rejected, is in [ADR-0121](../docs/decisions/0121-member-scoped-permissions.md).

## Intent

Some handlers serve several kinds of record through one operation: a list of custom fields, notes or documents
takes the record kind as a request member, and the caller needs the read permission of that kind (properties,
tenants, …), or a settings permission instead. Today no requirement can say that, so such a handler declares none,
checks inside the handler, exports no requirement to the schema, and the generated client cannot tell whether a
caller may call it. A developer gets a member-scoped permission: the handler names the request member and the verb
(`[RequirePermissionFor]`), each value of the member's enum names its resource (`[PermissionResource]`), and further
permissions may satisfy the requirement instead (`AnyOf`). The pipeline enforces it before the handler runs, the
schema exports it, and `canCall` decides with the call's params when it has them and stays conservative when it does
not. Separately, a client component reads one params member's declared limits by path (`rpcLimitsOf`), including the
member's pattern and whether it may be blank, so a form stops copying `maxLength={200}` from the C# contract.

## User scenarios

### Gate a handler on the permission of the kind it serves (P1)

- Given an enum `RecordKind` whose members carry `[PermissionResource("properties")]` and
  `[PermissionResource("tenants")]`, and a handler `[RequirePermissionFor(nameof(Query.Kind), Verbs.Read)]`, when a
  caller holding `properties.read` calls it with `Kind = Property`, then the handler runs.
- Given the same handler, when a caller holding only `properties.read` calls it with `Kind = Tenant`, then the call is
  answered Forbidden and the handler does not run.
- Given the same handler with `AnyOf = [ElarionPermissions.Settings.Read]`, when a caller holding only `settings.read`
  calls it with `Kind = Tenant`, then the handler runs.
- Given the same handler, when an unauthenticated caller calls it, then the call is answered Unauthorized.
- Given a request whose member holds a value the enum does not declare, when a caller without any `AnyOf`
  permission calls it, then the call is answered Forbidden.
- Given a nullable member holding null, when a caller without any `AnyOf` permission calls it, then the call is
  answered Forbidden; with an `AnyOf` permission, the handler runs.
- Given a handler with both `[RequirePermission("notes", Verbs.Read)]` and a member-scoped permission, when a caller
  holds the member's permission but not `notes.read`, then the call is answered Forbidden.
- Given the member reached through a dotted path (`nameof(Query.Owner) + "." + nameof(Owner.Kind)`) whose
  intermediate member is null, when a caller without any `AnyOf` permission calls it, then the call is answered
  Forbidden.
- Given a stream handler with a member-scoped permission, when a caller without the member's permission opens the
  stream, then it is refused before the stream starts.

### Catch a wrong declaration at build time (P1)

- Given `[RequirePermissionFor("Kind", Verbs.Read)]` on a handler whose request has no member `Kind`, when the
  project builds, then the build fails with `ELAUTH007` naming the handler and the path.
- Given a member that is a string or an int, when the project builds, then the build fails with `ELAUTH008`.
- Given an enum member without `[PermissionResource]`, when the project builds, then the build fails with `ELAUTH009`
  naming the enum value.
- Given a verb or an `AnyOf` entry the generator cannot read, when the project builds, then the build fails with
  `ELAUTH010`.

### Tell the client what a call needs (P1)

- Given the gated handler above, when the schema is exported, then the method's `requires` holds `authenticated` and
  one entry of `memberPermissions` with the member's wire path, each enum value's wire form mapped to its permission,
  and the `AnyOf` permissions.
- Given a member renamed on the wire (`[JsonPropertyName]`) or an enum value renamed on the wire, when the schema is
  exported, then the entry uses the wire names.
- Given the exported schema, when the TypeScript client is generated, then `rpcMethodInfo[method].requires` carries the
  same `memberPermissions`, and a method without one is generated exactly as before.
- Given `canCall(rpcMethodInfo['customFields.list'], caller, { params: { kind: 'tenant' } })` and a caller holding
  `tenants.read`, then the decision is allowed.
- Given the same call for a caller holding only `properties.read`, then the decision is not allowed and names
  `tenants.read` as missing.
- Given `canCall(rpcMethodInfo['customFields.list'], caller)` without params, when the caller holds `settings.read`
  (an `AnyOf` permission), then the decision is allowed; when the caller holds `properties.read` but not
  `tenants.read`, then the decision is not allowed with the reason `params`.

### Read a member's limits by path (P2)

- Given a request member with `[StringLength(200, MinimumLength = 1)]`, when the TypeScript client is generated, then
  `rpcLimitsOf('properties.create', 'name')` returns `{ minLength: 1, maxLength: 200 }`.
- Given a member with `[RegularExpression("[A-Z]{3}")]`, then its limits hold `pattern: '^(?:[A-Z]{3})$'`.
- Given a string member with `[Required]`, then its limits hold `notBlank: true` and no pattern; with
  `[Required, RegularExpression("[A-Z]{3}")]`, they hold both `notBlank: true` and `pattern: '^(?:[A-Z]{3})$'`.
- Given a nested member (`address.street`) or a list's elements (`lines.items.amount`), then `rpcLimitsOf` returns
  their limits by the dotted path.
- Given a member that declares no limits, a path that names nothing, or a method without limits, then `rpcLimitsOf`
  returns `{}`.

## Requirements

- **FR-001**: `Elarion.Abstractions` MUST provide `[RequirePermissionFor(member, verb)]` for handler classes, with an
  `AnyOf` list of further permissions, and `[PermissionResource(resource)]` for enum members.
- **FR-002**: The member MUST be named by a compile-checked path of public instance properties on the request,
  dotted for nested members, as `[RequireResource]` names its id.
- **FR-003**: A caller MUST satisfy a member-scoped permission when it holds `{resource}.{verb}` for the resource the
  member's value names, or any one of the `AnyOf` permissions, as `IPermissionChecker` decides.
- **FR-004**: The requirement MUST be enforced in the handler pipeline before the handler runs, for unary and stream
  handlers, whatever the transport.
- **FR-005**: An unauthenticated caller MUST be answered Unauthorized, and a caller who does not satisfy the
  requirement Forbidden, exactly like `[RequirePermission]`.
- **FR-006**: A null member, a null intermediate member, or a value the enum does not declare MUST satisfy the
  requirement only through an `AnyOf` permission (fail closed).
- **FR-007**: Several `[RequirePermissionFor]` on one handler, and `[RequirePermissionFor]` next to the other
  `[Require*]` attributes, MUST all be satisfied (all of them, like `[RequirePermission]`).
- **FR-008**: A handler that declares `[RequirePermissionFor]` but is wired without the generated binding MUST deny
  every call rather than skip the requirement.
- **FR-009**: The build MUST fail with `ELAUTH007` when the member path does not resolve on the request type.
- **FR-010**: The build MUST fail with `ELAUTH008` when the member is not an enum or a nullable enum.
- **FR-011**: The build MUST fail with `ELAUTH009` for each enum value without `[PermissionResource]`.
- **FR-012**: The build MUST fail with `ELAUTH010` when the member, the verb, a resource or an `AnyOf` entry cannot
  be read; an `AnyOf` entry written as `ElarionPermissions.Resource.Verb` of the handler's own assembly MUST be read.
- **FR-013**: The schema MUST export each member-scoped permission in the method's `requires` as one
  `memberPermissions` entry: `member` (the wire path, one string per segment), `permissions` (each enum value's wire
  form mapped to its permission, in ordinal order) and `anyOf` (omitted when empty), and MUST set `authenticated`.
- **FR-014**: When the member cannot be found on the wire, the schema MUST export `serverChecks: true` for that
  requirement instead of an entry.
- **FR-015**: The generated `rpcMethodInfo` MUST carry `memberPermissions` for a method that declares one and MUST
  stay byte-identical for every method that does not.
- **FR-016**: `canCall` MUST accept the call's params; with params it MUST decide the member-scoped permission from
  the member's value, and without params it MUST allow only when the caller holds an `AnyOf` permission or every
  mapped permission, and otherwise refuse with the reason `params`.
- **FR-017**: A refusal for a value that maps to a permission the caller lacks MUST name that permission as missing.
- **FR-018**: The generated limits MUST include a params member's `pattern` (anchored, as the server matches it) and
  `notBlank: true` for a string the server refuses when blank, reported apart from any pattern.
- **FR-019**: The generated schemas file MUST provide `rpcLimitsOf(method, path)` returning one params member's limits
  for a dotted path (`items` for a list's elements), and `{}` when the member, the path or the method declares none.
- **FR-020**: `rpcLimitsOf` and `rpcLimits` MUST be emitted only when some params member declares a limit, so a schema
  without any stays byte-identical.

## Success criteria

- **SC-001**: A handler serving several record kinds declares its gate in one attribute and needs no permission check
  inside the handler.
- **SC-002**: A user interface decides whether to offer a member-scoped operation from the generated method info
  alone, without calling it and without swallowing a Forbidden.
- **SC-003**: A form field reads its maximum length, minimum length, range and pattern from the generated client; no
  limit declared on the server is repeated as a literal in the client.

## Out of scope

- A member whose value is not an enum (a string, a number, a list of kinds); no value table on the handler.
- Any-of across two member-scoped permissions; `AnyOf` holds fixed permissions only.
- Adding the mapped permissions to the permission catalog; a permission no handler requires still needs
  `[DeclarePermission]`.
- The request-independent gate (`IAuthorizer.AuthorizeGateAsync`) evaluating member-scoped permissions; it depends on
  the payload, so a payload that does not bind is answered by the payload error.
- `required` in the generated limits; requiredness comes from nullability and the generated types (ADR-0082).
- `format` keywords in the generated limits.

## Decisions

- [ADR-0121](../docs/decisions/0121-member-scoped-permissions.md): member-scoped permissions and the limits accessor.
- [ADR-0012](../docs/decisions/0012-dynamic-variable-references.md): attributes reference request values by path.
- [ADR-0103](../docs/decisions/0103-one-permission-decision-and-members-visible-by-permission.md): one permission
  decision.
- [ADR-0100](../docs/decisions/0100-the-schema-exports-constants-presets-and-limits.md): the schema exports limits.
