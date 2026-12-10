---
type: Specification
title: "Spec 0014: handler defaults"
description: "What a developer gets from a handler that declares nothing: it requires an authenticated caller holding the permission named like its operation, the host grants permissions in one line, a command invalidates the cache of its resource, and a cached query and an audit record name that resource."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T12:00:00Z }
status: stable
---
# Spec 0014: handler defaults

This spec changes what the published pages [Authorization](../docs/concepts/authorization.mdx),
[Caching](../docs/capabilities/caching.mdx) and [Auditing](../docs/concepts/auditing.mdx) describe, which is the
baseline: a handler is open unless it carries a requirement or sits in the scope of
`[ElarionAuthorizationDefaults]`, `[Cacheable]` and `[CacheInvalidate]` need tags, and an audit record names no
resource unless the handler does. Why this changes, and what was rejected, is in
[ADR-0141](../docs/decisions/0141-an-operation-requires-its-own-permission-by-default.md). It builds decisions 9
and 10 of [Next generation](../docs/next-gen.md).

## Intent

A handler that declares nothing is safe and does the expected thing. It requires an authenticated caller who holds
the permission named like its operation, so a forgotten annotation refuses a call instead of opening it, and the
developer writes no permission by hand. The host says in one line who holds permissions. The operation's resource,
the prefix of its name, is also what a cached query is stored under, what a command evicts and what the audit
record names, so the developer names none of them unless they differ.

## User scenarios

### A handler that declares nothing requires its operation's permission (P1)

- Given a handler `[Handler("invoices.create")]` that declares no requirement, when an anonymous caller calls it,
  then the call is refused as unauthorized and the handler does not run.
- Given the same handler, when an authenticated caller who holds no grant and no `invoices.create` claim calls it,
  then the call is refused as forbidden.
- Given the same handler and a host that grants every permission to the role `admin`, when a caller in that role
  calls it, then the handler runs.
- Given a handler with a bare `[Handler]` named `CreateInvoice` in the module `Invoicing`, when the requirement is
  read, then the permission is `invoicing.createInvoice`.
- Given a handler that declares `[RequirePermission]`, `[RequireRole]`, `[RequireClaim]`, `[RequirePolicy]`,
  `[RequirePermissionFor]` or `[RequireAuthenticated]`, when it is called, then only what it declares is checked.
- Given a handler that declares only `[RequireResource]`, when it is called, then its operation's permission is
  checked as well as the resource.
- Given a handler marked `[AllowAnonymous]`, when an anonymous caller calls it, then it runs.

### A host grants permissions in one line (P1)

- Given `AddElarionAuthorization(grants => grants.GrantAll("admin"))`, when a caller in the role `admin` is checked
  for any permission, then it holds it; a caller in no granted role does not.
- Given `Grant("clerk", ElarionPermissions.Invoices.Commands)`, when a clerk is checked, then it holds the commands
  of `invoices` and nothing else.
- Given `GrantAllToAuthenticated()`, when an authenticated caller is checked, then it holds every permission, and
  an anonymous caller holds none.
- Given a host that grants nothing and registers no permission checker of its own, when it starts, then a warning
  is logged that names the grant line; given a grant, `GrantFromClaims()` or a custom checker, no warning is logged.

### The catalog lists the operations' permissions (P2)

- Given handlers that declare nothing, when the catalog is generated, then it lists each operation's permission,
  with an accessor on its resource's class, and none for an `[AllowAnonymous]` handler.
- Given a query and a command, when the catalog is generated, then `ElarionPermissions.Queries` lists the query's
  permission and `ElarionPermissions.Commands` the command's, and each resource class has its own `Queries` and
  `Commands`.
- Given a module in a referenced assembly, when the host's catalog is generated, then its operations' permissions
  are grouped by kind as the module's own are.

### Calls the application makes are not checked against the caller (P1)

- Given an admitted handler that calls another handler in process that declares nothing, when the inner handler is
  called, then its operation's permission is not checked.
- Given the same nested call to a handler that declares a requirement, when the inner handler is called, then its
  declared requirement is checked.
- Given an event consumer, when an event is delivered, then the consumer runs without a requirement and its
  in-process calls are application calls.
- Given a scheduled job, when it runs, then it runs as an application call.

### The operation's resource is the default for cache and audit (P2)

- Given a query `invoices.list` with `[Cacheable]` and no tags, when its answer is cached, then it is cached under
  `invoices` and under every resource its `[Reads]` names.
