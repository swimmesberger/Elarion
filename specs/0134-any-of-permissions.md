---
type: Specification
title: "Spec 0134: A permission with alternatives"
description: "[RequirePermission] takes AnyOf, as [RequirePermissionFor] and [VisibleWith] do: the caller needs the named permission or any one of the alternatives, at the gate, on a client-event topic, in the exported schema and in canCall."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T15:00:00Z }
status: stable
---
# Spec 0134: A permission with alternatives

## Intent

The baseline is [Declaring requirements](../docs/concepts/authorization.mdx#declaring-requirements). A list that two screens
pick from, such as the cost types an incoming invoice and a settlement both use, belongs to neither screen's permission.
Several `[RequirePermission]` on one operation must all hold, so an application either checks by hand in the handler, and then
the generated client knows nothing of it, or requires one permission and leaves the other screen without its list.

`[RequirePermissionFor]` and `[VisibleWith]` already say "this permission, or any one of these" with `AnyOf`. After this change
`[RequirePermission]` says it with the same property and the same meaning, and the gate, the exported schema and the client
agree about it.

## User scenarios

### A catalogue is readable with either of two permissions (P1)

Given `[RequirePermission("costTypes", Verbs.Read, AnyOf = [ElarionPermissions.SupplierInvoices.Read])]` on an operation:

- When a caller holds `costTypes.read`, or holds `supplierInvoices.read`, then the operation runs.
- When a caller holds neither, then the answer is `forbidden`, also when the request does not bind.
- When nobody is signed in, then the answer is `unauthorized`.
- When the operation carries a second `[RequirePermission]`, then a caller needs one permission of each.

### A screen knows before the call (P1)

Given the client generated from that application's schema:

- When `canCall` is asked for a caller who holds either permission, then it allows the call.
- When it is asked for a caller who holds neither, then it refuses with `reason: 'permission'` and names `costTypes.read`.

### A topic is readable with either of two permissions (P2)

Given the same attribute on a client event:

- When a caller who holds only the alternative subscribes, then the subscription is accepted.

### A mistake is a build error (P2)

- When an alternative is an expression the build can not read, or blank, then the build reports `ELAUTH010` and names the
  handler or the event.

## Requirements

- FR-001: `[RequirePermission]` MUST take `AnyOf`, a list of `{resource}.{verb}` permissions, and MUST be satisfied by the
  permission it names or by any one of them.
- FR-002: Several `[RequirePermission]` on one operation MUST each be satisfied, with or without `AnyOf`.
- FR-003: The requirement MUST hold for operations and stream operations, on every transport, and in the check that answers
  before a request binds.
- FR-004: The alternatives MUST be decided by the permission checker, so a host's grants, a checker of its own and a
  permission ceiling apply to them.
- FR-005: Only the permission the attribute names MUST join the owning module's permission catalog. An alternative MUST NOT.
- FR-006: An alternative MUST accept a string constant and `ElarionPermissions.Resource.Verb` of the same project. Anything the
  build can not read, and a blank text, MUST be the error `ELAUTH010`.
- FR-007: The exported schema MUST list each such requirement in the method's `requires.anyOfPermissions` as one list, the named
  permission first, and MUST NOT list it in `requires.permissions`. A method without one MUST NOT have the member.
- FR-008: The generated client MUST carry `anyOfPermissions` in `rpcMethodInfo` unchanged, and `canCall` MUST require one
  permission of every list. A refusal MUST name the first of the list.
- FR-009: A client event MUST take the same attribute with the same meaning, and `ClientEventTopicOptions.RequirePermission` MUST
  take the alternatives for a topic registered by hand.
- FR-010: An application's own `IAuthorizer` MUST NOT compile unchanged against requirements it could misread: it has to handle
  the alternatives, or refuse.

## Success criteria

- SC-001: An operation two screens share needs no permission check in its handler.
- SC-002: No page repeats a permission of such an operation to decide whether to show it.

## Out of scope

- Any-of across kinds, such as a permission or a role. A host grants a permission to the role, or names a policy.
- Alternatives in a manifest's `when`, which names one permission. A page asks `canCall`.
- `AnyOf` on `[RequireRole]`.

## Decisions

- [ADR-0283](../docs/decisions/0283-a-permission-requirement-carries-its-alternatives.md): why the alternatives sit on the
  attribute, and why the requirement type changes instead of gaining a second list.
