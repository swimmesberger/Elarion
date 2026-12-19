---
type: Architecture Decision Record
title: "ADR-0239: A handler can be audited without requiring a trail"
description: "[Auditable(RequiresTrail = false)] audits a handler where the host keeps an audit trail and lets it run unrecorded where the host keeps none; its capability use is optional, so the start check refuses no host for it. It is for the operations of a module that a package ships, which cannot know its host."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-18T17:00:00Z }
status: stable
---
# ADR-0239: A handler can be audited without requiring a trail

- Status: Accepted (implemented 2026-12-18)
- Date: 2026-12-18
- Amends: [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md), where it says that every recorded
  capability use is a requirement of the host
- Related: [ADR-0045](0045-handler-action-audit-trail.md) (the audit trail),
  [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md) (durable jobs),
  [spec 0082](../../specs/0082-operating-jobs.md) (operating jobs, FR-006)

## Context

`[Auditable]` on a handler records a use of the capability *Auditing*. The start check
([ADR-0152](0152-one-composition-entry-and-generation-on-reference.md)) refuses a host that has such a use and no audit
trail, and names the handler. That is right for an application's own handler: its author wrote `[Auditable]` because
the record is required, and a host that silently drops it would be a defect.

The Jobs module ([spec 0082](../../specs/0082-operating-jobs.md)) ships in `Elarion.Jobs` and is composed by every host
that references the package. Its operations that change something, such as `jobs.retryMany`, must be recorded in the
audit trail *of a host that has one* (FR-006). With plain `[Auditable]`, every host that runs jobs and keeps no trail
would refuse to start. A module that a package ships cannot know whether its host keeps a trail, and it must not force
one on it.

## Decision

1. **`AuditableAttribute.RequiresTrail`**, `true` unless set. `[Auditable(RequiresTrail = false)]` attaches the audit
   decorators as always: in a host with a trail the handler is recorded like any audited handler, the denied call and
   the failed one included.
2. **`ElarionCapabilityUse.IsOptional`.** The generator records the use of such a handler as optional. The start check
   skips optional uses, so no host is refused for them. A package's default registration still counts the use, so a
   host that references a trail's package gets the trail without a further call.
3. **Without a trail the handler runs unrecorded.** `IAuditScope` is there in every host that composes the module and
   reports that it is not active, so the handler adds its details without a check of its own.
4. **It is for a module that a package ships.** An application's own handler keeps the default: a missing trail there
   stays a refused start.

## Consequences

- A host with jobs and without a trail starts, and the operations of the Jobs module work unrecorded. The published
  page says so, because "audited" would otherwise be read as a guarantee.
- A host that later adds a trail gets the records without a change to the module.
- The capability contract has a second kind of use. The start check, and anything that lists a host's requirements,
  has to tell them apart; today only *Auditing* has an optional form.
- An application can write `RequiresTrail = false` on its own handler and lose records in a host without a trail. The
  attribute's documentation names the case it is for; no analyzer forbids the other.

## Rejected alternatives

- **The handlers write to the trail themselves** when one is registered. This loses what the decorator records
  before and around the handler: a call that authorization denied, and a failure after the handler returned.
- **No audit for the module's operations.** A host with a trail would then not learn who retried a thousand jobs.
- **The module requires a trail.** Every host with jobs would need an audit trail to start.
- **A separate package `Elarion.Jobs.Auditing`** that adds the audited handlers. Two sets of handlers for the same
  operations, and a package for one attribute.
- **Making every `[Auditable]` optional.** An application that forgets its trail would run unaudited without a word.
