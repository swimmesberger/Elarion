---
type: Specification
title: "Spec 0053: the people directory"
description: "IPeopleDirectory tells a module the display names of people and groups and the groups each person is in, for many ids in one call and in the scope's tenant; it is a shared port, so a host that composes a module that injects it refuses to start without one; Elarion.EntityFrameworkCore.Identity ships one over the Identity tables."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T12:00:00Z }
status: stable
---
# Spec 0053: the people directory

A packaged module knows people by id only: the `ICurrentUser.UserId` of the caller and the ids it stored. Before this
spec, Elarion answered a person's roles and claims ([the principal directory](../docs/concepts/resource-authorization.mdx))
but not their name or their groups, so every module that shows people declared a required port of its own for it
([Cross-module communication](../docs/concepts/cross-module-communication.mdx) is the baseline for required ports).
Why it is shaped this way, and what was rejected, is in
[ADR-0204](../docs/decisions/0204-modules-ask-the-people-directory-for-names-and-groups.md).

## Intent

A module shows "Jane Doe" and "Finance" instead of ids, and applies what was given to a group to its members, without
modelling users or groups and without declaring a port for it. It asks the host's **people directory** for the names
of many people or groups, and for the groups of many people, in one call each, so a page costs one call however many
rows it shows. The host implements the directory once for every module, or takes the one over Elarion's Identity
package, and learns at its first start that it must, from a sentence that names the module.

## User scenarios

### A module names the people and groups it stored (P1)

A module injects `IPeopleDirectory`; the host's directory knows person `p1` ("Jane Doe"), person `p2` ("Sam Roe") and
group `g1` ("Finance").

- Given ids `p1`, `p2` and `x`, when the module asks for people, then it gets `p1` and `p2` with their names, and `x`
  is absent.
- Given id `g1`, when the module asks for groups, then it gets `g1` named "Finance"; and when it asks for people with
  `g1`, then `g1` is absent.
- Given an empty set of ids, when the module asks, then it gets an empty answer.
- Given the same id twice, when the module asks, then it gets that id once.

### A module learns the groups of many people at once (P1)

`p1` is in `g1` and `g2`, `p2` is in no group, `x` is unknown.

- Given ids `p1`, `p2` and `x`, when the module asks for their groups in one call, then `p1` maps to `g1` and `g2`,
  `p2` maps to no group, and `x` is absent.

### A host without a directory refuses to start (P1)

Module `AiGateway` injects `IPeopleDirectory` in a handler or a service.

- Given a host that composes the module and registers no directory, when it starts, then it refuses with
  "Module AiGateway requires IPeopleDirectory, and no implementation is registered."
- Given two modules that inject it and no directory, when the host starts, then it refuses with one sentence per module.
- Given two directories registered, when the host starts, then it refuses, naming both.
- Given the module switched off, when the host starts without a directory, then it starts.
- Given a host whose modules do not inject it, when it starts without a directory, then it starts.
- Given a composed host, when its composition document is written, then the module lists `IPeopleDirectory` among
  its required ports.

### A host on Elarion's Identity package takes the directory as it is (P2)

The host maps the Identity model on its context and calls `AddElarionIdentityPeopleDirectory<…>()`. A user "jane" is in
the roles "Finance" and "Staff".

- Given jane's id as `ICurrentUser.UserId` spells it, when a module asks for people, then it gets jane named by her
  user name; given a name selector, it gets the name the selector reads.
- Given a role's id, when a module asks for groups, then it gets the role named by its role name.
- Given jane's id, when a module asks for her groups, then it gets the ids of "Finance" and "Staff".
- Given an id that is not a valid key, when a module asks, then the id is absent, and nothing throws.
- Given a host whose context filters users per tenant, when a module asks in tenant A for a user of tenant B, then
  the user is absent.
- Given a host that registered a directory of its own before the call, when it calls
  `AddElarionIdentityPeopleDirectory`, then its own directory is kept.

### A module's tests use a directory that holds given people (P3)

- Given a reference host that registers the in-memory directory of `Elarion.Testing` with two people and a group,
  when the module's handler names them, then it gets the names given.

## Requirements

- **FR-001**: `Elarion.Abstractions` MUST define `IPeopleDirectory` with three members, each taking a set of string
  ids and a cancellation token: the people among them with their names, the groups among them with their names, and
  for each known person the ids of the groups it is in.
- **FR-002**: A person's id MUST be the string `ICurrentUser.UserId` gives for that person.
- **FR-003**: An id the directory does not know, or cannot read, MUST be absent from the answer, and MUST NOT make the
  call fail.
- **FR-004**: A known person in no group MUST map to an empty list of groups.
- **FR-005**: The groups of a person SHOULD be every group the person counts as a member of, nested groups included.
- **FR-006**: People and groups MUST be asked for by separate members, so an id is never looked up as both.
- **FR-007**: Every member MUST answer in one call for any number of ids, an empty set and repeated ids included.
- **FR-008**: The directory MUST answer in the tenant of the scope it is resolved in; a person or group of another
  tenant MUST be absent.
- **FR-009**: `[RequiredPort]` on an interface that belongs to no module MUST make every module that injects that
  interface through a constructor parameter, generic arguments included, require it.
- **FR-010**: A host that composes a switched-on module requiring `IPeopleDirectory` MUST refuse to start without
  exactly one implementation, with the sentence of a module's own required port.
- **FR-011**: A host whose switched-on modules do not inject `IPeopleDirectory` MUST NOT require one.
- **FR-012**: The composition document MUST list a shared port among the required ports of each module that
  requires it.
- **FR-013**: Elarion MUST NOT register a directory by default.
- **FR-014**: `Elarion.EntityFrameworkCore.Identity` MUST provide `AddElarionIdentityPeopleDirectory<TDbContext, TUser,
  TRole, TKey>()`, which registers a directory over the Identity tables unless one is registered: a person is a user,
  named by its user name or by a selector the host passes; a group is a role, identified by the role's id and named by
  its name; a person's groups are its roles.
- **FR-015**: The Identity directory MUST read through the host's context, so it sees what that context sees in the
  scope, its query filters included.
- **FR-016**: Each member of the Identity directory MUST answer with a fixed number of statements, whatever the number
  of ids.
- **FR-017**: `Elarion.Testing` MUST provide an in-memory directory a test fills with people, groups and memberships.
- **FR-018**: The single-id lookups a module needs MAY be extension methods over the batch members.

## Success criteria

- **SC-001**: A packaged module that names people and groups declares no port of its own for it.
- **SC-002**: Naming every row of a page of people or groups, and finding every person's groups for it, costs one call
  to the directory each, whatever the number of rows.
- **SC-003**: A host that misses the directory learns it at its first start, from a sentence that names the module and
  `IPeopleDirectory`.
- **SC-004**: A host on Elarion's Identity package gets a working directory with one line.

## Out of scope

- Searching the directory (pickers, mentions): who may find whom is the host's rule. A module that needs a picker
  keeps a required port of its own.
- The members of a group, and contact data (email, avatar, phone).
- A directory over the SQL tier's own tables: an EF-free host implements it.
- Moving the trial's module onto the directory; it is outside the repository.
- The module template: its module does not show people, so its README and reference host stay as they are.
- Caching the directory's answers.

## Decisions

- [ADR-0204](../docs/decisions/0204-modules-ask-the-people-directory-for-names-and-groups.md): the people directory,
  the shared port, and the Identity default.
- [ADR-0153](../docs/decisions/0153-required-ports-and-extension-points.md): the required-port check it reuses.
