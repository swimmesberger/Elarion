---
type: Architecture Decision Record
title: "ADR-0274: A session section declares its type, and the schema carries it"
description: "A snapshot contributor is generic in its payload and names its section statically, so the export lists each section with its JSON schema without running a contributor, and the generated client types getSection by name; a payload type kept by hand on the client is what this replaces."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T18:00:00Z }
status: stable
---
# ADR-0274: A session section declares its type, and the schema carries it

- Status: Accepted
- Date: 2026-12-26
- Related: [spec 0119](../../specs/0119-what-a-module-no-longer-writes.md),
  [ADR-0032](0032-frontend-contribution-model.md) (the capability vocabulary in the schema)

## Context

A contributor added a named section to the capability snapshot as an `object`. Its name was an instance property and its
type was known only when it ran, so the schema said "some object" and `getSection<T>(name)` took whatever type and name
the page asserted. Every application declared the payload a second time in TypeScript, also for the sections Elarion ships,
and a member that was renamed on the server became `undefined` on the client without a word from the compiler.

## Decision

1. **A contributor is `IClientSnapshotContributor<TSection>`**, and its section name is a static member. Registering it
   states both, so whoever reads the registrations knows every section without constructing a contributor.
2. **The registration leaves a `ClientSnapshotSection`** (name, payload type, contributor) in the container. The schema
   export lists them as `capabilities.sections`, each with the JSON schema of its payload.
3. **The generated `getSection` takes a section's name and nothing else.** It has no type parameter for the payload and
   accepts no other string: there is no reason to read a section the backend does not have.
4. **A second contributor for a name is refused where it is registered**, which is now possible because the name is static.
5. **The wire does not change.** A section is still omitted when its contributor returns null.

## Consequences

- Every contributor and its registration change, and so does every `getSection<T>(name)` in an application. The types an
  application kept for its sections go.
- An application exports its schema again when it adds a section. It had to before, or the generated validators stripped
  the section; now the compiler says so.
- The sections belong to the host. The schema of one module lists none, and a module's UI package reads none.

## Rejected alternatives

- **Ship a TypeScript type for `proxyIdentity` in an npm package.** It covers one section of many, is kept by hand beside
  the C# record, and still leaves the name unchecked.
- **Learn the sections by running the contributors during the export.** A contributor reads the current user, the request
  or a database, none of which an export has.
- **Keep the untyped overload beside the typed one.** Both compile, so the unchecked one stays in use.
