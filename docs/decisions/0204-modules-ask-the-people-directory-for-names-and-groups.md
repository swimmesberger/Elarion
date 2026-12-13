---
type: Architecture Decision Record
title: "ADR-0204: Modules ask the people directory for names and groups"
description: "IPeopleDirectory in Elarion.Abstractions answers, for many string ids in one call and in the scope's tenant, the display names of people and groups and the groups each person is in; it is a shared port, a [RequiredPort] that belongs to no module and is required by every module that injects it, so the host refuses to start without one; Elarion.EntityFrameworkCore.Identity ships one over the Identity tables, with roles as groups; widening the principal directory, a port per module and an upstream people module rejected."
status: stable
---
# ADR-0204: Modules ask the people directory for names and groups

- Status: Accepted (implemented 2026-12-13)
- Date: 2026-12-13
- Related: [ADR-0153](0153-required-ports-and-extension-points.md) (required ports, the start check this one
  reuses), [ADR-0095](0095-one-resource-rule-for-list-point-check-and-complement.md) (the principal directory),
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (the composition's checks),
  [ADR-0140](0140-the-module-model.md) (dependencies derived from injected types),
  [ADR-0172](0172-module-boundaries-are-enforced-by-a-role-per-module.md) (a module reads no table of the host),
  [Packaged modules](../packaged-modules.md) (sections 5 and 14), [spec 0053](../../specs/0053-people-directory.md)

## Context

A packaged module knows people only by id: `ICurrentUser.UserId` while it handles a request, and the ids it stored
(an owner, an assignee, the target of a budget). It may not model users or tenants of its own; "tenancy and identity
come from the framework" ([Packaged modules](../packaged-modules.md), section 5). Yet nearly every module that shows
people needs two more facts the host knows and the module does not:

- **A name.** A list of budgets, a usage report or an audit view shows "Jane Doe", not an id.
- **Groups.** A budget, a grant or a share given to a group applies to its members, so the module must know which
  groups a person is in.

Elarion answers neither. `ICurrentUser` describes only the caller. `IPrincipalDirectory<TKey>` answers roles and
effective claims, as composable queries over the host's store, so that a resource rule can be inverted; it has no
names and no groups, and its queries join only into a statement on the host's own context.

Moving an existing LLM gateway into a packaged module found the gap (`FINDINGS.md`, gap 2, 2026-12-13). The module
declared a required port of its own with `NamesOfAsync(ids)`, for people and groups in one id space, and
`GroupsOfAsync(userId)`, for one person. Its budget page then asked for the groups of every account with usage, one
call per account: N+1 against the host. The concept page's open question, "how the suite models people", recommended
exactly that, a port per module, until two modules need the same people. Every module that shows people needs them.

## Decision

**1. A seam of its own: `IPeopleDirectory`** in `Elarion.Abstractions.Identity`, beside `ICurrentUser`:

```csharp
[RequiredPort]
public interface IPeopleDirectory {
    ValueTask<IReadOnlyDictionary<string, DirectoryPerson>> FindPeopleAsync(
        IReadOnlyCollection<string> ids, CancellationToken cancellationToken);

    ValueTask<IReadOnlyDictionary<string, DirectoryGroup>> FindGroupsAsync(
        IReadOnlyCollection<string> ids, CancellationToken cancellationToken);

    ValueTask<IReadOnlyDictionary<string, IReadOnlyList<string>>> GroupsOfAsync(
        IReadOnlyCollection<string> personIds, CancellationToken cancellationToken);
}

public sealed record DirectoryPerson { public required string Id { get; init; } public required string Name { get; init; } }
public sealed record DirectoryGroup { public required string Id { get; init; } public required string Name { get; init; } }
```

- **Batch first.** Every member takes many ids and answers in one call, so a page asks once per page, never once per
  row. A single-id convenience is an extension method over the batch member, not a member of the seam.
- **String ids**, as `ICurrentUser.UserId` spells a person: a module stores ids without knowing the host's key type.
  A person's id is the one `ICurrentUser.UserId` gives for that person.
- **Two kinds, two id spaces.** People and groups are asked for separately: their ids may collide (integer keys), and
  a module always knows which kind it stored.
- **An unknown id is absent**, never an error and never a placeholder: a deleted account, an id of another tenant, a
  string the host cannot parse. The module decides what to show (the id, "former member").
- **Groups are effective.** `GroupsOfAsync` lists every group a person counts as a member of, nested groups included,
  as the host defines membership; a known person in no group maps to an empty list.
- **A person is any principal the host names**: an employee, a service account, an app that signs in. The seam does
  not tell them apart.
- **Tenant-aware by scope.** The directory is resolved in the module's scope and answers in that scope's tenant, as
  every other scoped service does (`ITenantContext`); a person or group of another tenant is unknown. It is scoped,
  so an implementation may read the scope's context.
- **Names only, no contact data.** No email, no avatar, no search. Search needs a rule about who may find whom, which
  only the host can make, and a default would fail open; a module that needs a picker declares a required port of its
  own until a second module needs the same picker. A member added to the interface later breaks implementers; a
  property added to the records does not, so contact data, if it comes, is an optional property there.

**2. A shared port.** `IPeopleDirectory` carries `[RequiredPort]` but belongs to no module. A `[RequiredPort]`
declared in an assembly that is no module's (Elarion's packages, a library a module suite shares) is a **shared
port**: every module that injects it requires it. The generator already reads each module's constructor parameters to
derive its dependencies (ADR-0140); where one injects an interface marked `[RequiredPort]` that no module owns, it
records the port as a required port of the injecting module, in the module's manifest (`Module|R|global::…`) or the
bootstrapper's own list. From there everything is ADR-0153's: the composition declares it only while the module is
switched on, the start check names it in one sentence per module, and the composition document lists it:

