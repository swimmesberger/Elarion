---
type: Architecture Decision Record
title: "ADR-0200: A module schema's client writes its capability vocabulary to vocabulary.ts"
description: "The TypeScript client generator writes vocabulary.ts for a schema exported for one module: the module's name, permissions, flags and roles as constants and literal unions, an axis the module names nothing on typed never, and ModuleVocabulary for createContributionKit, so a packaged UI module's when clauses are checked against the capabilities the module has; a host schema's output is unchanged."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T23:30:00Z }
status: stable
---
# ADR-0200: A module schema's client writes its capability vocabulary to vocabulary.ts

- Status: Accepted
- Date: 2026-12-12
- Amends: [ADR-0162](0162-an-operation-belongs-to-one-module.md), decision 6, "Nothing new is generated"
- Related: [ADR-0032](0032-frontend-contribution-model.md) (the typed capability vocabulary),
  [ADR-0165](0165-ui-module-discovery-and-route-factories.md) (packaged UI modules),
  [packaged modules](../packaged-modules.md) section 8.2, [spec 0049](../../specs/0049-module-client-vocabulary.md)

## Context

ADR-0162 made the client of a module the generator run over the module's schema, and held that nothing new had to be
generated for it: the schema holds the module's operations and vocabulary, so its client would carry both. The
vocabulary is in the schema (its `capabilities` block), but the generator writes it only into `session-client.ts`,
which it emits only when the schema exposes `elarion.session`. A module schema never does: the session is the
application's. So the client of a module carries no vocabulary, and the first packaged UI module, the Billing sample's
time tracking ([spec 0046](../../specs/0046-billing-template-sample.md)), declared its module name and a union of its
five permissions by hand to bind its contribution kit. A renamed or removed operation leaves such a union compiling,
and the `when` clause that names it hides its item for good: the evaluator fails closed.

## Decision

1. **The generator writes `vocabulary.ts` for a module schema.** When the schema names a module (its top-level
   `module`), the generator writes `vocabulary.ts` beside the three core files; `--vocabulary <file>` and the
   `vocabularyFileName` option rename it. A host schema gets none, and every other file is unchanged.
2. **It holds the module's names as the session client holds the application's.** `Modules` and `ModuleName`, from the
   schema's `module` (the name `rpcModule` carries; the export refuses a module with no operation on the wire, and a
   module switched off has none, so the module's entry in the capabilities block is always there for its flags);
   `Permissions` nested by resource and verb, and `PermissionName`; `Flags` and `FlagName` from the module's entry in
   the capabilities block; `Roles` and `RoleName`. The constants and the naming are the session client's, so code moves
   between the two without renaming.
3. **An axis the module names nothing on is `never`.** The session client types such an axis `string`, so its
   accessors keep accepting any name on an older schema. A module's vocabulary is exact: a module without flags has no
   flag a `when` clause may name, and `never` makes `when: { flag: … }` a compile error, as an omitted axis is for the
   contribution kit.
4. **It exports `ModuleVocabulary`**, the four axes as one type, which `createContributionKit` and `createRouteGuards`
   take as they are: `createContributionKit<ModuleVocabulary>()`.
5. **It imports nothing.** A UI package imports its vocabulary without the client, and `--import-extension` does not
   apply to it.

## Consequences

- A packaged UI module binds its contribution kit to generated types: after a regeneration, a `when` clause naming a
  capability the module no longer has fails the UI package's type check, before an application is built.
- The application's registry stays typed with the default vocabulary every module's vocabulary is assignable to
  (ADR-0165); a manifest bound to `ModuleVocabulary` joins it unchanged.
- A module schema's generated folder gains a fourth file. The time-tracking UI package of the Billing sample uses it;
  the `elarion-module` template's UI package still writes its vocabulary by hand, because the template does not yet
  generate its client.

## Alternatives considered

- **Emit `session-client.ts` for a module schema.** It would carry the vocabulary, with a snapshot client and an
  OpenFeature provider for a session the module does not serve; a packaged UI module reads capabilities through the
  application's shell. Its `string` fallback would also accept any flag on a module that has none.
- **Write the vocabulary into `rpc-client.ts`**, beside `rpcModule`. One file fewer, but importing the types for a
  manifest would pull the client module and its `zod` imports into the manifest's graph, and the client's output for a
  module schema would change.
- **Write `vocabulary.ts` for every schema.** An application already reads its vocabulary from `session-client.ts`;
  two files with the same names would invite importing from both, and a host schema's output would change for no
  reader.
- **Keep the vocabulary hand-written and check it in a test.** The check would compare two lists the generator can
  write as one.
