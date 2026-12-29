---
type: Plan
title: "Plan 0165: operating workflows, and modules a host opts into"
description: "How spec 0165 is built: an opt-in flag in the module's manifest and an attribute the host's bootstrapper reads, three modules turned opt-in, the workflow operations as a module with a UI package of its own, a job that knows its parent's resource and its trace, a retry that deletes nothing that succeeded, previews on the framework's previewable commands, repairs of many runs; with the choices made, the test seams, the slices and every file outside this plan that changes."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T19:00:00Z }
status: stable
---
# Plan 0165: operating workflows, and modules a host opts into

Creates [ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md); relies on
[ADR-0140](../docs/decisions/0140-the-module-model.md),
[ADR-0152](../docs/decisions/0152-one-composition-entry-and-generation-on-reference.md),
[ADR-0104](../docs/decisions/0104-previewable-commands.md) and [spec 0083](0083-workflows.md).

Slice 1 is what [plan 0163](0163-operating-settings.plan.md) and [plan 0164](0164-reading-the-audit-trail.plan.md) build on,
so it goes first.

## Measured

The host `tests/Elarion.AotHost`, published for macOS on arm64: 41.7 MB with the modules `Jobs`, `Devices` and
`DeviceUpdates`, 40.4 MB without `Jobs`, 38.9 MB without any. The modules were left out by dropping an assembly's manifest
from what the host's generator reads. The host then published with no other change, which shows that the mechanism below
works for the registrations, the metadata and trimming. It was not run, and nothing was tested that names a permission set.

## Decided, and open to change

1. **The flag travels in the module's manifest entry, and the host's generators filter by it.** One function takes the
   manifests of the references and the names in `OptInModules` and answers the manifests of what is composed. Every
   generator that reads manifests (bootstrapper, permission catalog, setting catalog, variant catalog) goes through it, so
   none can forget the rule. Filtering is per module and not per assembly: an assembly keeps its settings' definitions and
   package defaults when its module is left out.
2. **A part goes with its module.** A part of a known opt-in module that is not named is left out without a diagnostic;
   `ELMOD013` stays for a part of a module nobody declares.
3. **`workflows.runs.retry` is an operation of its own, not `retryFrom` without a step.** "Go on" and "repeat from here" are
   two decisions with two risks, and a host can grant the first alone.
4. **A run in trouble is no new state.** It is an open run whose last advance failed and will be tried again. The state
   stays `Running`, and the list has a filter for it. *Instead:* a state `Retrying`. Every caller that waits for the end
   of a run by its state would have to learn it.
5. **A preview is the framework's** (`IPreviewableRequest`): the repair runs and is rolled back, and the confirmed call
   carries the fingerprint of what the person saw. Nothing is written twice, and a run that went on is noticed.
6. **A job keeps its parent's resource name.** `ParentId` alone does not say whose it is, and `Elarion.Jobs` must not know
   workflows. With `workflows.runs` stored beside it, the jobs page links to the parent through the record pages of
   ADR-0317 and knows nothing more. A row without the name is a run's: only the workflows enqueued jobs for a parent before,
   and the nodes of such a build go on to do so while a deployment runs. *Instead:* the migration writes the name into the
   rows that are there. It misses the rows those nodes write afterwards, whose runs then waited for ever, and at one million
   jobs it kept every statement on the table waiting for 38 seconds, on a busy machine.
7. **A retry of a step's job is refused where the run has the answer.** Today it runs the handler again and the run never
   learns of it. The rule is in the job store, so `IJobs.RetryAsync` keeps it too. A run that has ended has no use for an
   answer either, also where its step still waits.
8. **A trace id is stored on the job as a `uuid`, without an index.** Sixteen bytes on a table where every random index
   costs claims (plan 0068). A filter by trace names a range of enqueue times and reads the jobs of it: 40 to 130 ms at one
   million jobs on PostgreSQL 18, with 434 MB of rows. The page takes the range from the record it came from, or the last 31
   days, since a failed job is kept longer than a succeeded one.

## What changes

### `Elarion.Abstractions`

- `AppModuleAttribute.OptIn`; `OptInModulesAttribute(params string[] modules)`, assembly, host only.
- `IJobStore.EnqueueAsync` takes `JobParent(string Resource, Guid Id)` in place of the parent's id. `IJobEndObserver`
  becomes `IJobParentObserver` with the `Resource` it answers for, `EndedAsync`, and `HasRecordedAsync(parentId, jobId)`: whether the parent has the job's answer or has ended.
- `JobInfo.TraceId`, `JobInfo.Parent`; `JobFilter.TraceId`.
- `WorkflowDescriptor`: its signals carry a `ValueField` (plan 0163) once that exists; until then the page offers JSON.

### `Elarion.Generators`

- `ElarionManifest.Module` gets `OptIn`; `ComposedManifests.Of(manifests, optedIn)` is the one filter.
- `AppModuleDiscoveryGenerator`: reads `OptInModules` as it reads `SwitchableModules`; the composition description gets the
  available modules. `ELMOD006` (two modules of one name) looks at composed modules only.
- `PermissionCatalogGenerator`: in the host, `ElarionPermissions` and `ElarionPermissionSets` hold composed modules only.
- New diagnostics, each an error, with the next free `ELMOD` numbers: a name in `OptInModules` without an opt-in module;
  `OptIn` together with `Schema`. The text of `ELMOD012` names the attribute when the missing module is opt-in.
- A referenced opt-in module that is not named makes no diagnostic. A line in every build of every host that uses a job
  would be switched off and then not read.

### Packages

- `JobsModule`, `DevicesModule`, `DeviceUpdatesModule`: `OptIn = true`. Their package defaults look for the module's
  handlers, as the two device packages do already; the capabilities `JobsPackageDefaults` declares per operation move
  behind that test. Their refusals no longer advise to switch the module off.
