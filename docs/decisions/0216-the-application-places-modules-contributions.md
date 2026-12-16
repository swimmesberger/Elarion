---
type: Architecture Decision Record
title: "ADR-0216: The application places modules' contributions"
description: "The application decides where a module's contribution goes, its rank, any field of the point's payload and whether it shows, by contribution id in the registry's options, typed against the point; a placement naming no contribution of its point fails resolution; the module's order stays its default, and its id and when stay its own."
status: stable
---
# ADR-0216: The application places modules' contributions

- Status: Accepted (implemented 2026-12-16)
- Date: 2026-12-14
- Related: [ADR-0032](0032-frontend-contribution-model.md),
  [ADR-0201](0201-a-packaged-module-s-navigation-follows-where-the-application-mounts-it.md),
  [ADR-0215](0215-a-packaged-module-carries-its-ui-package-in-its-nuget-package.md)
- Implemented by: [spec 0063](../../specs/0063-packaged-module-ui-in-nuget.md)

## Context

A module contributes to the application's extension points: a navigation item, a dashboard widget, a row action
([ADR-0032](0032-frontend-contribution-model.md)). Each contribution carries an `order`, and the registry sorts by it,
then by id. The module chooses the number. For a module the application owns, that is the application's choice in
another file. For a packaged module it is not: two applications that compose the TimeTracking module may want its
navigation item first, last, in a "Work" section, or not at all, and neither can say so without editing the module.
[ADR-0201](0201-a-packaged-module-s-navigation-follows-where-the-application-mounts-it.md) already lets the
application decide *where* a module's pages are mounted; the same question remains for *where its items show*.

The application's shell renders what the registry resolves, so an application can reorder in its own shell
component today. That is code per shell, keyed by ids nothing checks, and it does not reach the points a module's
contributions show in through Elarion's components.

## Decision

1. **Placements are an option of the registry.** `createContributionRegistry(manifests, caps, { placements })` and
   `createContributionRegistryStore` take `placements`, built with
   `place(point, { "<contribution id>": placement, … })`. A placement says what the application decides about one
   contribution: `order`, which replaces the module's; any field of the point's payload (`section`, `label`, `icon`
   of a navigation item); and `hidden: true`, which leaves the contribution out for every caller. A field it leaves out
   keeps the module's value. The contribution's id and its `when` stay the module's: the application cannot make a
   contribution show to a caller the module hides it from.
2. **Typed against the point.** `place(shellNavigation, …)` types each placement as a partial of
   `NavigationItem` plus `order` and `hidden`, so a field the point does not have, or a value of the wrong type, does not
   compile.
3. **A placement that names nothing fails.** Resolution throws when a placement names an id that no module contributes
   to its point, and lists the point's ids, as it throws for two contributions with one id: placements are static
   data, so a stale or misspelt id is a data bug that would otherwise do nothing. Every contribution counts, whether or
   not the caller sees it, so the check does not depend on who is signed in. Two placements of one id on one point
   also throw.
4. **Applied before paths resolve.** Placements apply to the manifests before module-relative paths are resolved
   (ADR-0201), so a placed `to: "~/entries"` resolves against the contributing module's mount.
5. **The module's order is the default.** A module keeps choosing an `order`; it is the rank where the application
   places nothing, and the sample's convention (10, 20, 30) leaves room between modules.

## Consequences

- An application moves, regroups, relabels or hides a packaged module's navigation item with one line in its
  composition root. The Billing sample puts the TimeTracking item, which the module ranks last, between Clients and
  Invoices.
- The ids of a module's contributions become part of its public surface: renaming one breaks the applications that
  place it, loudly, at the registry's first resolution. A module documents its contribution ids with its extension
  points.
- Ids are strings: the check runs when the registry resolves, not at compile time.
- The shell stays the application's: how a section or an order is rendered is still its own code.

## Rejected alternatives

- **Reordering in the shell component.** Works today, but per shell and per point, by ids nothing checks, and not for
  the points Elarion's components render.
- **Typed contribution ids** (each module exporting a union of its ids, and `place` requiring one). Checks at compile
  time, but every module would have to export and keep one, and a placement naming a module the application dropped
  would need that module's types anyway. Reconsider if stale placements turn out to be common in practice.
- **Placements in the module's manifest as overridable defaults** (a module declaring named slots the application
  maps). More structure than the problem needs: an order and the payload's own fields are the placement.
- **Placing by module rather than by contribution** (an order per module). A module contributes to several points and
  several items to one; the application's decision is about one item on one point.
- **Letting a placement override `when`.** It would let the application show a contribution to a caller who cannot use
  it; `hidden` covers the case of hiding, and showing more than the module allows is not the application's to decide.
