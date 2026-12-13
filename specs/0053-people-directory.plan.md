---
type: Plan
title: "Plan 0053: the people directory"
description: "How spec 0053 is built: IPeopleDirectory and its records in Abstractions, shared ports recorded by the module dependency discovery and declared like a module's own, the Identity directory, the in-memory directory for tests, docs and tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T12:00:00Z }
status: draft
---
# Plan 0053: the people directory

How [spec 0053](0053-people-directory.md) is built. The decision and its rejected alternatives are in
[ADR-0204](../docs/decisions/0204-modules-ask-the-people-directory-for-names-and-groups.md). Built on 2026-12-13.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `Identity/IPeopleDirectory.cs` (`[RequiredPort]`), `DirectoryPerson`, `DirectoryGroup`; `Identity/PeopleDirectoryExtensions.cs` (`FindPersonAsync`, `FindGroupAsync`, `GroupsOfAsync(string)`, FR-018); the remarks of `RequiredPortAttribute` name shared ports |
| `src/Elarion.Generators` | `ModuleDependencyDiscovery` records injected shared ports per module; `PortManifestGenerator` and the bootstrapper add them to the module's ports |
| `src/Elarion.EntityFrameworkCore.Identity` | `IdentityPeopleDirectory<TDbContext, TUser, TRole, TKey>`, `IdentityPeopleDirectoryOptions<TUser>` (the name selector), `AddElarionIdentityPeopleDirectory` |
| `src/Elarion.Testing` | `InMemoryPeopleDirectory` |
| `docs/` | a new `capabilities/people-directory.mdx` (listed in `meta.json`), pointers from `capabilities/current-user.mdx`, `capabilities/identity.mdx`, `concepts/cross-module-communication.mdx` (shared ports), `concepts/resource-authorization.mdx` (a pointer from the principal directory), `packaged-modules.md` (sections 5, 12, 14), `reference/packages.mdx` (the Identity and Testing rows) |
| `CHANGELOG.md` | Added: the people directory, shared ports, the Identity directory, the in-memory directory |

## The contract

```csharp
namespace Elarion.Abstractions.Identity;

[RequiredPort]
public interface IPeopleDirectory {
    ValueTask<IReadOnlyDictionary<string, DirectoryPerson>> FindPeopleAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken);
    ValueTask<IReadOnlyDictionary<string, DirectoryGroup>> FindGroupsAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken);
    ValueTask<IReadOnlyDictionary<string, IReadOnlyList<string>>> GroupsOfAsync(IReadOnlyCollection<string> personIds, CancellationToken cancellationToken);
}
```

Dictionaries are keyed ordinally. `Elarion.Abstractions` references `RequiredPortAttribute` from its own
`Modules` namespace; it runs no Elarion generator, so `ELMOD016` does not apply to it.

## Shared ports in the generator

- `ModuleDependencyDiscovery.Read` already walks every constructor parameter type of a type declaration, generic
  arguments included. Where a parameter type is an interface from another assembly, carries
  `Elarion.Abstractions.Modules.RequiredPortAttribute`, and `ModuleMembership.OwnerOfReferencedType` finds no owner, it
  adds the type's fully qualified name to a new `Injection.SharedPorts` (sorted, distinct). An interface a module owns
  stays what it is today, a dependency on that module.
- `CollectSharedPorts` (tracked as `ModuleSharedPorts`) maps each injection to its consumer module as for dependencies and yields, per module, the shared ports
  it requires: `EquatableArray<Port>` with `IsRequired: true`. A part's injections belong to the part's module.
- `PortManifestGenerator` writes them with the compilation's declared ports, so a packaged module's assembly carries
  `Module|R|global::Elarion.Abstractions.Identity.IPeopleDirectory` in its manifest; `HostReferences` already reads that
  key. The bootstrapper concatenates them with `PortDiscovery.Collect` for its own compilation's modules. From there
  the existing path declares them inside the module's switch gate (`RequirePort`), the start check reports them, and
  the composition description lists them. Ports are distinct per module and type and sorted, so the output stays
  deterministic.
- The incremental pipeline keeps equatable values only (fully qualified names), per
  `.github/instructions/generators.instructions.md`.

## The Identity directory

- `FindPeopleAsync`: parse each id with `TKey.TryParse` (`IParsable<TKey>`, invariant culture), drop the ones that do
  not parse, one `Where(ids.Contains(user.Id))` query projecting the id and the selector (default `user.UserName`);
  a null or empty name falls back to the id. Keys are formatted back with `ToString()`, which is how Identity's
  `UserManager.GetUserIdAsync` spells the id `ICurrentUser.UserId` holds; the answer is keyed by the id as the caller
  passed it, so a Guid in upper case still matches.
- `FindGroupsAsync`: the same over `TRole`, name `role.Name`.
- `GroupsOfAsync`: one query over `IdentityUserRole<TKey>` for the parsed ids, grouped in memory; every known person
  that has no role gets an empty list, which needs the users query too (two statements, FR-016).
- Registered scoped, unless a non-keyed `IPeopleDirectory` is already registered (then nothing is added, the options
  included). The selector is an `Expression<Func<TUser, string?>>` passed to the registration and held in a singleton
  `IdentityPeopleDirectoryOptions<TUser>`, which builds the id-and-name projection once.

## The in-memory directory

`InMemoryPeopleDirectory` in `Elarion.Testing`: `AddPerson(id, name, params string[] groupIds)`, `AddGroup(id, name)`,
the three members over dictionaries, thread-safe for a test host. Registered by a test as a singleton
`IPeopleDirectory`.

## Tests

| Scenario | Test |
|---|---|
| Names of people and groups, absent ids, empty set, repeated ids (P1) | `Identity/PeopleDirectoryContract.cs`, run by `InMemoryPeopleDirectoryTests` and `IdentityPeopleDirectoryTests` |
| Groups of many people (P1) | the same contract tests |
| Host without a directory; two modules; two directories; module off (the gate); no module injects it (P1) | `Hosting/SharedPortTests.cs` (composed hosts and the bootstrapper's output, as `RequiredPortTests`) |
| Composition document lists the shared port (P1) | `SharedPortTests`: the bootstrapper's description carries it in the module's `RequiredPorts` |
| Injected through a constructor, a generic argument, from a part; a port a module owns is recorded once; the manifest is reused after an irrelevant edit | `Hosting/SharedPortTests.cs` |
| Identity: user name, selector, roles as groups, a user's roles, an id that does not parse, a registered directory kept (P2) | `Identity/IdentityPeopleDirectoryTests.cs`, PostgreSQL through Testcontainers like `PrincipalDirectoryIntegrationTests`, skipped without Docker |
| Identity: an id answered as the caller spelled it; a user of another tenant is absent (P2) | the same class, with a tenant query filter on the users of the test context |
| Fixed number of statements (FR-016) | the same class, counting commands with a `DbCommandInterceptor` |
| In-memory directory in a host (P3) | the contract tests' in-memory run; `SharedPortTests.AHostWithADirectory_Starts_AndTheModuleGetsIt` |

## Validation

`make check`; `dotnet build Elarion.slnx -c Release`; `dotnet test --project tests/Elarion.Tests/Elarion.Tests.csproj -c Release`;
`dotnet pack Elarion.slnx -c Release --no-build`; the website build and link check for the changed pages.
No benchmark: nothing on the request path changes.
