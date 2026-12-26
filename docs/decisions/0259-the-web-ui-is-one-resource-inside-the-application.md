---
type: Architecture Decision Record
title: "ADR-0259: The web UI is one resource inside the application"
description: "A host embeds its built web UI as one resource, a pack of an index and every file in its precompressed forms, written while the host is built; the opt-in package Elarion.AspNetCore.WebUi serves it straight from the mapped executable with one last-ordered endpoint, which gives the start page only to a request that asks for HTML."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T16:45:00Z }
status: stable
---
# ADR-0259: The web UI is one resource inside the application

- Status: Accepted
- Date: 2026-12-23
- Related: [ADR-0215](0215-a-packaged-module-carries-its-ui-package-in-its-nuget-package.md) (a module's UI package is
  input of the web application's build),
  [ADR-0257](0257-a-blob-is-read-by-range-and-a-streamed-file-opens-the-part-it-answers.md) (how a request for a file is
  decided), [ADR-0017](0017-dependency-light-core.md) (a light core, opt-in siblings)
- Amended by: [ADR-0273](0273-the-pages-of-the-web-ui-come-with-a-content-security-policy.md) (the pages come with a
  content security policy)
- Implemented by: [spec 0098](../../specs/0098-embedded-web-ui.md)

## Context

A host published with Native AOT is one executable, until it has a web UI: then a `wwwroot` folder travels beside it,
and the host decides by hand which file gets which `Cache-Control` and which address gets `index.html`. The executable
should be the whole application, with little setup, no start-up cost and no copy of the files in memory.

ASP.NET Core has an answer for files on disk, `MapStaticAssets`. It reads its manifest from a file, so it cannot serve
an executable that stands alone. The variants were built and measured with a web UI of 244 files and 7.5 MB; the
[research note](../research/2026-12-23-serving-a-web-ui-from-a-native-aot-executable.md) has all numbers and how far
they reach.

## Decision

1. **One pack, one resource.** While the host is built, a tool compresses the files of `ElarionWebUiDirectory` with
   Brotli and gzip and writes one pack: an index (path, content type, and the place, length and entity tag of each
   form), then the contents. The pack is embedded as one resource. An incremental build skips this while no file
   changed.
2. **Served from the mapped executable.** The host reads the index at the start. A request copies the form it asked for
   from the resource stream, which under Native AOT lies over the executable's own image, into the response's buffers.
   There is no file access, no compression, no `unsafe` code and no copy of a file in the heap. The file as it was built
   stays in the pack beside its compressed forms.
3. **One endpoint, mapped last.** `app.MapElarionWebUi()` maps a catch-all with the last order. It is a line of its own
   and not part of `MapElarion()`, because the web UI often has another prefix and other authorization than the
   operations: it holds the sign-in page.
4. **`Accept` decides who gets the start page.** An address a person opens asks for `text/html`; a script, a style
   sheet, an image or a `fetch` does not. Only the first gets `index.html`, and never below an API path or the assets
   folder.
5. **Caching by folder.** Files below `/assets` are immutable, all others `no-cache`. Both are options.
6. **An opt-in package, `Elarion.AspNetCore.WebUi`.** It carries a build tool and build targets, which a host without a
   web UI should not load, so it is a sibling and not part of `Elarion.AspNetCore`. It depends on that package only, and
   shares the code that decides on preconditions and ranges with the framework's other file responses.
7. **A missing web UI is a message in a build and an error in a publish** (`ELWEBUI001`). A developer who works with the
   dev server never needs a built web UI; a published application without one is a mistake.

## Consequences

- One file is the application, at no measurable cost for the start (within 3 ms on Linux) or memory at rest. The
  executable grows by the web UI plus its compressed forms, 10.6 MB in the measurement.
- Files that were read show up as mapped pages of the process, which the operating system can drop.
- The web application must be built before the host. The publish says so when it was not.
- A new version of the web UI needs a new executable. A host that wants to change files in place names a folder in the
  options, which serves them uncompressed.
- With a catch-all for every method, a wrong method on an endpoint's address is answered with `404` instead of `405`.
- A client that opens a route without asking for `text/html`, such as a monitor, gets `404`. `/` answers every client.
- A web UI per assembly. The base path is decided when the web application is built.

## Alternatives considered

Start times and memory are from Linux, medians; "no UI" starts in 23 ms and holds 31 MB of its own.

- **`MapStaticAssets` from embedded content.** The contents come from an embedded file provider, the manifest is written
  to a temporary folder at each start. Rejected: it starts in 106 ms and holds 55 MB, makes the largest executable (23.5
  MB), needs a writable folder and a build in two passes, and serves a Vite build's hashed files with `no-cache`.
- **`MapStaticAssets` with files on disk**, the platform's way. Not one file, and the same cost at the start (105 ms,
  55 MB). It remains right for an application that ships a folder anyway.
- **A resource per form, with a generated index.** The closest alternative: 20.6 MB, and start and memory within the
  noise of the pack. Rejected because it needs hundreds of resources whose names must be mapped to paths, and a
  look-up in all of them at the start (10 ms on both systems) or on each request.
- **Compressed forms only**, with Brotli decompressed for a client that takes neither. It saves 4.7 MB of 20.4.
  Rejected: such an answer costs five times the CPU (2.1 ms instead of 0.4), a range into the file has to decompress up
  to it, and under load the memory grew to 122 MB.
- **A pointer into the image instead of the stream.** No faster beyond the noise, and `unsafe`.
- **An archive appended to the executable.** Not built. It breaks the code signature on macOS, comes after the link and
  so after every tool that expects a finished file, and the application must find and map its own executable.
- **A section added by the linker.** Not built. It differs by platform and does nothing for a host without Native AOT.
- **A folder of files with the published application**, as before: the start is as fast, but it is not one file, and
  `UseStaticFiles` sends no compressed form.
- **Deciding the start page by a dot in the path**, as `MapFallbackToFile` does. Rejected: a route such as
  `/packages/chart.js` would break, and a missing file without an extension would get HTML.
- **No gzip form.** Browsers offer Brotli only over HTTPS and on localhost, and an application on a local network is
  often plain HTTP. gzip costs 1.6 MB here.
- **Part of `Elarion.AspNetCore`.** One package fewer to add, but every host would load build targets and a tool for a
  feature most do not have.
