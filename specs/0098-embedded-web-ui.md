---
type: Specification
title: "Spec 0098: a web UI inside the application's executable"
description: "A host names its built web UI in the project file and maps it with one line; the build compresses the files and puts them into the application, which serves them with validators, caching and an application-route fallback, also as one Native AOT executable with no file beside it."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T15:10:00Z }
status: stable
---
# Spec 0098: a web UI inside the application's executable

## Intent

An application whose host is published as one Native AOT executable still needs a `wwwroot` folder beside it for its
web UI, and the host writes by hand which path gets which `Cache-Control`
([the PWA page](../docs/capabilities/pwa.mdx#caching-headers-on-the-host)). With the package
`Elarion.AspNetCore.WebUi` the project file names the folder the web application is built into, the host maps the web UI
with one line, and the one executable is the whole application. The files are compressed while the application is built,
so a request costs no compression, and the browser gets the validators and caching rules an application with
content-hashed assets needs.

## User scenarios

### The executable is the whole application (P1)

1. **Given** a host that sets `ElarionWebUiDirectory` to the output of its web application's build and calls
   `app.MapElarionWebUi()`, **When** it is published with Native AOT and the executable alone is copied into an empty
   folder and started there, **Then** a browser loads the application and every file of the web UI is served.
2. **Given** such a host, **When** it is built and started without Native AOT, **Then** it serves the same answers.
3. **Given** a module's UI package that a referenced package or project carries, **When** the host is built, **Then**
   the application holds the web UI's files and none of the UI package.

### A browser loads the web UI and later loads it again (P1)

1. **Given** a script the build compressed, **When** a browser that accepts Brotli asks for it, **Then** it gets the
   Brotli form with `Content-Encoding: br` and `Vary: Accept-Encoding`; one that accepts only gzip gets gzip, and one
   that accepts neither gets the file as it was built.
2. **Given** a browser that holds a file, **When** it asks again with the entity tag it was given, **Then** the answer
   is `304` without content; the tag of another form of the same file does not match.
3. **Given** a file in the assets folder, **When** it is served, **Then** it may be kept for a year without asking;
   **Given** the start page, the service worker or the web app manifest, **Then** the browser asks before it uses its
   copy.
4. **Given** an application that wants other caching for a path, **When** it says so in the options, **Then** that path
   is served with it.

### A link into the application works, and a wrong address fails (P1)

1. **Given** a route the web application resolves in the browser, also one with a dot such as `/packages/chart.js`,
   **When** a person opens or reloads it, **Then** the start page is served.
2. **Given** a script that no longer exists, **When** the page asks for it, **Then** the answer is `404`, not the start
   page.
3. **Given** an address below `/api` that no endpoint answers, **When** it is asked for by a script or opened in the
   browser, **Then** the answer is `404`.
4. **Given** a host that maps the web UI below `/admin`, **When** `/admin/`, a file and a route below it are asked for,
   **Then** they are served, and an address outside `/admin` is none of the web UI's.

### Development stays as it is (P2)

1. **Given** a web application that was never built, **When** the host is built and run, **Then** the build succeeds and
   says what is missing, and opening the application in the browser shows a page that says how to build the web UI or to
   use the dev server.
2. **Given** the same, **When** the host is published, **Then** the publish fails and names the folder.
3. **Given** a host that names a folder in the options, **When** the web application is built again while the host runs,
   **Then** the next request gets the new files.

## Requirements

- **FR-001** A project that references `Elarion.AspNetCore.WebUi` and sets `ElarionWebUiDirectory` MUST carry every file
  of that folder inside its assembly, and inside its executable when it is published with Native AOT.
- **FR-002** Files and folders whose name starts with a dot MUST be left out, except `.well-known`.
- **FR-003** `endpoints.MapElarionWebUi()` MUST serve the web UI and need no file beside the executable.
- **FR-004** The build MUST store a Brotli and a gzip form of a file whose type gains from compression, when the form is
  smaller than the file.
- **FR-005** The host MUST NOT compress a file to answer a request.
- **FR-006** The form MUST be chosen by `Accept-Encoding` with its weights, Brotli before gzip before the file itself
  when the client weights them alike.
- **FR-007** An answer whose form depends on a request header MUST name that header in `Vary`, on `200`, `206` and
  `304`.
- **FR-008** Each form MUST have a strong `ETag` of its own that changes exactly when its bytes change.
- **FR-009** Preconditions and ranges MUST be answered as for the framework's other files (spec 0096), and `HEAD` with
  the headers of the `GET` and no content.
- **FR-010** A file below the assets folder (`/assets` unless the application names others) MUST be served with
  `Cache-Control: public, max-age=31536000, immutable`, every other file with `no-cache`.
- **FR-011** The application MUST be able to replace the `Cache-Control` of any file.
- **FR-012** Every answer with a file MUST carry its content type and `X-Content-Type-Options: nosniff`.
- **FR-013** A `GET` or `HEAD` that names `text/html` in `Accept`, matches no endpoint and no file, and is outside the
  assets folder and the API paths MUST be answered with the start page; the path's form, a dot included, MUST NOT
  matter.
- **FR-014** Any other request that matches no endpoint and no file MUST be answered with `404`.
- **FR-015** The API paths MUST be `/api`, `/rpc`, `/mcp` and `/.well-known` unless the application names others.
- **FR-016** An endpoint of the application MUST win over the web UI.
- **FR-017** The web UI MUST work below the prefix of a route group and below a path base.
- **FR-018** `MapElarionWebUi` MUST return a convention builder, so that the application states who may load the web UI.
- **FR-019** A build whose `ElarionWebUiDirectory` holds no `index.html` MUST succeed and say so; the running
  application MUST answer a request for the start page with `404` and a text that says what to do, and log a warning.
- **FR-020** A publish whose `ElarionWebUiDirectory` holds no `index.html` MUST fail with an error that names the
  folder.
- **FR-021** The options MUST accept a folder on disk to serve from instead, read anew for each request.
- **FR-022** A build in which the web UI did not change MUST NOT compress it again.
- **FR-023** The files of a module's UI package (ADR-0215) MUST NOT become part of the web UI.
- **FR-024** The package MUST raise no trimming or AOT warning.

## Success criteria

- **SC-001** One file, copied alone into an empty folder, serves a real single-page application.
- **SC-002** Carrying a web UI of several megabytes adds less than 5 ms to the start and less than 1 MB to the memory at
  rest.
- **SC-003** Serving every file once leaves no copy of the files in the managed heap.
- **SC-004** A host needs one project property and one line of code.

## Out of scope

- Rendering on the server.
- Building the web application: its own tool does that, before the host is built.
- A path the web application is served below that is decided only when the host starts; the web application's build
  writes that path into its files.
- More than one web UI in one assembly.
- How modules contribute UI (ADR-0215) and the PWA package.

## Decisions

- [ADR-0259](../docs/decisions/0259-the-web-ui-is-one-resource-inside-the-application.md)
