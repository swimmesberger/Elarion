---
type: Architecture Decision Record
title: "ADR-0317: A battery's operator module is opt-in, and every battery keeps its own"
description: "The operations and the page with which a person operates a battery are a module in the battery's own package, which its author declares opt-in and a host composes by naming it in [assembly: OptInModules]. Jobs, Devices and DeviceUpdates become opt-in; Settings, AuditTrail and Workflows join them. What their pages share, a navigation section, record pages, related links and a search by id or trace, is in the headless UI package."
status: stable
---
# ADR-0317: A battery's operator module is opt-in, and every battery keeps its own

- Status: Accepted
- Date: 2026-12-28
- Amends: [ADR-0140](0140-the-module-model.md) (the author declares nothing about composition),
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (a referenced module is composed)
- Amended by: [ADR-0326](0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md) (the row on tenants: a
  caller in no tenant needs the module's permission `allTenants`)
- Related: [ADR-0112](0112-elarion-ships-ui-components.md) and
  [ADR-0214](0214-a-module-is-one-folder-with-its-backend-and-its-ui-package-at-every-stage.md) to
  [ADR-0216](0216-the-application-places-modules-contributions.md) (UI packages),
  [ADR-0217](0217-modules-bundle-their-permissions-into-permission-sets-the-host-grants-to-roles.md) (permission sets),
  [ADR-0234](0234-mcp-serves-the-operations-the-host-chooses.md) (MCP tools are named by the host),
  [ADR-0239](0239-a-handler-can-be-audited-without-requiring-a-trail.md),
  [ADR-0318](0318-the-audit-trail-names-the-tenant-and-has-a-reader.md),
  [durable work, a review](../durable-work-review-2026-12.md) (point 6),
  [spec 0163](../../specs/0163-operating-settings.md), [spec 0164](../../specs/0164-reading-the-audit-trail.md),
  [spec 0165](../../specs/0165-operating-workflows.md)

## Context

A person can operate jobs, devices and device updates on a page. Settings, the audit trail and workflows have none:
settings have a manager and no operation, the audit trail is written and never read, and workflow runs have operations
and no page.

The three modules that exist show two faults of the pattern before three more are built on it.

- **A reference composes the operations.** `Elarion.Workflows` and `Elarion.DurableObjects` reference `Elarion.Jobs`.
  A host that wanted one alarm therefore gets operations that retry and cancel every job. Nobody holds their
  permissions until the host grants them, but `GrantAll` grants them, and the way out is a switch:
  `[assembly: SwitchableModules("Jobs")]` and a configuration value. MCP tools have been opt-in since ADR-0234 for the
  same reason.
- **Workflows are a part of the Jobs module.** `Elarion.Workflows` declares `[assembly: ModulePart("Jobs")]`, and the
  Jobs module declares the permissions of `workflows.runs.*`, which its package does not know. Whoever may cancel a job
  may repair a run. The Jobs UI package ships a schema with the operations on runs in it, and the build compares that
  schema with what the host composes (ADR-0215), so by the text of that check a host with jobs and without workflows does
  not match.

Every further battery makes both worse. A module `Settings` that is composed on reference would also take that name from
every application that has a module `Settings` of its own (`ELMOD006`).

## Decision

### The pattern

1. **A battery's operations and page are a module in the battery's own package.** `Elarion.Settings` has the module
   `Settings`, `Elarion.Auditing` the module `AuditTrail`, `Elarion.Workflows` the module `Workflows`, as
   `Elarion.Jobs` has `Jobs`. Each has its UI package in `web/` (ADR-0215). There is no package or module that gathers
   them.
2. **Such a module is opt-in.** Its author declares it, `[AppModule("Jobs", OptIn = true)]`, and the host names the ones
   it wants:

   ```csharp
   // The pages and operations this application has for its operators. Without the line it has none of them.
   [assembly: OptInModules("Jobs", "Workflows", "Settings", "AuditTrail")]
   ```

   A referenced opt-in module that is not named is not composed: no operation, client event, permission, permission set
   or JSON metadata of it reaches the host or the exported schema, and trimming removes its handlers. The battery works as
   before. The composition description lists the module as available. Its UI package is still copied with the others: the
   host's build copies them before the host is compiled, when nothing can know the names, and a pipeline that builds the web
   application first copies without compiling at all. The export reports such a copy as unused and does not check it.
3. **What the author declares is a fact about the package, not about the application.** ADR-0140 took the module kind
   from the author because the author cannot know which application needs the module. That still holds. `OptIn` says
   something the author does know: the package does its work without this module. A package that exists for its module's
   operations (`Elarion.Agents`, a packaged business module) does not declare it, and a reference composes it as before.
4. **An opt-in module owns no tables.** The tables of a battery that is used belong to its package's migration stream and
   exist whether or not the module is composed. `OptIn` together with `Schema` is a build error in the module's own project, because
   leaving such a module out would leave out its migrations.
5. **A mistake is a build error.** A name in `OptInModules` that no referenced opt-in module has is an error, and so is
   the name of a module that is composed anyway: a typing error would otherwise be a page that is missing without a
   word. A module that depends on an opt-in module the host does not name is the error it is today (`ELMOD012`), whose
   text then says which name to add. A part of an opt-in module that is not composed is left out with it.
   A module may reference the package of an opt-in module (`ELMOD018` does not report it): the rule exists because such a
   reference makes every host compose the other module, and this one composes nothing. `Elarion.Workflows` runs steps as
   jobs and has a module of its own, and a packaged business module enqueues jobs. The other module's own types stay out of
   reach (`ELMOD002`).
6. **The attribute is read at build time.** `SwitchableModules` and `OptInModules` answer two questions: may
   configuration switch it off, and does the application have it. A module can be in both.

`Jobs`, `Devices` and `DeviceUpdates` become opt-in. All three packages already work without their module: that is what
their switch leaves today. `Workflows` becomes a module of its own with the sets `workflows:read` and
`workflows:operate`, keeps the names of its operations, and leaves the Jobs module, its sets and its schema.

### What every operator module has in common

| Rule | Why |
| --- | --- |
| Two permission sets, `Read` and `Operate`; `Operate` holds what `Read` holds | A host grants the same two words for every battery, `ElarionPermissionSets.Settings.Read` |
| Each operation requires the permission of its name; nobody holds one until granted | ADR-0141 |
| What changes something is `[Auditable(RequiresTrail = false)]` and names the record it changed | The record's audit entries are found by its resource and id |
| In a tenant of a shared store: that tenant's records; a change that reaches other tenants is `Forbidden` with `<module>.application_wide`. Under a store per tenant: the tenant's store; where nothing is kept outside a tenant, `Forbidden` with `<module>.tenant_required` | The rule jobs and workflows follow today |
| A change to many records takes the list's filter, refuses an empty one, can count without changing, changes at most a documented number and says whether more match | The rule of the Jobs module |
| Operations are on the wire, on connections and offered to MCP; what answers a secret is not on MCP; none is offered to an agent of the application | The rule of the Devices module |

### What the pages share

The shared parts are in `@swimmesberger/elarion-ui-headless`, because that is where the shell contract is. They bind
framework contracts and carry no look (ADR-0112).

7. **One place in the navigation.** Every operator module's item names the section `elarion.operations`. The headless
   package exports the section, `operationsSection`, and the application's shell contributes it, so the application
   decides where it stands and what it is called. An item whose section nobody contributes shows at the top.
8. **Record pages.** A new extension point, `shellRecordPages`, says which page shows a record of a resource:
   `{resource: "jobs", to: "~/$id"}`. The bound component `RecordLink` renders a link when a page the caller may open
   exists, and the plain id otherwise. An application's module contributes its own (`invoices`), so an audit entry leads
   to the invoice.
9. **Related links.** A second point, `shellRelatedLinks`, says what else exists about a record:
   `{label, to: "~/?resource=$resource&id=$id", needs: ["resource", "id"]}`. The component `RelatedLinks` gets what a page
   knows about its record (resource, id, trace id, time) and renders the links whose needs are met. The audit page
   contributes "Audit entries", the jobs page "Jobs of this trace", and an application places the component on its own
   detail pages. The address of a link is data and no function, so the registry resolves it against the module's mount
   as it does a navigation item's (ADR-0201).
10. **Finding a thing.** The existing `shellSearchProviders` gets what it lacks: a provider's `search` receives the
    client transport and the caller's capabilities beside the signal, and a hit's `to` is resolved against the mount. Each
    operator module contributes a provider that answers exact ids, keys and trace ids, and never a full-text search.
11. **A trace id is kept where a record is kept.** An audit record has one, a workflow run has its caller's trace parent
    and does not answer it, and a job loses it when its message is deleted. A job stores its trace id, 16 bytes and
    without an index: a job's page shows it, and a search by trace names a time range that the job's id serves.

### Which batteries get a page

| Battery | Page | Reason |
| --- | --- | --- |
| Jobs, queues, schedules, dead messages | has one | |
| Devices, device updates | has one | |
| Settings | spec 0163 | Changing a value today needs an application's own operation per setting |
| Audit trail | spec 0164 | It is written for people to read, and nothing reads it |
| Workflows | spec 0165 | A stalled run waits for a person |
| App passwords and service accounts | yes, a module `AppPasswords`, later | "Which keys still work, who holds them, when was one last used, revoke it" is asked in an incident. The services exist (`ListAllAsync`, `IServiceAccounts`). Issuing answers a secret and stays off MCP |
| Tenants under a store per tenant | yes, a module `Tenants`, later | Creating, suspending and migrating a tenant is a person's work, and a tenant whose store is behind is refused until somebody acts. Without a store per tenant a tenant is the application's own record |
| Mail and webhooks | with their own design | They follow this decision |
| Resource grants | no | "Who may see this" is asked on the resource, whose page is the application's. A list of all grants names ids that mean nothing without it |
| Idempotency | no | A key is a record of an answer already given. Nobody acts on one |
| Blobs | no | A blob means something only through the record that names it, and browsing by key would pass over that record's authorization |
| Key ring, leases, caching, rate limits, Web Push, journals | no | They need an alert and a health check, not a person who steers them. A consumer that fails is a queue, and queues are on the Jobs page |

## Consequences

- An application that uses the Jobs, Devices or DeviceUpdates operations has to add one line. Without it the build
  breaks where it names their permission sets or imports their UI packages. One that grants a set by its name in a string,
  or offers the module's operations to MCP or an agent, does not start. One that does none of these, because it grants
  everything, single permissions or by claims, loses the operations without an error, and a caller gets `404`. The changelog
  says so first.
- A role that holds `jobs:operate` no longer operates workflow runs. The host grants `workflows:operate`.
- The native binary of the repository's AOT host (macOS, arm64) is 41.7 MB with the three modules, 40.4 MB without `Jobs`
  and 38.9 MB without any. That was measured by dropping the modules in the host's generator, which is also how this
  decision is built, and the host published without other changes. Three percent for one module is welcome and not the
  reason: the reason is what a host serves.
- `Elarion.Settings` gains the dependencies a module has (the core package and the paging contracts). A host has the core
  package anyway.
- Three packages join the ones whose UI package has to be built before `dotnet pack`.
- `SearchProvider.search` changes its second parameter. No package contributes a provider today.
- An application that wants everything on one page can still build one: every operation is callable, and the UI packages'
  routes mount where the application puts them.

## Rejected alternatives

- **One operator module or package for all batteries.** It would be one line for a host and one page to look at. It
  would also reference every battery, so a host with settings alone would get jobs, devices and workflows with their
  tables, or the package would need a way to find out what is there. One permission set would span all of them.
- **A second package per battery** (`Elarion.Jobs.Operations`). It is opt-in by its nature. It doubles the number of
  packages for a difference in composition and not in dependencies, which is no reason for a package
  ([consolidation](../consolidation.md)). It also separates the operations from the internals they read.
- **Composed on reference, gated by permissions, switched off by configuration.** This is today's state. It is fine for
  the host that wants the module, and the host that does not know it has it is the one with the problem.
- **Every packaged module is opt-in.** One rule without an author's word. An application references a business module to
  have it, and would have to say so twice.
- **Opting in at start**, `builder.AddElarion(elarion => elarion.UseModule("Jobs"))`. The schema, the typed client, the
  permission constants and the registrations are generated at build time and would have to hold modules the application
  may not have. Trimming could remove none of them.
- **`ComposeModules` as the attribute's name.** It reads as if a module that is not listed were not composed, which is
  true of opt-in modules alone.
- **UI entries for the links between pages.** ADR-0214 lets a UI package export a link component that another module
  renders. The audit page knows the resource of an entry only when it shows it, and it cannot depend on the UI package of
  every module that has records. `shellNavigation` and `shellSearchProviders` are the closest extension points: the first has no
  record in it, the second answers what a person types.
- **A trace index on jobs.** Every job would pay for it on the hottest table of the framework, for a question asked a few
  times a month and answered within a time range without it.
