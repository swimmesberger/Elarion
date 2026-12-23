# Notebook — two modules over a shared kernel, described once, published with NativeAOT

Two modules whose contracts reach the same shared-kernel types: Pages keeps pages with a body of formatted text, and
Comments keeps comments with a body of formatted text and the readers' reactions. The formatted text lives in an
assembly of its own, outside both modules, marked `[assembly: SharedJsonMetadata]`
([ADR-0180](../../docs/decisions/0180-shared-json-metadata-is-described-once.md)). The application is published as a
native binary; nothing in it uses reflection-based JSON.

```
Notebook.Text   [assembly: SharedJsonMetadata]    RichText, Block (polymorphic: Paragraph, Heading, Quotation),
                                                  Run, RunStyle ([Flags], by name), Reaction (by name)
                → generated: Notebook.Text.ElarionSharedJsonMetadata, announced with [assembly: SharedJsonContext]
Notebook.Api    [AppModule("Pages")]              Page, SavePage, GetPage
                [AppModule("Comments")]           Comment (a Reaction? and a dictionary keyed by Reaction),
                                                  AddComment, ReactToComment, ListComments
                → generated: PagesModuleElarionJsonMetadata, CommentsModuleElarionJsonMetadata
                  (neither describes a type of Notebook.Text)
Notebook.Web    Vite + React                      writes, reads and comments on pages; travels inside Notebook.Api
```

- **Described once.** The generator writes `ElarionSharedJsonMetadata` in `Notebook.Text` for its public types and
  every type they reach. Each module's generated metadata stops at a type of `Notebook.Text` instead of describing it
  again, and the module's registration contributes `ElarionSharedJsonMetadata.Default` after its own metadata. Both
  modules contribute it; the canonical options hold it once.
- **Every shape the chain resolves.** A module's metadata names a shared type without holding its metadata: a
  constructor parameter (`SavePage.Command.Body`), a list of a polymorphic base (`RichText.Blocks`), a nullable enum
  (`Comment.Mood`) and a dictionary key (`Comment.Reactions`). System.Text.Json resolves each through the canonical
  options, where the shared class answers.
- **NativeAOT.** `Notebook.Api` sets `PublishAot`. The publish reports no trimming or AOT warning, and
  [`aot-smoke.sh`](aot-smoke.sh) runs the published binary and sends it the requests of the tests: a page and a comment
  are written and read back unchanged through both modules, over the generated endpoints and the operation wire.
- **MCP tools.** The same operations are MCP tools at `/mcp`, since the host chooses both modules with `UseMcp`. The
  native binary builds their input schemas from the generated metadata (ADR-0208): the smoke test checks that the
  title's `[StringLength]` and `[Description]` arrive as keywords, that a member with a default is optional, and that a
  call with a title over 120 characters is refused.
- **One file.** `Notebook.Web` is a small Vite and React application over the generated client. `Notebook.Api` names its
  build output in `ElarionWebUiDirectory` and maps it with `app.MapElarionWebUi()`, so the native binary carries the web
  UI ([ADR-0259](../../docs/decisions/0259-the-web-ui-is-one-resource-inside-the-application.md)).
  [`web-ui-smoke.sh`](web-ui-smoke.sh) copies the binary alone into an empty folder and compares every file it serves with
  the built one.
- **No database, no sign-in.** The host composes with `UseInMemory()`, the modules keep their rows in singleton
  stores, and every handler is `[AllowAnonymous]`, so the sample shows the JSON and little else.

## Run it

```bash
npm ci && npm run build --workspace src/elarion-client-generator --workspace samples/Notebook/Notebook.Web
dotnet run --project samples/Notebook/Notebook.Api        # http://localhost:5230
```

Without the first line the host runs all the same, serves its endpoints, and says in the browser that it was built
without its web UI. To work on the web UI, start the host and then the dev server, which reloads on every change and
passes the operations on to the host:

```bash
npm run dev --workspace samples/Notebook/Notebook.Web     # http://localhost:5173
```

The web UI's client is generated from `rpc-schema.json`, which is committed. When an operation's shape changes, write it
again from the built host:

```bash
dotnet run --project src/Elarion.AspNetCore.SchemaGeneration.Tool -- \
  --assembly samples/Notebook/Notebook.Api/bin/Debug/net11.0/Notebook.Api.dll \
  --output samples/Notebook/rpc-schema.json
```

Over HTTP:

```bash
curl -X PUT localhost:5230/pages -H 'content-type: application/json' \
  -d '{"slug":"welcome","title":"Welcome","body":{"blocks":[{"type":"heading","level":1,"text":"Welcome"}]}}'
curl localhost:5230/pages/welcome
```

As a native binary, with the smoke tests (they need `curl` and `jq`; use your machine's runtime identifier). The publish
fails when the web UI is not built:

```bash
dotnet publish samples/Notebook/Notebook.Api -c Release -r linux-x64 -o artifacts/notebook
samples/Notebook/aot-smoke.sh artifacts/notebook/Notebook.Api
samples/Notebook/web-ui-smoke.sh artifacts/notebook/Notebook.Api
```

CI publishes it in the NativeAOT job, fails on a trimming or AOT warning, and runs both smoke tests.

## Tests

```bash
dotnet test --project samples/Notebook/Notebook.Tests
```

`NotebookApiTests` checks that neither module's generated metadata describes a shared type and that the canonical
options resolve each through `ElarionSharedJsonMetadata`, contributed once, and sends the requests the smoke test sends.
