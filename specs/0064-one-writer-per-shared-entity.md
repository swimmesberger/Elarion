---
type: Specification
title: "Spec 0064: one writer per shared entity"
description: "A shared-kernel entity names the module that writes it with [WrittenBy]; the build warns about a write in another module's code or in code under no module, leaves reads alone, and warns about an attribute that names no writer."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T13:00:00Z }
status: draft
---
# Spec 0064: one writer per shared entity

## Intent

The published page [Solution structure](../docs/concepts/solution-structure.mdx) is the baseline: entities every module
joins live under no module, and then every module may also write them. After this change an entity can name the one
module that writes it, and the build reports the writes that stand elsewhere, without restricting a read.

## User scenarios

### A module writes another module's rows (P1)

- Given an entity with `[WrittenBy("Companies")]`, when a handler of the Banking module creates one, assigns a member
  of one, or adds, updates or removes one, then the build warns at that place and names both modules.
- Given the same code in the Companies module, then nothing is reported.
- Given a static helper under no module that writes the entity, when it is built, then the build warns there.

### A module reads another module's rows (P1)

- Given the same entity, when the Banking module queries, joins or projects it, or refers to it from a row of its own,
  then nothing is reported.

## Requirements

- **FR-001**: `[WrittenBy("Name")]` on an entity MUST name its writing module, also when the entity, the writer and the
  writing code are in different assemblies.
- **FR-002**: A write in the code of another module MUST be reported as `ELMOD032`, a warning, once per write: creating
  the entity, assigning a member, changing a collection a member holds, the change tracker's methods and entry, the
  set-based EF Core and bulk operations, and the SQL session's writes of a row.
- **FR-003**: Reading MUST NOT be reported, a projection into the entity inside a query included.
- **FR-004**: A write in code under no module MUST be reported as `ELMOD033`, a warning, except in the methods of an
  entity with the same writer, in EF Core contexts and entity configurations, and in test projects.
- **FR-005**: An attribute that names no writer MUST be reported as `ELMOD034`, a warning.

## Success criteria

- **SC-001**: An application without the attribute builds with the same diagnostics as before.

## Out of scope

- Writes the check cannot see: a method of the entity that changes it, SQL text, reflection (listed in the ADR).
- A check at run time, and making a writer mandatory.

## Decisions

- [ADR-0107](../docs/decisions/0107-a-shared-entity-names-the-module-that-writes-it.md): a shared entity names the
  module that writes it.