- Given a command `invoices.create` without cache attributes and a host with a handler cache, when it succeeds, then
  the cache of `invoices` is evicted for every user; given a host without a handler cache, the command runs without
  a cache.
- Given a command with `[CacheInvalidate]` and no tags, when it succeeds, then the cache of its resources is evicted.
- Given a query with a name without a dot, `[Cacheable]`, no tags and no `[Reads]`, when it is built, then the
  build fails with `ELCACHE002`.
- Given an `[Auditable]` command `invoices.create` that names no resource, when its record is written, then the
  record's resource type is `invoices`; given it calls `IAuditScope.SetResourceId("42")`, then the record also has
  the id `42`.

## Requirements

- **FR-001**: A handler whose response can carry a refusal MUST require an authenticated caller who holds the
  permission named like its operation, unless it declares a caller requirement, is `[AllowAnonymous]`, or consumes
  an event.
- **FR-002**: The operation's permission MUST be the explicit `[Handler]` name, or the inferred name prefixed with
  the camel-cased module name.
- **FR-003**: A declared `[RequirePermission]`, `[RequirePermissionFor]`, `[RequireRole]`, `[RequireClaim]`,
  `[RequirePolicy]` or `[RequireAuthenticated]` MUST replace the implicit requirement; `[RequireResource]` MUST NOT.
- **FR-004**: `[RequireAuthenticated]` MUST require an authenticated caller and nothing else.
- **FR-005**: A permission no grant and no claim gives MUST refuse the call as forbidden; an anonymous caller MUST
  be refused as unauthorized.
- **FR-006**: `AuthorizationOptions` MUST offer `GrantAll`, `Grant`, `GrantAllToAuthenticated`,
  `GrantToAuthenticated` and `GrantFromClaims`, configured through `AddElarionAuthorization`.
- **FR-007**: The default permission checker MUST answer that an authenticated caller holds a permission when a
  grant gives it or the caller carries the permission claim, and MUST answer that an anonymous caller holds none.
- **FR-008**: A host with no grant and no permission checker of its own MUST log a warning at start.
- **FR-009**: `[ElarionAuthorizationDefaults]` MUST be removed.
- **FR-010**: The generated catalog MUST list each operation's implicit permission, MUST group permissions by kind
  in `Queries` and `Commands`, at the top and per resource, and MUST carry the kind across assemblies.
- **FR-011**: A handler admitted by the authorization check, an event consumer, an `[AllowAnonymous]` handler, an
  actor's event relay and a scheduled job MUST run as an application call, in which the implicit requirement of an
  in-process call is not checked and a declared requirement is.
- **FR-012**: `[Cacheable]` without tags MUST cache under the operation's resources; with neither, the build MUST
  fail with `ELCACHE002`.
- **FR-013**: A command that is not cacheable, not a singleton and not an event consumer MUST evict its resources
  in the global scope after it succeeds when a handler cache is registered, and MUST run without one when none is.
- **FR-014**: `[CacheInvalidate]` without tags MUST evict the operation's resources.
- **FR-015**: An audit record MUST name the operation's resource when neither `[Auditable(Resource = …)]` nor
  `IAuditScope.SetResource` names one, and `IAuditScope.SetResourceId` MUST set the id and keep that type.
- **FR-016**: A singleton handler that takes the implicit requirement MUST be reported as `ELSG013`, with a message
  that names `[AllowAnonymous]`.
- **FR-017**: The schema and the generated client MUST list the operation's permission in the method's
  requirements and mark it as requiring authentication, and MUST declare the `unauthorized` and `forbidden` errors.
- **FR-018**: The samples MUST build and pass their tests with the defaults, each host with its grant line.

## Success criteria

- **SC-001**: A handler without any authorization annotation cannot be called by an anonymous caller over any
  transport.
- **SC-002**: The Billing sample's handlers declare no permission and no cache tag, and its host grants
  permissions in one line.
- **SC-003**: A host that would refuse every call because nothing is granted says so in its log at start.

## Out of scope

- The discovery of JSON contexts and `ELRPC016` as an error (decision 11 of Next generation).
- Moving the grant line into a composition entry (slice C of Next generation).
- Row-level rules and resource filters, which are unchanged.
- A check that the identity provider issues the claims a host relies on.

## Decisions

- [ADR-0141](../docs/decisions/0141-an-operation-requires-its-own-permission-by-default.md): an operation requires
  its own permission by default.
- [ADR-0124](../docs/decisions/0124-commands-invalidate-the-queries-that-read-what-they-write.md): the resources of
  an operation.
