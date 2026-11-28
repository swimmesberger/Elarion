---
type: Architecture Decision Record
title: "ADR-0121: Member-scoped permissions and a member's limits by path"
description: "A handler may require the permission an enum request member names ([RequirePermissionFor] plus [PermissionResource] on the enum), enforced by the pipeline, exported as requires.memberPermissions and decided by canCall from a call's params; the generated client reads one params member's limits, pattern and not-blank included, with rpcLimitsOf."
status: draft
---
# ADR-0121: Member-scoped permissions and a member's limits by path

- Status: Proposed (implemented on the branch of spec 0008, 2026-11-28)
- Date: 2026-11-28
- Related: [ADR-0009](0009-authorization-building-blocks.md) (authorization building blocks),
  [ADR-0012](0012-dynamic-variable-references.md) (attributes reference request values by path),
  [ADR-0085](0085-handler-declarations-are-projected-not-copied.md) (declarations are projected, not copied),
  [ADR-0100](0100-the-schema-exports-constants-presets-and-limits.md) (the schema exports limits),
  [ADR-0103](0103-one-permission-decision-and-members-visible-by-permission.md) (one permission decision),
  [spec 0008](../../specs/0008-member-scoped-permissions.md)

## Context

An application on Elarion adds per-record custom fields, notes and documents to several kinds of record (properties,
tenants, contracts, …). One operation serves every kind: `customFields.list(kind)`, `notes.list(recordKind, recordId)`.
The caller needs the read permission of the kind it names, or the settings permission that administers custom fields.
`[RequirePermission(resource, verb)]` is static, so no attribute fits. Such handlers go unguarded and check inside the
handler, and that costs more than the check:

- the schema exports no `requires` for the method, so the generated client's `canCall` answers "allowed";
- the user interface calls with `reportErrors: false` and swallows the Forbidden it expects;
- the application keeps an allow-list test of unguarded handlers, so a reviewer can see which ones check by hand.

`[RequireResource]` already reads a request member through a compile-checked path and a generated accessor (ADR-0012),
but it asks a resource authorizer about one record, not which permission a value stands for. `[VisibleWith(AnyOf = …)]`
and `IPermissionChecker.HoldsAny` already express "any one of these permissions".

Separately, the schema exports every DataAnnotations limit, and `rpcLimits` (ADR-0100) carries them by method and nested
member, yet the same application repeats `maxLength={200}` nineteen times in its forms and hand-mirrors the custom-field
limits. `rpcLimits` lacks the member's pattern and whether it may be blank, and a generic form field, which knows its
member only as a path string, cannot index a nested literal type.

## Decision

**1. A member-scoped permission names the resource through an enum.** `[RequirePermissionFor(member, verb)]` on a handler
class names a request member by a compile-checked path (`nameof(Query.Kind)`, dotted for nested members) and the verb;
`[PermissionResource(resource)]` on each member of the member's enum names the resource that value stands for. The caller
needs `{resource}.{verb}` for the value the request carries, or any one of `AnyOf`, decided by `IPermissionChecker`. The
`(resource, verb)` shape of `[RequirePermission]` stays: the enum carries the resource axis, the handler the verb, so one
`RecordKind` serves `notes.list` (read) and `notes.create` (write).

**2. Fail closed.** A null member, a null member on the way to it, or a value the enum does not declare is satisfied only
by an `AnyOf` permission. Several `[RequirePermissionFor]` and the other `[Require*]` must all hold.

**3. The generator binds it; the build rejects what it cannot bind.** The handler and stream registration generators emit
a `MemberPermissionBinding<TRequest>` per attribute: the member path (for logs), `static __r => __r.Owner?.Kind switch { …
=> "properties.read", _ => null }` (null-conditional after every member that can be null) and the `AnyOf` permissions.
No reflection or boxing at run time. `AnyOf` written as `ElarionPermissions.Resource.Verb` of the same compilation, which
another generator emits, is recognised by its shape and referenced from the output, as `[VisibleWith]` does. Diagnostics:
`ELAUTH007` (path does not resolve), `ELAUTH008` (not an enum), `ELAUTH009` (an enum value without a resource; an alias of
an earlier value needs none), `ELAUTH010` (an argument the generator cannot read).

