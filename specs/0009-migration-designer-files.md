---
type: Specification
title: "Spec 0009: old migration Designer files carry no entities"
description: "What an EF Core application gets from Elarion.EntityFrameworkCore.Design: Designer files older than the newest few lose their copy of the model's entities when a migration is added, only where the generated SQL is proven unchanged."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T13:30:00Z }
status: draft
---
# Spec 0009: old migration Designer files carry no entities

This spec adds a design-time package to the EF Core tier described on the published
[Entity Framework Core](../docs/capabilities/entity-framework.mdx) page. Why it is shaped this way, and what was
rejected, is in [ADR-0134](../docs/decisions/0134-old-migration-designer-files-carry-no-entities.md).

## Intent

`dotnet ef migrations add` writes the whole model into every migration's Designer file. An application with a
hundred migrations compiles and stores a hundred copies of its model: the compiler needs the memory for all of them,
the repository grows by a model copy per migration, and nothing reads most of them again. A developer who references
`Elarion.EntityFrameworkCore.Design` keeps writing migrations as before; when a migration is added, the Designer
files older than the newest few lose their entities, each only after the SQL that depends on its model was generated
with and without them and came out identical. No migration's `Up`, `Down` or id changes, and a database migrates
exactly as it did.

## User scenarios

### Add a migration and have the older Designer files lose their entities (P1)

- Given an application with four migrations and the default setting, when a fifth is added, then the Designer files
  of the first three hold no entity, the fourth and the fifth are as EF Core wrote them, and the command says how
  many files it rewrote.
- Given a rewritten Designer file, then its `[DbContext]` and `[Migration]` attributes, its class and its statements
  about the model as a whole (the product version, sequences) are as they were, byte for byte, including the byte
  order mark and the line endings.
- Given a migration whose `Up` inserts data without column types, when a later migration is added, then its Designer
  file keeps its entities and the command names the file and the operation.
- Given a migration whose `Down` deletes data without column types, when a later migration is added, then the
  Designer file of the migration **before** it keeps its entities and the command says why.
- Given a provider that reads the model for an operation no migration states (a column drop on SQLite, a seeded
  identity column on PostgreSQL), when a later migration is added, then the Designer file that operation is generated
  against keeps its entities.
- Given a Designer file that already holds no entity, when a migration is added, then the file is not touched.
- Given `dotnet ef migrations add --dry-run`, then no Designer file changes.
- Given a copy of a Designer file under `bin` or `obj`, when a migration is added, then the copy is not touched.

### Keep more Designer files whole, or none of this (P2)

- Given `ElarionWholeMigrationDesigners` set to 10 in the project file, when a migration is added, then the newest
  ten Designer files, the new one included, keep their entities.
- Given `ElarionWholeMigrationDesigners` set to 1, 0 or text, then two stay whole.
- Given `ElarionSlimMigrationDesigners` set to `false`, when a migration is added, then EF Core's own scaffolder
  runs and no Designer file changes.

### Remove a migration without losing the snapshot (P1)

- Given the two newest Designer files whole, when the newest migration is removed, then the command works as in
  EF Core.
- Given the Designer file before the newest holds no entity, when the newest migration is removed, then the command
  fails before it changes a file, and says to restore the snapshot from version control and to delete the
  migration's two files.

### See which operations tie a migration to its model (P2)

- Given `migrationBuilder.InsertData`, `UpdateData` or `DeleteData` through an overload without column types, when
  the project builds, then `ELEFC003` is reported as Info on the method name and names the parameter to pass.
- Given `AddColumn`, `AlterColumn` or a `CreateTable` column without `type:`, or `AlterColumn` without `oldType:`,
  when the project builds, then `ELEFC004` is reported as Info and names the missing argument.
- Given the operations `dotnet ef migrations add` writes, a data operation with column types, raw SQL, or a method
  of the same name on another type, then nothing is reported.

## Requirements

- **FR-001**: Saving a migration MUST leave the migration's own file, every migration id and the model snapshot as
  EF Core wrote them.
- **FR-002**: A Designer file MUST lose its entities only when the SQL of its migration's `Up` and of the next
  migration's `Down`, generated against its model with and without entities, is identical for a direct migrate and
  for an idempotent script.
- **FR-003**: A Designer file that fails FR-002 MUST stay unchanged, and the command MUST name the file and the
  operation list that differs.
- **FR-004**: The newest Designer files MUST keep their entities: as many as `ElarionWholeMigrationDesigners` says,
  the migration being added included, and never fewer than two.
- **FR-005**: A rewritten Designer file MUST differ from the original only by the removed entity statements and the
  blank lines between them; encoding, byte order mark and line endings MUST be kept.
- **FR-006**: A dry run MUST NOT change a Designer file.
- **FR-007**: Files under `bin` and `obj` MUST NOT be rewritten.
- **FR-008**: `dotnet ef migrations remove` MUST fail, before it changes a file, when the model it would write into
  the snapshot comes from a Designer file without entities while the snapshot has entities; the message MUST say how
  to remove the migration by hand.
- **FR-009**: `ElarionSlimMigrationDesigners=false` MUST leave EF Core's scaffolder in place.
- **FR-010**: Referencing the package MUST be the only step: `dotnet ef` MUST find the design-time services without
  code in the application.
- **FR-011**: `ELEFC003` MUST be reported for `InsertData`, `UpdateData` and `DeleteData` of `MigrationBuilder`
  through an overload without column types, and MUST NOT be reported for an overload with them.
- **FR-012**: `ELEFC004` MUST be reported for `AddColumn`, `AlterColumn` and `ColumnsBuilder.Column` without a
  `type` argument or with a null one, and for `AlterColumn` without `oldType`.
- **FR-013**: `ELEFC003` and `ELEFC004` MUST have severity Info, and SHOULD NOT be raised by Elarion for a migration
  that exists already.
- **FR-014**: The package MUST NOT be needed at run time and SHOULD be referenced with `PrivateAssets="all"`.

## Success criteria

- **SC-001**: An application with a hundred migrations compiles two copies of its model in Designer files, not a
  hundred.
- **SC-002**: The script that migrates an empty database to the newest migration, and the script that reverts it,
  are the same before and after a Designer file is rewritten.
- **SC-003**: A developer never chooses which Designer file may be rewritten, and never checks one by hand.

## Out of scope

- Squashing migrations into a new baseline.
- Rewriting the newest Designer file to reuse the snapshot, which would make a migration's pull request small; see
  the rejected alternatives of ADR-0134.
- Languages other than C# for migrations.
- A command that rewrites Designer files without adding a migration; the first `dotnet ef migrations add` after the
  package is referenced does it for every older file.
- Changing what `git diff` or a pull request shows for a Designer file; the published page gives the
  `.gitattributes` line.

## Decisions

- [ADR-0134](../docs/decisions/0134-old-migration-designer-files-carry-no-entities.md): old migration Designer files
  carry no entities.
- [ADR-0081](../docs/decisions/0081-one-migration-plan.md): EF migrations run as steps of
  the migration plan.