- `JobsModule` loses `[DeclarePermission("workflows.runs", …)]` and the runs in its sets.
- `Elarion.Jobs`: stream version with `trace_id uuid` and `parent_resource`, which rewrites no row. The same for the
  catalog's tables.
- `Elarion.Workflows`: `[assembly: ModulePart("Jobs")]` and the suppression of `ELMOD011` go; `Operations/WorkflowsModule.cs`
  with the sets. New: `ListWorkflows`, `RetryRun`, `RetryRuns`, `AcceptRunChanges`, `CancelRuns`.
- `WorkflowRunRepairs.RetryAsync`: position after the last record, or that of the last record when it is a failed step;
  the checks of a repair hold, and a run that is open is due now. The refusal for an undone step names the first record
  whose repetition is allowed. A run that was cancelled while it waited for a step's job repeats that step, since it missed
  the job's end. `IJobStore.FindAsync(ids)` reads the jobs of the steps at once, for the repair and for the detail of a run.
- Repairs of many: one unit of work per run, in the order of the list, 1,000 per call as in `jobs.retryMany`, the cursor
  the last run's id. The caller's token stops the call between two runs and never within one, and the call then answers, since
  a cancelled one is not recorded. A node that is killed leaves what it changed without a record, as every handler without a
  transaction does; a second record, written before the first change, would be one more per call for that case alone.
- `workflows.list` counts by one grouped statement over the runs, which gives the names the build does not know as well. It
  reads the whole table: 85 ms at one million ended runs on PostgreSQL 18. A partial index on the open and failed runs made it
  57 ms, which is not worth an index. The lists needed none either: failed runs 0.4 ms by the primary key, stalled runs under
  0.1 ms by their index, the runs of a key 52 ms, and those of a trace within seven days 269 ms.

### `src/Elarion.Workflows/web`

`@swimmesberger/elarion-workflows`: workflows and runs, a run, the preview dialog of `@swimmesberger/elarion-ui`, the signal
form; follows `workflows.changed` with the hook the jobs package has in `follow.ts`, which moves into the headless package as
its second consumer appears. Contributes the navigation item (`order: 91`), the record page for `workflows.runs`, a
related link for a trace and a search provider for a run's id and key. The jobs package regenerates its schema without the
operations on runs.

## Test seams

- Generator tests with a referenced module assembly: named, not named, misspelt, with a part, with a dependent, with the
  name of a host's own module, together with `SwitchableModules`; the permission sets of the host.
- `tests/Elarion.AotHost`: names nothing, and the smoke script checks that `jobs.list` is not served; the size goes into the
  pull request.
- The schema tool: a host with `Jobs` and without `Workflows` accepts the jobs package's UI package. This is the mismatch
  ADR-0317 describes; the first test shows it on the state before.
- Runs: the scenarios with the workflow test host and PostgreSQL, and those of FR-017 to FR-021 on SQLite as well.
- A crash between a preview and its confirmed call, and an advance that starts in between.
- Two builds: a job whose row has a parent and no resource, as a node of the build before writes it, ends and is retried.
- A change of many whose token is cancelled while its second item is under way.
- The page against a fake transport, one test per scenario of the page and the empty state.

## Slices

1. Opt-in modules in the generators and Abstractions; `Jobs`, `Devices` and `DeviceUpdates` opt in; samples and docs name
   them.
2. The module `Workflows`, split from `Jobs`, with today's operations.
3. The parent's resource and the trace id on jobs, the refusal of FR-021.
4. `retry`, the previews, the operations for many, `workflows.list` and the additions to list and detail.
5. The UI package, and the page in a sample with a workflow.

Slices 1 and 2 break consumers and belong in one release. 3 and 4 are independent of each other.

## Needs from others

- **`package-map`**: whether the packages with an operator module name a lower stability level for the module and its page
  than for the battery. The operations of a page change more often than `IJobs` does. It should also list, per package, the
  module it offers.
- **`contracts`**: the wire names stay as they are; the new operations follow them. That design lets a message wait that no
  node can read so far. A run whose advance waits for this reason is in trouble as well, and the list says so in place of
  an error; the jobs page shows such messages beside the dead ones.
- **`local-actors`**, **`node-signals`**: `workflows.changed` and `jobs.changed` are told on every node, as today.

## Edits outside this change's documents

| File | Change |
| --- | --- |
| `docs/concepts/modules.mdx`, `source-generation.mdx` | Opt-in modules beside switchable ones |
| `docs/capabilities/operating-jobs.mdx`, `devices.mdx`, `device-updates.mdx` | "Name the module" as the first step |
| `docs/capabilities/operating-workflows.mdx` (new), `workflows.mdx`, `meta.json` | The operations move to a page of their own |
| `docs/capabilities/jobs.mdx`, `durable-objects.mdx` | No operations without the module; the retry of a step's job |
| `docs/reference/attributes.mdx`, `diagnostics.mdx`, `packages.mdx` | The attribute, the diagnostics, the modules per package |
| `docs/concepts/frontend-modules/packaged-ui-modules.mdx` | A UI package comes with a module the host names |
| `docs/durable-work-review-2026-12.md` | Point 6 is answered |
| `CHANGELOG.md` | First entry of the release: add `[assembly: OptInModules(…)]`; grant `workflows:operate` |
| `.agents/skills/elarion/`, `.github/instructions/framework.instructions.md` | How a host gets the operations; the rule for a battery's module |
| `samples/Billing`, `samples/EdgeTelemetry`, `tests/Elarion.AotHost` | The line in each host |
| `package.json` (workspaces), `ci.yml`, `publish.yml` | The new UI package |
