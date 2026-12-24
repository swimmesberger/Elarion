---
type: Specification
title: "Spec 0107: The holder of an app password"
description: "An application says what uses an app password for its owner, such as an agent session or a build job, as a kind and an id of its own; Elarion stores it, returns it in listings and in the match, gives it to the caller as claims, keeps it across a rotation, revokes by it, and counts such app passwords against a cap of their own. It grants nothing."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-24T10:00:00Z }
status: stable
---
# Spec 0107: The holder of an app password

## Intent

The baseline is the published page [App passwords](../docs/capabilities/app-passwords.mdx) and
[spec 0094](0094-machine-credentials.md). An app password belongs to a person or a service account. A person may hand one
to something that works for them: a coding agent's session, a build job. A request made with it is the person's request, and
nothing says that the session made it. An application that records who wrote something can only name the person, or keep a
table of its own beside Elarion's, keyed by the app password's id.

After this change the application says what will use an app password when it creates it: the **holder**, a kind and an id in
the application's own words. Elarion stores it, returns it wherever the app password appears, and tells the handler who
serves the request. The owner stays who it was, with the same permissions
([ADR-0266](../docs/decisions/0266-an-app-password-names-its-holder-beside-its-owner.md)).

## User scenarios

### A write shows which session made it (P1)

Given a person who holds the permission `packages.publish`, and an API token of theirs, created with the holder
`agent-session` / `8f3a`:

- When the session calls an operation that requires `packages.publish`, then it runs, `ICurrentUser.UserId` is the
  person's id, and `user.GetAppPasswordHolder()` is `agent-session` / `8f3a`.
- When the person calls the same operation with a token created without a holder, or signed in at the browser, then
  `GetAppPasswordHolder()` is null.
- When the session calls an operation the token does not name, then the answer is `403`, as without a holder.

### A session ends (P1)

Given a person with two app passwords of the session `8f3a`, one of them rotated, one app password of another session and
one without a holder:

- When the application revokes everything of `agent-session` / `8f3a` for this person, then the next request with any
  secret of that session is refused, the replaced one included, and the other two app passwords work.
- When it does so again, then nothing is revoked and nothing fails.

### An administrator looks for agents' credentials (P1)

Given app passwords of several people, some with the holder kind `agent-session`:

- When the administrator lists all app passwords with that kind, then only those are returned, each with its owner and its
  holder.
- When the administrator revokes a holder whoever owns its app passwords, then those of every owner are refused.

### Many short sessions do not use up the person's own app passwords (P1)

Given a person with 9 app passwords without a holder and the default caps:

- When the application creates 20 app passwords with holders for them, then all 20 are created.
- When the person creates one more app password for a phone, then it is created.

### A secret of a session is replaced (P2)

Given an app password with a holder:

- When it is rotated, then the successor has the same holder, and so does the replaced one while it works.

## Requirements

The holder:

- FR-001: `AppPasswordCreateOptions.Holder` MUST give an app password a holder: a kind and an id, both required. An app
  password created without one has none, and its holder can not be set or changed later.
- FR-002: A kind MUST be 1 to 64 lowercase ASCII letters, digits or `-`, and MUST NOT be `user` or `service-account`, which
  name kinds of owners. An id MUST be 1 to 256 printable ASCII characters without spaces. `AppPasswordHolder` MUST refuse
  anything else with an `ArgumentException`.
- FR-003: An app password of a person and one of a service account MUST both be able to have a holder. The owner, its kind
  and `ICurrentUser.UserId` MUST stay what they are without one.
- FR-004: The holder MUST be in what creating, listing and rotating return, and in the `AppPasswordMatch` of a verification.
- FR-005: Both schemes MUST add the claims `elarion:app_password_holder_kind` and `elarion:app_password_holder_id` for an
  app password with a holder, and neither claim for one without. `ICurrentUser.GetAppPasswordHolder()` MUST read them. A
  verifier the host replaced MAY return a holder of its own.
- FR-006: A holder MUST NOT change what a caller may do: the owner's permissions, the token's scope and its permission
  ceiling decide as without one.
- FR-007: A stored app password whose holder this version can not read MUST NOT verify.

Rotation, listing, revoking:

- FR-008: A rotation MUST give the successor the holder of the app password it replaces.
- FR-009: `AppPasswordQuery` MUST narrow `ListAllAsync` to one holder (`Holder`) and to one kind of holder (`HolderKind`),
  together with its other conditions.
- FR-010: `IAppPasswords.RevokeAllAsync(owner, holder)` MUST revoke every app password of that owner with that holder,
  replaced ones included, and return how many there were; none is no failure.
- FR-011: `IAppPasswords.RevokeAnyAsync(holder)` MUST do the same whoever owns them.

The cap:

- FR-012: App passwords with a holder MUST count against `AppPasswords:MaxHeldPerUser`, 100 by default, and not against
  `AppPasswords:MaxPerUser`; app passwords without one MUST NOT count against `MaxHeldPerUser`. The same MUST hold for the
  replaced ones of a rotation.
- FR-013: Reaching either cap MUST fail with `app_password.limit_reached`, whose data names the cap that was reached.

Existing data:

- FR-014: The migration MUST keep every stored app password valid, without a holder.

## Success criteria

- SC-001: An application records who made a write, the person and the session, from `ICurrentUser` alone, without a table of
  its own.
- SC-002: Ending a session is one call.
- SC-003: An application that names no holder notices no change.

## Out of scope

- Principal kinds an application defines itself. The owner stays a person or a service account.
- Permissions, roles or an off switch for a holder. What a session may do is its token's scope.
- A holder record in Elarion: a name, a state or an end of the session. The id points at the application's own.
- Several holders of one app password, or a chain of them.
- Writing the holder into the audit trail, traces or metrics.
- Revoking by kind of holder.

## Decisions

- [ADR-0266](../docs/decisions/0266-an-app-password-names-its-holder-beside-its-owner.md): the holder as an attribute beside
  the owner, and its own cap.
- [ADR-0256](../docs/decisions/0256-a-service-account-owns-app-passwords-and-a-rotation-overlaps.md): owners, rotation.
