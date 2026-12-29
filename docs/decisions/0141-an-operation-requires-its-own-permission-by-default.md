---
type: Architecture Decision Record
title: "ADR-0141: An operation requires its own permission by default"
description: "Every handler that can refuse a call requires an authenticated caller holding the permission named like its operation, unless it declares who may call it or is [AllowAnonymous]; the host grants permissions in one line, the catalog groups them by resource and by query or command, and the operation's resource is the default of its cache tags, its cache invalidation and its audit record."
status: stable
---
# ADR-0141: An operation requires its own permission by default

- Status: Accepted
- Date: 2026-12-06
- Related: [Next generation](../next-gen.md) (decisions 9 and 10, and the open question on decision 9),
  [ADR-0009](0009-authorization-building-blocks.md) (the authorization building blocks),
  [ADR-0004](0004-handler-result-caching.md) (handler result caching),
  [ADR-0045](0045-handler-action-audit-trail.md) (the audit trail),
  [spec 0014](../../specs/0014-handler-defaults.md)
- Amends: [ADR-0124](0124-commands-invalidate-the-queries-that-read-what-they-write.md) (its resources become the
  default cache tags, where it kept the two apart)
- Amended by: [ADR-0301](0301-cached-results-leave-every-node-with-the-commit.md) (a command's default eviction is part of the commit when a query caches the resource, and follows it otherwise)

## Context

Until now a handler was open unless it said otherwise. The authorization decorator was attached only to a handler
that carried a `Require*` attribute, or that sat in the scope of `[ElarionAuthorizationDefaults]`, which then
required an authenticated caller and nothing more. A handler that a developer forgot to annotate was callable by
anyone, over every transport.

Nine applications built on the framework were read for the [next-generation concept](../next-gen.md#6-open-questions).
One declares 278 permissions, each a resource and a verb, and the resource is the first part of the operation name
in four of five cases: the convention this decision makes the default, written out by hand. Three use roles and no
permissions, and five declare neither. Frameworks that derive a permission name are common (Django, CanCanCan,
Laravel policies, Google Cloud IAM); none of the application frameworks read enforces a derived permission on an
operation that declared nothing. The nearest they come is a one-line grant of everything to a role
(`is_superuser`, `Gate::before`, `can :manage, :all`).

Two further hand-kept lists hang off the same name. `[Cacheable]` and `[CacheInvalidate]` required tags, so a
query and the commands that change what it reads had to agree on a string. `[Auditable]` recorded no resource
unless the handler named one. [ADR-0124](0124-commands-invalidate-the-queries-that-read-what-they-write.md)
already gives every operation resources, its name's prefix plus `[Reads]`/`[Writes]`, and used them only for the
generated client.

## Decision

**Every operation requires its own permission unless it declares otherwise, and its resource is the default for
its cache and its audit record.**

### 1. The operation's name, resource and kind

- The **name** is the explicit `[Handler("invoices.create")]`, or the inferred `{module}.{operation}`
  (`invoicing.createInvoice`), the name the RPC method has.
- The **resource** is the prefix of the name up to its last dot (`invoices`); `[Reads]` on a query and `[Writes]`
  on a command add to it, as ADR-0124 defines. A name without a dot has no resource of its own.
- The **kind** is *query* when the request implements `IQuery`, *command* otherwise.

### 2. The implicit requirement

A handler takes the implicit requirement, **an authenticated caller who holds the permission named like the
operation** (`invoices.create`), unless one of these holds:

- it declares who may call it: `[RequirePermission]`, `[RequirePermissionFor]`, `[RequireRole]`, `[RequireClaim]`,
  `[RequirePolicy]`, or the new `[RequireAuthenticated]` ("any signed-in caller"). A declared requirement
  **replaces** the implicit one; `[RequireResource]` says *which record*, not *who*, and adds to it;
- it is `[AllowAnonymous]`;
- it is an event consumer (see 5);
- its response cannot carry a refusal (a response that is not a `Result`). No transport dispatches such a handler,
  so only application code reaches it, and there is nothing to answer a refusal with.

The check **fails closed**: a permission nobody was granted refuses the call with `Forbidden`, an anonymous caller
gets `Unauthorized`. The permission's name needs no guessed verb: it is the operation's.

`[ElarionAuthorizationDefaults]` is removed. Its one effect, an authenticated caller by default, is now the
weaker half of the default.

### 3. The host grants permissions in one line

`AddElarionAuthorization` takes the grants:

```csharp
builder.Services.AddElarionAuthorization(grants => grants.GrantAll("admin"));
```

| Grant | Gives |
|---|---|
| `GrantAll(role)` | every permission, catalogued or not, to a role |
| `Grant(role, permissions)` | the listed permissions to a role; a catalog group keeps it one line |
| `GrantAllToAuthenticated()` | every permission to every signed-in caller |
| `GrantToAuthenticated(permissions)` | the listed permissions to every signed-in caller |
| `GrantFromClaims(claimType)` | states that the identity provider issues permission claims |

The default `IPermissionChecker` answers *authenticated, and granted or carrying the permission claim*. A host that
grants nothing, and registers no checker of its own, logs a warning at start that names the line to add. It warns
and does not refuse to start, because a host whose identity provider issues the claims works without a grant;
`GrantFromClaims()` says so and silences the warning.

### 4. The catalog groups permissions by resource and by kind

The implicit permissions join the generated catalog (`ElarionPermissions`, `IPermissionCatalog`) and the manifest,
which carries each permission's kind for other assemblies. Besides `All`, `ByResource` and `ByVerb`, the catalog
has `Queries` and `Commands`, at the top and on each resource's accessor class, so "may read everything" and "may
change invoices" stay one line:

```csharp
grants.Grant("viewer", ElarionPermissions.Queries)
      .Grant("clerk", ElarionPermissions.Invoices.Commands);
```

`{resource}.read` and `{resource}.write`, the first text of decision 9, become these two groups instead of two
permissions.

### 5. On whose behalf the application acts

The implicit requirement guards the call that **enters** the application. Once a caller is admitted, the handler
runs as an **application call**: a handler it calls in process is checked against the requirements that handler
declares, and not against the implicit one. The application, not the caller, decided to make the nested call.

The same holds where no caller enters at all:

- **An event consumer acts on behalf of the application.** A domain event was raised by a command whose caller was
  admitted; an integration event was published by a system the application trusts to publish it. The consumer is
  exempt from the implicit requirement and runs as an application call. A requirement it declares still applies,
  and a delivery scope has no caller to satisfy it.
- **A scheduled job, an actor's event relay and an `[AllowAnonymous]` handler** also run as application calls.
- Application code starts one with `ApplicationCall.Begin()` at an entry point of its own that serves no caller (a
  hosted service that sends commands), never around code that serves a caller.

### 6. Cache and audit default to the resource

- `[Cacheable]` without tags caches under the operation's resources. A query with no resource and no tag is
  `ELCACHE002`.
- A command invalidates the cache of its resources, in the `Global` scope, after it succeeds. The invalidation is
  attached only when the host registers a handler cache, so an application without one pays nothing. A cacheable,
  singleton or event-consuming handler gets none. `[CacheInvalidate]` without tags names the same resources and,
  declared, requires the cache as before.
- `[Auditable]` records the operation's resource as the record's resource type unless `[Auditable(Resource = …)]`
  or `IAuditScope.SetResource` names another. `IAuditScope.SetResourceId(id)` adds the id and keeps that type.

## Consequences

- **Every host must grant.** An application that upgrades refuses every call it does not serve anonymously until
  it adds a grant line. The start warning names the line; the samples carry it.
- Handlers that were open become closed. Health checks, sign-in and other public operations need `[AllowAnonymous]`.
  A singleton handler that takes the implicit requirement is `ELSG013`, because the check is per caller: it gets
  `[AllowAnonymous]` or a scoped lifetime.
- Every handler that can refuse gets the authorization decorator, so every call pays for one check. An in-process
  call of a handler that declares nothing skips it.
- A global authorization rule now reaches every call that enters the application, without
  `[ElarionAuthorizationDefaults]`. It does not run for an in-process call of a handler that declares nothing.
- Permission names are operation names. A renamed operation renames its permission: role grants that list
  permissions by name must follow, which the generated catalog's accessors turn into a build error.
- The schema and the generated client list the operation's permission in each method's requirements, and the
  `unauthorized` and `forbidden` errors on every operation that takes the requirement.
- A command now invalidates its resources even when nothing caches them, which costs one tag eviction per
  successful command on a host with a handler cache, and evicts across all users of a tenant. A command whose
  writes must not evict declares `[Writes(IncludeNameResource = false)]`.
- ADR-0124's statement that resources and cache tags are separate no longer holds by default: the resources are
  the default tags. Explicit tags still work and still differ when declared.

## Rejected alternatives

- **`{resource}.read` and `{resource}.write` as the permission** (decision 9's first text). It guesses a verb: no
  surveyed framework stops at two, and the platforms that enforce by default use one permission per operation.
  The two verbs survive as the catalog's `Queries` and `Commands` groups.
- **An authenticated caller as the only default** (decision 10 alone). It leaves "who may do this" undeclared on
  most handlers, which is what the permission convention exists to fix.
- **Refuse to start without a grant.** A host whose identity provider issues the permission claims needs no grant,
  and a start check that knows the claims is not possible. The warning and `GrantFromClaims()` cover it.
- **Check the implicit permission on every in-process call.** Every nested operation would have to be granted to
  every caller of the outer one, and a job or a consumer could call nothing. The caller is authorized where it
  enters.
- **Keep `[ElarionAuthorizationDefaults]` as an opt-in.** Two authorization models with opposite defaults, and the
  closed one would stay the one applications forget.
- **Make the implicit invalidation require the cache.** Every application would have to register a handler cache
  to run any command.