**4. The pipeline enforces it.** The authorization decorators resolve the bindings per call into
`AuthorizationRequirements.MemberPermissions` (an `init` property, so existing constructions compile), and
`ClaimsAuthorizer` evaluates them after the declared permissions, roles and claims, before named policies. A handler
whose pipeline is built without its bindings gets a requirement nothing satisfies for each missing one, so it denies.
`AuthorizeGateAsync` ignores them: they read the payload, and a payload that does not bind is answered by the payload
error, which keeps the gate's contract (what it denies, `AuthorizeAsync` denies too).

**5. The schema exports it in the client's terms.** `HandlerClientMetadata.MemberPermissions` carries the CLR member path,
the permission of each enum member by its CLR name and `AnyOf`; the generated registration emits it, through the
manifest for a referenced module (a seventh client-metadata field, written only when present). The exporter turns names
into wire forms with the application's serializer options:

```json
"requires": {
  "authenticated": true,
  "memberPermissions": [
    { "member": ["kind"], "permissions": { "property": "properties.read", "tenant": "tenants.read" }, "anyOf": ["settings.read"] }
  ]
}
```

A member the wire does not carry becomes `serverChecks: true`. The generated `rpcMethodInfo` carries `memberPermissions`
only on methods that declare one, so every other entry stays byte-identical.

**6. `canCall` decides with params, conservatively without.** `canCall(info, caller, { params })` reads the member at its
wire path and requires the mapped permission, or an `AnyOf` one. Without params it allows only what holds for every value
(an `AnyOf` permission, or every mapped permission), and otherwise refuses with the new reason `params`, naming the member.

**7. One member's limits by path.** The generated limits include `pattern` (anchored, as the server matches) and
`notBlank: true` for a string the server refuses when blank; the exporter's combined not-blank pattern
`^(?=[\s\S]*\S)(?:X)$` is reported as `notBlank` plus `^(?:X)$`. `rpcLimitsOf(method, path)` returns one member's limits
for a dotted path (`items` for a list's elements), typed for the declared paths and open to any other string, `{}` where
nothing is declared. It is emitted with `rpcLimits`, so a schema without limits stays byte-identical.

## Consequences

- A handler serving several kinds declares its gate once; the in-handler check, the swallowed Forbidden and the
  allow-list test go away, and the method's requirement reaches the schema, MCP clients' tool metadata and `canCall`.
- A new enum value is a build error until it names its resource.
- A custom `IAuthorizer` must evaluate `MemberPermissions`, like `Resources`; one that ignores it lets member-scoped
  handlers through. The default and every authorizer wrapping `ClaimsAuthorizer` evaluate it.
- The mapped permissions are not added to the permission catalog; a permission no handler requires still needs
  `[DeclarePermission]`, as for `[VisibleWith]`.
- `CallDecision` gains a case; an exhaustive `switch` over `reason` in an application must handle `params`.
- `rpcLimits` gains entries for patterned and `[Required]` string members, and `rpc-schemas.ts` imports `RpcMethods`
  whenever it emits limits.

## Rejected alternatives

- **A resolver type the generator calls** (`[RequirePermissionFrom(typeof(KindPermissions))]` with a method mapping a value
  to a permission). The pipeline could call it, but a client cannot: the mapping would not reach the schema, so `canCall`
  would stay blind — the problem this decision exists to solve.
- **A value table on the handler attribute** (`Map = ["Property=properties.read", …]`). Stringly typed, repeated on every
  handler that takes the same enum, and a new enum value would compile without a decision.
- **Full permissions on the enum members** (`[Permission("properties", "read")]`). Ties the enum to one verb; `notes.list`
  and `notes.create` would need two enums for the same kinds.
- **Folding the resolved permission into `Permissions`** so a custom authorizer needs no change. Any-of cannot be expressed
  in an all-of list without a sentinel, and the decorator would pre-decide which alternative the caller holds, splitting
  one decision across two places.
- **Evaluating it in the decorator through `IPermissionChecker`, outside the authorizer.** Bypasses a replaced authorizer
  and duplicates the 401-before-403 and global-rule ordering.
- **A separate flat `rpcConstraints` map next to `rpcLimits`.** Two copies of the same data under two names; extending
  `rpcLimits` and adding a path accessor keeps one.
- **`required` and `format` in the limits.** Requiredness comes from nullability and the generated types (ADR-0082), and
  `format` would add an entry for every `Guid` and date member.

All of these are revisable while Elarion is pre-1.0; non-enum members (strings, lists of kinds) and any-of across two
member-scoped permissions are left for a later decision.
