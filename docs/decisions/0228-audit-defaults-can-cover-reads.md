---
type: Architecture Decision Record
title: "ADR-0228: Audit defaults can cover reads"
description: "[ElarionAuditDefaults(Reads = true)] on an assembly or a module class audits every handler in scope that is not a command, queries included, as if it carried [Auditable]; the default stays commands only, event consumers are never covered, and a handler opts out with [Auditable(Enabled = false)]; auditing every read always, a separate attribute, a host-wide switch and a record per row read rejected."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T22:10:00Z }
status: draft
---
# ADR-0228: Audit defaults can cover reads

- Status: Proposed (implemented 2026-12-17)
- Date: 2026-12-17
- Amends: [ADR-0045](0045-handler-action-audit-trail.md), where it says that queries are never audited by defaults
- Related: [ADR-0145](0145-framework-stores-on-the-sql-session.md) (the trail on the SQL session),
  [ADR-0229](0229-a-sealed-audit-trail.md) (a trail whose changes show),
  [spec 0071](../../specs/0071-audit-defaults-that-cover-reads.md)

## Context

ADR-0045 made `[ElarionAuditDefaults]` cover command handlers only: a read is audited where its handler carries
`[Auditable]`, a decision per handler. That fits an application whose audit trail answers "who changed what".

An application that holds data about people's health, or other data whose disclosure is itself the incident, must
answer "who saw what" as well. With the rule of ADR-0045 it puts `[Auditable]` on every query by hand, and a query
that someone forgets is not audited and nothing says so. A default that has to be repeated on every handler fails
open.

## Decision

1. **`[ElarionAuditDefaults(Reads = true)]` also audits every handler in scope that is not a command**, as if it
   carried `[Auditable]`: a handler whose request is an `IQuery`, and one whose request is neither an `ICommand` nor
   an `IQuery`. What is not known to be a read is not left out because of that.
2. **`Reads` is `false` unless it is set.** `[assembly: ElarionAuditDefaults]` keeps meaning what it meant, and an
   application that audits commands does not start writing a record per read after an upgrade.
3. **Event consumers stay outside the defaults.** A delivery has no caller.
4. **The assembly and the module class both declare it, and reads are audited where either says so.** A module adds
   reads for itself; it cannot take away what the assembly asks for. One handler opts out with
   `[Auditable(Enabled = false)]`, which is visible at the handler and in review.
5. **A read is recorded like any audited invocation**: one record per call, with the outcome, denials included,
   written before the answer is returned. A handler names the record it read with `IAuditScope.SetResourceId`.

## Consequences

- An application with `Reads = true` writes one row per read. A list screen that polls writes many: the retention
  window and the opt-out are what keep the table in bounds, and both are the application's to set.
- The record says that a query ran, by whom and on which resource type. It does not list the rows a list query
  answered; a handler that must say so adds them with `IAuditScope.AddDetail`.
- A successful read whose record cannot be written fails, because the record is written inside the call.
- The success recorder sits outside the handler cache, so an answer served from the cache is audited too.
- A handler whose request is neither marker is audited under `Reads = true` and not without it, as before.

## Rejected alternatives

- **Auditing every read under `[ElarionAuditDefaults]` always.** One rule. Rejected: it would multiply the audit
  table of every application that has the attribute today, without it asking.
- **A second attribute, `[ElarionReadAuditDefaults]`.** Rejected: two attributes with the same scope rules and the
  same opt-out, for one more boolean.
- **A switch on the host** (`AddElarionAuditing(o => o.AuditReads = true)`). Rejected: which handlers are audited is
  decided at compile time and shows in the module's schema; a runtime switch would attach decorators the build did
  not see, and a module could not state that its reads are audited wherever it runs.
- **A record per row a query answers.** It is what "who saw this record" needs for lists. Rejected as a default: the
  pipeline does not know what a response's rows are, and a list of five hundred rows would write five hundred
  records. It stays the handler's call, through `IAuditScope`.
- **Letting a module switch reads off under an assembly that asks for them.** Rejected: the opt-out would then be
  one attribute on a module class, far from the handlers it silences.
