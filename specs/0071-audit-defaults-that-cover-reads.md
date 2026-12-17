---
type: Specification
title: "Spec 0071: audit defaults that cover reads"
description: "[ElarionAuditDefaults(Reads = true)] on an assembly or a module class audits every handler in scope that is not a command, queries included, without [Auditable] on each; the default stays commands only, event consumers are never covered and one handler opts out with [Auditable(Enabled = false)]."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T22:20:00Z }
status: draft
---
# Spec 0071: audit defaults that cover reads

## Intent

The published page [Audit trail](../docs/concepts/auditing.mdx) is the baseline: `[assembly: ElarionAuditDefaults]`
audits every command handler in scope, and a query is audited only where its handler carries `[Auditable]`. An
application that must answer who saw what, as one that holds health data must, then repeats `[Auditable]` on every
query, and a query that is forgotten is not audited and nothing says so. This change lets the defaults cover reads:
one declaration on the assembly or on a module class audits every handler in scope that is not a command, and a
handler that must stay out says so itself.

## User scenarios

### A module's reads are audited without an attribute on each (P1)

A developer declares that reads are audited once, and every query of the scope writes an audit record.

- Given an assembly with `[assembly: ElarionAuditDefaults(Reads = true)]`, when a query handler in it runs, then one
  audit record is written for the call, as if the handler carried `[Auditable]`.
- Given the same assembly, when a handler runs whose request is neither a command nor a query, then one audit record
  is written for the call.
- Given the same assembly, when a command handler runs, then one audit record is written for the call, as before.
- Given a module class with `[ElarionAuditDefaults(Reads = true)]` in an assembly without the attribute, when a query
  handler of that module runs, then one audit record is written, and a query of another module writes none.

### An application that audits commands keeps its trail (P1)

A developer who already uses the defaults upgrades and sees no new records.

- Given an assembly with `[assembly: ElarionAuditDefaults]`, when a query handler in it runs, then no audit record is
  written.
- Given the same assembly, when a handler runs whose request is neither a command nor a query, then no audit record
  is written.

### One handler stays out (P2)

A developer keeps a read that is called very often, and discloses nothing, out of the trail.

- Given defaults with `Reads = true`, when a query handler carries `[Auditable(Enabled = false)]`, then no audit
  record is written for it.
- Given an assembly with `Reads = true` and a module class with `[ElarionAuditDefaults]` without it, when a query of
  that module runs, then one audit record is written: the module does not take away what the assembly asks for.

### Deliveries are not reads (P2)

- Given defaults with `Reads = true`, when an event consumer in scope handles a delivery, then no audit record is
  written.

## Requirements

- FR-001: `ElarionAuditDefaultsAttribute` MUST have a `Reads` property of type `bool` that is `false` unless set.
- FR-002: Under defaults with `Reads = true`, every handler in scope whose request is not an `ICommand` MUST be
  audited as if it carried `[Auditable]`, whether its request is an `IQuery` or neither.
- FR-003: Under defaults without `Reads = true`, a handler whose request is not an `ICommand` MUST NOT be audited by
  the defaults.
- FR-004: Command handlers MUST be audited under the defaults whatever `Reads` says.
- FR-005: Event consumers MUST NOT be audited by the defaults.
- FR-006: Reads MUST be audited for a handler when the declaration on its assembly or the declaration on its module
  class sets `Reads = true`.
- FR-007: `[Auditable(Enabled = false)]` on a handler MUST keep it out of the audit trail under every default.
- FR-008: An explicit `[Auditable]` on a query handler MUST audit it with or without the defaults, as before.

## Success criteria

- SC-001: An application audits all its reads with one declaration and no change to a handler.
- SC-002: An application that had the defaults before the change writes the same records after it.
- SC-003: Every handler that is not audited under read defaults says so in its own source.

## Out of scope

- A record per row a query answers. A handler that must name the rows adds them through `IAuditScope`.
- Naming the resource a query read: `IAuditScope.SetResourceId`, as for a command.
- A switch at run time, on the host or per tenant.
- Sampling, or leaving out reads by rate.

## Decisions

- [ADR-0228](../docs/decisions/0228-audit-defaults-can-cover-reads.md): audit defaults can cover reads.
- [ADR-0045](../docs/decisions/0045-handler-action-audit-trail.md): the audit trail, which this amends.
