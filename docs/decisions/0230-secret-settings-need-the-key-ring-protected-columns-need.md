---
type: Architecture Decision Record
title: "ADR-0230: Secret settings need the key ring protected columns need"
description: "Outside Development, a host whose secret settings are protected with Data Protection refuses to start when its key ring is not persisted, or is persisted anywhere but the file system without a key encryptor: the two checks of ADR-0206 and ADR-0227, now for Elarion.Settings.DataProtection, from one shared implementation. A breaking change for released hosts; a warning, a switch and a check in one package for both rejected."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T22:10:00Z }
status: draft
---
# ADR-0230: Secret settings need the key ring protected columns need

- Status: Proposed (implemented 2026-12-17)
- Date: 2026-12-17
- Amends: [ADR-0078](0078-settings-definitions-and-effective-value-resolver.md), where secret settings fail closed
  on a missing protector only
- Related: [ADR-0206](0206-a-protected-column-holds-a-protected-value-the-application-protects.md) (the check for
  an unpersisted key ring), [ADR-0227](0227-a-key-ring-outside-the-file-system-is-encrypted-at-rest.md) (the check
  for a key ring in the clear, which left settings for a change of their own)

## Context

Secret settings and protected columns are encrypted with the same Data Protection key ring. Protected columns
refuse a host outside Development whose key ring is not persisted (ADR-0206) or rests outside the file system in
the clear (ADR-0227). Secret settings refuse a host without a protector, and nothing else: the published page told
the application to persist and to encrypt the key ring, and a host that did neither started.

The two failures are the same for both. A key ring that is not persisted is lost with the machine, and every secret
setting with it. A key ring that rests in the database in the clear is read by whoever reads the settings table.

## Decision

1. **`Elarion.Settings.DataProtection` makes both checks at start**, with the rules of ADR-0206 and ADR-0227
   unchanged: outside Development, the key ring has a repository, and a repository that is not the file system has
   an encryptor. Each refusal is one sentence that names the call to add.
2. **The check runs only when the Data Protection protector protects the settings.** A host that registered a
   protector of its own, or references the package without protecting settings with it, is not checked.
3. **One implementation, linked into both packages.** Neither package references the other.
4. **No switch.** A released host that fails the check adds the missing call.

## Consequences

- **Breaking for released hosts.** A host on `Elarion.Settings.DataProtection` outside Development that never
  called `PersistKeysTo…`, or that keeps its key ring in a database, a cache or a blob store without
  `ProtectKeysWith…`, stops starting after the upgrade, with the sentence that says what to add.
- A host in the first case has, in most deployments, already lost secrets at a restart; the check turns that into
  a refusal before the next secret is written.
- A host in the second case has keys in the clear in its store. The encryptor applies to keys written from then
  on: the old keys stay readable, and so does every secret under them, until the application makes a new key,
  protects its secrets again (`ISettingReprotector`) and removes the old keys.
- A host with both protected columns and secret settings gets each sentence once per package that finds the gap.

## Rejected alternatives

- **A warning at start.** Data Protection already logs one. Rejected: the fail-open default is what ADR-0206 and
  ADR-0227 refused for the same key ring.
- **A switch that lets a released host start as before.** It softens the upgrade. Rejected: a switch that fails
  open stays on, and the change it softens is one line in `Program.cs`.
- **One check in `Elarion.DataProtection` for both.** No shared file. Rejected: a host with secret settings and no
  protected column does not reference that package.
- **Leaving settings as documented.** Rejected: two features on one key ring with two strengths of guarantee, and
  the weaker one holds the secrets most hosts have.
