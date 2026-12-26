---
type: Specification
title: "Spec 0119: what a module no longer writes by hand"
description: "Generated JSON metadata covers generic contract types such as OffsetPage<T>; the client generator writes a UI package's client hook; the schema carries the type of each session section, proxyIdentity included; command forms show validation messages for people, taken from the shell's labels."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T18:00:00Z }
status: stable
---
# Spec 0119: what a module no longer writes by hand

## Intent

The baseline is the published pages on [serialization](../docs/capabilities/serialization.mdx),
[packaged UI modules](../docs/concepts/frontend-modules/packaged-ui-modules.mdx),
[client capabilities](../docs/concepts/client-capabilities.mdx) and
[UI packages](../docs/concepts/frontend-modules/ui-packages.mdx). Four things are the same in every application, and each
application writes them itself: a JSON context for every module that returns a page, a file that binds the module's
generated client to the shell, a TypeScript type for the session's `proxyIdentity` section, and readable texts in place
of the validation library's. After this change a developer writes none of them. Elarion knows all four already: the page
types and the section are its own, and the schema describes the client and the limits.

## User scenarios

### A module returns a page (P1)

1. Given a module without a JSON context whose operation returns `Result<OffsetPage<Item>>`, when it is built and called,
   then the build reports no `ELRPC016` and the caller gets the page.
2. Given an operation that returns `Page<Item>`, or a generic record of the application such as `Batch<Item>`, then the
   same holds.
3. Given a page of a type another assembly shares, then the page works and the shared type is described once, as before.
4. Given a page whose item cannot be described, then the build reports `ELRPC016` and names the item's reason.
5. Given the application as a Native AOT executable, when a page is written and read, then every member has its value.

### A UI package has its client (P1)

1. Given a UI package of the module `Notes`, when its generator runs with `--framework elarion-ui`, then
   `src/generated/module-client.ts` exports `useNotesClient()` and the type `NotesClient`, and the package has no
   hand-written client file.
2. Given an operation that gains a limit, a sort key, a preset or a decision, when the client is generated again, then
   the hook passes it on with no edit in the package.
3. Given a UI package that does not use Elarion's UI packages, when its generator runs without the option, then its files
   are those it had before.
4. Given a schema that names no module, when the generator runs with the option, then it fails and says that the option
   needs a module's schema.

### A session section has its type (P1)

1. Given a host that adds the `proxyIdentity` section, when its schema is exported and its client generated, then
   `capabilities.getSection("proxyIdentity")` has the type of the section, `logoutUrl` included, with no type written in
   the application.
2. Given an application's own section `tenant`, then `getSection("tenant")` has the type its contributor declares.
3. Given a name no contributor declares, then `getSection("tenent")` does not compile.

### A form speaks to people (P1)

1. Given a required text field that is empty, when the person submits, then the field says "Fill this in."
2. Given a text of 201 characters where 200 are allowed, then the field says "Use at most 200 characters."
3. Given an application whose labels hold a German text for `elarion.validation.too-long`, then the field shows that
   text with the number in it.
4. Given a request member whose validation attribute sets its own `ErrorMessage`, then the field shows that message.
5. Given an uploaded file that is too large, then the field names the limit as a size people read ("5 MB"), not in bytes.

## Requirements

### JSON metadata

- FR-001: The generated JSON metadata MUST describe a closed generic class or record by the rules that hold for one that
  is not generic, wherever a module's contract reaches it, `OffsetPage<T>` and `Page<T>` included.
- FR-002: Reading a described generic type MUST set its init-only and required members, under Native AOT too.
- FR-003: A generic type MUST be covered for `ELRPC016` exactly when it is described; one that reaches an unsupported
  type MUST still be reported with that type's reason.
- FR-004: A module that lists a page in its own context MUST keep working.

### Client hook

- FR-005: With `--framework elarion-ui` and a module schema, the generator MUST write `module-client.ts` with the hook
  `use<Module>Client` over the shell's transport and the type `<Module>Client`; `--framework-adapter` MUST rename the
  file.
- FR-006: The hook MUST bind every block the generated client has for the schema and no other, and MUST return the same
  client as long as the shell's transport is the same.
- FR-007: Without the option the generator's output MUST stay byte-identical.
- FR-008: With the option and a schema without a module, the generator MUST fail with a message that says why.
- FR-009: The `elarion-ui-package` template, `Elarion.Jobs`' UI package and the samples MUST use the generated hook and
  hold no client binding of their own.

### Session sections

- FR-010: A snapshot contributor MUST declare its section's name and payload type, and the snapshot MUST keep its wire
  format.
- FR-011: The exported schema MUST list each registered section with the JSON schema of its payload, without running a
  contributor. A host without sections MUST export the schema it exported before.
- FR-012: The generated session client MUST type `getSection` by the sections of the schema and MUST NOT take a type or a
  name the schema does not have.
- FR-013: Two contributors of one section name MUST be refused at the latest when the schema is exported or the snapshot
  is read.

### Validation messages

- FR-014: A command form MUST show the text of a label under `elarion.validation.` for every failure of its generated
  request schema, and MUST NOT show the validation library's own text.
- FR-015: A message the request's validation attribute sets MUST win over the label.
- FR-016: The limit MUST be available to the label as a parameter, formatted for the shell's locale.
- FR-017: A schema of another library, which reports only messages, MUST keep its messages.
- FR-018: The labels MUST have these English defaults:

| Key under `elarion.validation.` | When | Text |
|---|---|---|
| `required` | no value, or an empty text or list where one is needed | Fill this in. |
| `too-short` | text below its length | Use at least {min} characters. |
| `too-long` | text above its length | Use at most {max} characters. |
| `too-small`, `too-large` | number out of range | Enter {min} or more. / Enter {max} or less. |
| `not-above`, `not-below` | number at an exclusive bound | Enter more than {min}. / Enter less than {max}. |
| `too-few`, `too-many` | list out of range | Choose at least {min}. / Choose at most {max}. |
| `whole-number` | a fraction where none is allowed | Enter a whole number. |
| `step` | not a multiple | Enter a multiple of {step}. |
| `email`, `url` | wrong format | Enter an e-mail address like name@example.com. / Enter a web address like https://example.com. |
| `format` | any other pattern | This does not have the expected format. |
| `choice` | not one of the values | Choose one of the options. |
| `file-size`, `file-type` | upload refused | The file is larger than {max}. / Files of this type are not accepted. Accepted: {types}. |
| `invalid` | anything else | This value is not valid. |

## Success criteria

- SC-001: A module with a paged list, a form and a UI package holds no line whose only purpose is one of the four items.
- SC-002: No English text of a validation library reaches a person through a command form.
- SC-003: Renaming a member of a session section breaks the build of the frontend that reads it.

## Out of scope

- Messages the server words itself: a refusal that passed the client's check shows the server's text, as before.
- Structs, public fields and the other shapes the generated metadata leaves to a context.
- A hook for other frontend frameworks, and for a host's whole client, which the application binds once.
- Changing the form components' markup.

## Decisions

- [ADR-0149](../docs/decisions/0149-json-metadata-is-found-and-checked-per-module.md) left generic types to a context
  until a contract needs one; pages do. It is amended.
- [ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md): the UI packages and their labels.
- [ADR-0200](../docs/decisions/0200-a-module-schema-s-client-writes-its-vocabulary.md): what a module's schema generates.
- A new ADR records that a session section declares its type and the schema carries it.
