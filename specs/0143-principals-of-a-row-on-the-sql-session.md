---
type: Specification
title: "Spec 0143: The principals of a row on the SQL session"
description: "A [ResourceFilter<T>] over a [SqlRecord] also answers which principals may access a row: a predicate over the row and a candidate's id, spliced into the statement that lists the candidates. A rule that cannot be answered completely has no such predicate."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T12:30:00Z }
status: stable
---
# Spec 0143: The principals of a row on the SQL session

## Intent

The baseline is [Resource authorization](../docs/concepts/resource-authorization.mdx#who-may-see-a-record). Mentions,
notifications and an access overview ask which principals may access a record. On EF Core `WhereAuthorizedFor` reads the
answer from the rule the list uses. On `Elarion.Sql` a `[ResourceFilter<T>]` answers the list and the point check, and the
application writes this third question by hand, with the owner, the shares and the bypass spelled out a second time. After this
change the filter answers it too.

## User scenarios

### Who may read this contact (P1)

Given a filter on `Contact` with an owner property, sharing, a bypass permission and a bypass role, and a statement that joins
the candidate accounts with the contact and splices `ContactAccess.AllowsPrincipal(directory, "u.id", ResourceOperation.Read)`:

- When a candidate owns the contact, then it is in the answer.
- When the contact is shared for reading with a candidate, or with a role the candidate is in, then it is in the answer for
  reading and not in the one for updating.
- When a candidate is in the bypass role, holds the bypass permission by a claim of its own or of a role, or is in a role the
  host's grants give the permission to, then it is in the answer.
- When the host grants the bypass permission to every authenticated caller, then every candidate is in the answer.
- When a principal is no candidate, then it is not in the answer, whatever the rule says.

### The answer agrees with the list (P1)

- When any candidate signs in and lists, then the contact is in its list exactly when the candidate was in the answer for the
  same operation.

### Whom may this selection be handed to (P2)

- When a statement asks for the candidates for whom no selected row meets `ContactAccess.DeniesPrincipal(…)`, then it reads
  those who may access every one of them. A row without an owner counts as denied.

### A rule without a complete answer (P1)

- When the filter has a `TenantProperty`, or names members in `Allow` or `Require`, then it has no `AllowsPrincipal`, and a
  statement that asks for it does not compile.
- When the directory lists ids of another type than the owner's column stores, then the call throws and names both.

## Requirements

- FR-001: A `[ResourceFilter<T>]` over a `[SqlRecord]` MUST offer `AllowsPrincipal(principals, principalId, operation, alias)`
  and `DeniesPrincipal(…)`, each a `SqlStatement` that is a complete predicate over a row and a candidate's id.
- FR-002: For a candidate the directory describes as its live principal, `AllowsPrincipal` MUST hold for a row exactly when
  `Allows` holds for that principal and operation.
- FR-003: `DeniesPrincipal` MUST hold exactly when `AllowsPrincipal` does not, `NULL` included.
- FR-004: A filter with `TenantProperty`, `Allow` or `Require` MUST NOT offer the two methods.
- FR-005: The candidate's id MUST be named with its table or alias. A name that is not `name.name` MUST be refused, and so
  MUST an alias the predicate uses itself.
- FR-006: A directory whose ids are not of the type the owner's column stores MUST be refused.
- FR-007: The operation MUST be an argument without a default, and every value MUST reach the database as a parameter.
- FR-008: Shares MUST be read by the same definition as in the list. They need PostgreSQL. The other rules MUST work on
  SQLite.

## Success criteria

- SC-001: An application lists the readers of a record without stating its rule a second time.

## Out of scope

- The members `Allow` and `Require` name, and the tenant claim
  ([ADR-0292](../docs/decisions/0292-a-sql-resource-rule-is-also-read-for-a-principal.md) says why).
- Who is a candidate: which accounts can still sign in is the application's statement.
- `HoldersOf` and `MembersOf` over an `ISqlPrincipalDirectory<TKey>`.

## Decisions

- [ADR-0292](../docs/decisions/0292-a-sql-resource-rule-is-also-read-for-a-principal.md): a predicate for the application's
  statement, and a rule without a complete answer has none.
