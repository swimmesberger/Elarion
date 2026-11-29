---
type: Architecture Decision Record
title: "ADR-0126: Handlers may share an idempotent operation"
description: "[Idempotent(Operation = \"name\")] puts every handler that names the operation in one key space, so a key used through one command replays through another; the handlers must agree on success type, scope and fingerprint (ELIDEM006)."
status: draft
---
# ADR-0126: Handlers may share an idempotent operation

- Status: Proposed (implemented 2026-11-29)
- Date: 2026-11-29
- Related: [ADR-0021](0021-idempotency.md) (idempotency), [ADR-0022](0022-inbox-idempotent-event-consumers.md) (the
  inbox reuses the decorator), [ADR-0123](0123-after-commit-work.md) (after-commit work does not run on a replay)

## Context

`IdempotencyDecorator` discriminates a stored key by the handler's request type (`IdempotencyStoreKey.Operation`), so
two `[Idempotent]` handlers that receive the same client key never collide. That is right for unrelated commands and
wrong for one action reachable by two commands. A consuming application finalises an invoice either with
`invoices.finalise` or, where an approval is required, with `invoices.approve`, which finalises too; a retry of either
must answer the finalised document, whichever command ran first. Because `[Idempotent]` could not express that, the
application kept its own key column on the invoice and its own replay, conflict and post-commit logic. Everything else
it needed `[Idempotent]` already offered: a required key, a fingerprint that binds the key to one request, replay of the
stored answer, a global scope, a configurable retention, and (with ADR-0123) no post-commit work on a replay.

## Decision

`IdempotentAttribute` gains `string? Operation`. Every handler that names the same operation shares one key space: the
decorator uses `policy.Operation ?? typeof(TRequest).FullName` as the store key's operation. Without it nothing changes.

- **The generator** passes the name through the generated policy (`IIdempotencyPayloadPolicy.Operation`, a default
  interface member returning `null`, so a hand-written policy keeps compiling). A blank name is `ELIDEM005`.
- **The handlers of one operation must agree** (`ELIDEM006`, error) on what a replay depends on:
  - the success type, because each replays the other's stored answer through its own policy's deserializer;
  - `Scope`, because the owner part of the key is derived from it;
  - `Fingerprint`, because one handler would otherwise store an empty fingerprint the other compares against.
  Retention, conflict behavior and failure storage may differ: they govern how one call is handled, not whether a
  stored answer fits.
- **The fingerprint is unchanged**: the SHA-256 of the request's JSON. A retry through the other command matches only
  when both request types serialize alike. That is the intended strictness: a key that arrives with a different request
  is `idempotency.key_reused`, as within one handler. Requests that differ by design either converge or both set
  `Fingerprint = false`.
- The check runs over the handlers of one compilation. An operation shared across assemblies is not checked; the docs
  say to keep one operation's handlers in one module.

## Consequences

- One action reachable by several commands is idempotent across all of them with an attribute property, and an
  application can drop a hand-rolled operation-key column with its replay and conflict queries.
- The operation name is a new string namespace in the idempotency store, next to request type names; a name that
  equals some other handler's request type full name would share its key space. Names like `invoices.finalise` cannot.
- Within the retention window a replay answers the stored snapshot taken at commit, not a fresh read. After it, a retry
  runs the handler again, whose own state check (already finalised) decides. Both were true before for one handler.
- Retention matters more for an operation that replaces a key kept on a domain row, because that key never expired.
  Adoption showed this, so `RetentionHours = IdempotentAttribute.Permanent` was added: the store writes no expiry, the
  purge skips the row, and `ELIDEM003` now also rejects a finite retention large enough to overflow the expiry
  (above 1 000 000 hours). Keeping the key on the row stays right when the key is domain data (shown, audited,
  queried); the idempotency store is a replay cache that knows no application table, so a key anchored to a domain row
  was not added.

## Rejected alternatives

- **Key the store by the method name instead of the request type.** Every existing stored key would change meaning,
  and two names for one action would still be two spaces.
- **Fingerprint over a declared subset of members** (to match differently shaped requests). It adds a member-selection
  language for a case the two requests can avoid by having the same shape; revisit if it appears.
- **Infer sharing from an identical request type.** Two handlers cannot share a request type (one handler per request),
  and a shared shape is not a shared action.
- **Check across assemblies through the manifest.** Possible, but the manifest carries RPC methods, not idempotency
  policies; one action's commands live in one module in practice.