```
The host cannot start:
- Module AiGateway requires IPeopleDirectory, and no implementation is registered.
```

A host that composes no module that injects it needs no directory, and two implementations are refused as for any
required port. Only constructor parameters count, as for dependencies; generic arguments do too
(`Lazy<IPeopleDirectory>`).

**3. A directory over Elarion's Identity package.** `Elarion.EntityFrameworkCore.Identity` ships
`IdentityPeopleDirectory<TDbContext, TUser, TRole, TKey>`, registered by the host with
`AddElarionIdentityPeopleDirectory<TDbContext, TUser, TRole, TKey>()`, as the principal directory is: a person is a
row of `users`, its name `UserName` unless the host passes a selector; a group is a role, its id the role's id and its
name the role's name; a person's groups are its `user_roles`. Ids are parsed as `TKey` (`IParsable<TKey>`); one that
does not parse is unknown. It reads through the host's context, so it sees what that context sees in the scope: the
tenant's store under a store per tenant, the host's query filters under rows per tenant. A host whose groups are not
its roles, or whose people are not Identity users, registers its own. Nothing registers a directory by default.

## Consequences

- A packaged module injects `IPeopleDirectory` and declares nothing; the host implements it once for every module,
  or calls one line on an Identity host. The trial gateway drops `NamesOfAsync` and `GroupsOfAsync` from its port,
  and its budget page asks for the groups of all accounts with usage in one call.
- The host's author learns of the need from the start check, by the same sentence as a module's own port, and from
  the composition document.
- The concept page's open question on people is answered for names and groups: the framework, not a port per module
  and not an upstream module. A picker that searches people stays a module's own port for now.
- `[RequiredPort]` gains a second home: on a module's own interface it is the module's port, on an interface no
  module owns it is shared. `ELMOD016` stays: a port declared in a compilation that runs the generator still belongs to
  a module. A library that declares a shared port references `Elarion.Abstractions` only, as Elarion's own do.
- An application module injects it too, and its host is checked the same way.
- A missing name is the module's to render; the seam never invents one.
- The SQL tier has no default: an EF-free host implements the directory over its own tables.

## Rejected alternatives

- **Widen `IPrincipalDirectory<TKey>`** with names and groups. Its queries compose only into a statement on the
  host's own store; a packaged module's handlers work on the module's context, and under module boundaries
  (ADR-0172) its role may not read the host's tables at all. It is generic in the host's key type, which a packaged
  module cannot name. Its contract is agreement with the live principal's roles and claims, which names and groups
  are not. New members would break every implementer of a seam that has nothing to do with display.
- **A required port per module** (the trial, and the concept page's recommendation). Every module redeclares the same
  two members with its own names, the host writes the same adapter once per module, and Elarion's Identity package
  cannot implement any of them. It contradicts "identity comes from the framework".
- **An upstream people module in the suite** that others depend on. It would model users, which a packaged module
  must not, and couple every module to one suite; Elarion's Identity default could not implement its contract.
- **One id space for people and groups**, as the trial's `NamesOfAsync` had. Ids of the two kinds may collide, and
  the host would have to look every id up in both places.
- **Single-id members.** They are what made the trial N+1.
- **A key type parameter** (`IPeopleDirectory<TKey>`). A packaged module does not know the host's key type; it
  stores the string `ICurrentUser` gave it.
- **A capability recorded per handler** (`ElarionCapability`), as `[Auditable]` needs an audit trail. Capabilities
  follow attributes on handlers; a directory is needed by whatever injects it, services and jobs included, and the
  required-port check already names the module and the port.
- **A fallback that answers ids as names** when the host registers nothing. A composed module that uses a
  capability without a provider refuses the host; it never falls back silently (ADR-0152).
- **No groups in the Identity default.** A stock Identity host has no other grouping than roles; answering none
  would leave every group feature of a module empty there. A host that keeps groups apart from roles registers its
  own directory.
- **Search in the seam.** See decision 1: a visibility rule the host owns, and a default that fails open.
