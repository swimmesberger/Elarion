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
- **No database, no sign-in.** The host composes with `UseInMemory()`, the modules keep their rows in singleton
  stores, and every handler is `[AllowAnonymous]`, so the sample shows the JSON and little else.

## Run it

```bash
dotnet run --project samples/Notebook/Notebook.Api        # http://localhost:5230
curl -X PUT localhost:5230/pages -H 'content-type: application/json' \
  -d '{"slug":"welcome","title":"Welcome","body":{"blocks":[{"type":"heading","level":1,"text":"Welcome"}]}}'
curl localhost:5230/pages/welcome
```

As a native binary, with the smoke test (needs `curl` and `jq`; use your machine's runtime identifier):

```bash
dotnet publish samples/Notebook/Notebook.Api -c Release -r linux-x64 -o artifacts/notebook
samples/Notebook/aot-smoke.sh artifacts/notebook/Notebook.Api
```

CI publishes it in the NativeAOT job, fails on a trimming or AOT warning, and runs the smoke test.

## Tests

```bash
dotnet test --project samples/Notebook/Notebook.Tests
```

`NotebookApiTests` checks that neither module's generated metadata describes a shared type and that the canonical
options resolve each through `ElarionSharedJsonMetadata`, contributed once, and sends the requests the smoke test sends.
