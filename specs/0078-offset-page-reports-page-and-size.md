---
type: Specification
title: "Spec 0078: an offset page reports the page and the page size it was read with"
description: "OffsetPage<T> carries the page number and the page size the server used, both required, so a client counts pages without knowing the handler's maximum; both data tiers fill them, and the headless UI counts pages by them."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-17T21:00:00Z }
status: stable
---
# Spec 0078: an offset page reports the page and the page size it was read with

## Intent

The published page [Pagination](../docs/capabilities/pagination.mdx) is the baseline: an offset list answers an
`OffsetPage<T>` with its items, its total and two flags. The server clamps a requested size to the handler's maximum
and replaces a size or page below 1, but the envelope did not say which size and page it used. A client that counted
pages as `total / size` with the size it sent got the wrong number whenever it asked for more than the maximum, and the
page told it to mirror the handler's maximum in client code. After this change the envelope says what the server used,
and a client counts pages from the answer alone.

## User scenarios

### A client counts the pages of a list it over-asks (P1)

- Given an offset list whose handler reads at most 100 rows and 250 matching rows, when a client asks for page 1 with a
  size of 500, then the answer carries `page` 1, `size` 100 and `total` 250, so the client counts 3 pages.
- Given the same list, when a client asks with a size of 0, then the answer carries the fallback size of 20.
- Given the same list, when a client asks for page 0, then the answer carries `page` 1 and the first page's rows.

### Both data tiers answer alike (P1)

- Given the same request on a list paged by `ToOffsetPageAsync` (EF Core) and one paged by `QueryOffsetPageAsync` (SQL
  session), when each answers, then both carry the page and the size they read with.

### The headless list counts by the answer (P2)

- Given an offset list in `@swimmesberger/elarion-ui-headless` whose state asks for 50 rows, when the page it reads
  reports a size of 20 and a total of 41, then its page count is 3.

## Requirements

- **FR-001**: `OffsetPage<T>` MUST carry `Page`, the 1-based page number its items are from, and `Size`, the page size
  they were read with; both MUST be required, so the exported schema lists them as required integers and the generated
  client types them as `number`.
- **FR-002**: `ToOffsetPageAsync` and `QueryOffsetPageAsync` MUST set `Size` to the size they read with: the requested
  size clamped to the handler's maximum, or the fallback for a size below 1, capped at the maximum.
- **FR-003**: Both MUST set `Page` to the requested page, or 1 for a page below 1.
- **FR-004**: `Map` and `MapAsync` MUST keep `Page` and `Size`.
- **FR-005**: `OffsetPage<T>` MUST NOT offer a ready-made empty page, because such a page would report a size nobody
  read with.
- **FR-006**: The headless list helpers MUST count the pages of an offset list by the size the page reports, and by
  the requested size only when the result reports none.

## Success criteria

- **SC-001**: A client of an offset list shows the right number of pages without any copy of the handler's limits.

## Out of scope

- A total page count in the envelope: it follows from `total` and `size`, and a second number could disagree.
- The keyset envelope `Page<T>`: a keyset client moves by cursors and counts no pages.
- Refusing a size above the maximum instead of clamping it.
