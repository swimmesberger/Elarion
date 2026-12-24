---
type: Architecture Decision Record
title: "ADR-0266: An app password names its holder beside its owner"
description: "What uses an app password for its owner, such as an agent session or a build job, is an attribute of the app password, a kind and an id in the application's words, and no further kind of principal: it is returned in listings, in the match and as claims, survives a rotation, grants nothing, can be revoked by, and is counted against a cap of its own."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-24T10:00:00Z }
status: stable
---
# ADR-0266: An app password names its holder beside its owner

- Status: Accepted
- Date: 2026-12-24
- Amends: [ADR-0256](0256-a-service-account-owns-app-passwords-and-a-rotation-overlaps.md) (a rotation also carries over
  the holder, and an app password with a holder counts against a cap of its own). Its refusal of an open set of principal
  kinds stays.
- Related: [ADR-0237](0237-an-api-token-is-an-app-password-cut-to-the-permissions-it-names.md) (the permission ceiling),
  [spec 0107](../../specs/0107-app-password-holder.md)

## Context

An app password belongs to a person or to a service account (ADR-0256). A person also hands credentials to things that work
for them: a coding agent's session, a build job started from their laptop. The application issues an app password for each,
and every request then looks like the person's. An application that must record who made a write, for provenance or an audit,
can not tell "Ada" from "a session of Ada's".

ADR-0256 rejected an open set of principal kinds because nobody needed a third. Now somebody has a use for naming one. Two
shapes answer it:

1. **A further principal kind.** The session owns the app password, and a relation says whom it works for.
2. **An attribute beside the owner.** The person owns the app password, and it says what uses it.

What the session may do settles it. It acts with the person's permissions, cut to what the token names, and must stop when
the person loses them or leaves. That is what the owner of an app password is.

## Decision

### 1. The holder is an attribute of the app password

- An app password may name its **holder**: a `Kind` (`agent-session`) and an `Id` (`8f3a…`), given at creation in
  `AppPasswordCreateOptions.Holder`. Both are the application's words. Elarion compares them and does not interpret them.
- The owner, `ICurrentUser.UserId`, the roles, the principal kind and the account checks stay as they are. A service account's
  app password may have a holder too: the job of a build server.
- It is part of what the app password is, like its owner: it can not be changed afterwards. A provenance that can be edited is
  none.

### 2. It grants nothing, and is as true as the code that sets it

- No authorization rule of Elarion reads the holder. The scope is the place that limits a token.
- Elarion does not check that the session exists or that it is the one sending the secret. Whoever has the secret is taken for
  the holder, as for the owner. An application that records provenance decides the holder itself and never copies it from what
  a client claims.

### 3. A kind and an id, in characters that are safe everywhere

- The kind follows the rule of an application scope's name: 1 to 64 lowercase ASCII letters, digits, `-`. `user` and
  `service-account` are refused, so a log that prints a principal's kind or a holder's kind can not confuse the two.
- The id is 1 to 256 printable ASCII characters without spaces. GUIDs, URLs and the ids of build systems fit; a line break
  that would forge a log line does not.
- Both are required. A kind alone would name a class of things, which is what the app password's name is for.

### 4. The handler reads it from the current user

- Both schemes add `elarion:app_password_holder_kind` and `elarion:app_password_holder_id`, and
  `ICurrentUser.GetAppPasswordHolder()` reads them. Two claims, because one with a separator would have to be parsed by every
  policy that compares it.

### 5. A rotation carries it over; a holder is revoked in one call

- The successor of a rotation has the holder of what it replaces. A new session gets a new app password, not a rotated one.
- `RevokeAllAsync(owner, holder)` ends everything a session holds, replaced app passwords included. `RevokeAnyAsync(holder)`
  does it whoever owns them, for an administrator. Both return a number, because a session that never got a credential ends as
  well.
- `ListAllAsync` filters by holder or by kind of holder. An owner's own listing is short by its caps, so it needs no filter.

### 6. App passwords with a holder have a cap of their own

- `MaxPerUser`, 10 by default, guards the credentials a person makes by hand and keeps an eye on. Software makes those with a
  holder, one per session, and a busy day has more than ten. Counted together, the sessions would keep the person from
  connecting a phone.
- They are counted against `MaxHeldPerUser`, 100 by default. A cap stays, because a loop that creates sessions is a fault
  somebody should notice, and because the rows of one owner stay few. Expired ones make room when the next one is created
  (spec 0081), so an application that gives sessions an expiry rarely meets it.
- The replaced ones of a rotation have the same two caps, as ADR-0256 decided for one.

## Consequences

- An application records the person and the session from `ICurrentUser`, without a table of its own.
- **During a rolling upgrade** a node of the version before knows no holder: it signs the session in as the person alone, and
  a rotation on it creates a successor without the holder. Create the first app password with a holder once every node runs
  the new version.
- The store seam gains `RemoveHeldAsync`, and `AddAsync` and `ReplaceAsync` count only app passwords of the same class. An
  application with a store of its own has to follow.
- An owner can hold 110 current app passwords instead of 10. A listing for a person should group or leave out those with a
  holder.
- Ending a session is the application's call. Elarion does not know when it ends, so an expiry is the safety net.

## Rejected alternatives

- **A further principal kind, built in or open.** The session would need roles of its own or a rule that borrows the person's,
  a check that the person still exists, an off switch and a principal: everything a service account has, and then a relation to
  the person on top. `UserId` would become the session's id, so every rule of the application that compares an owner would
  refuse it. And the list of kinds would never end, since each application has its own.
- **A service account per session.** It holds roles of its own, so it does not lose what the person loses, and an
  administrator's list fills with sessions.
- **A table of the application's, keyed by the app password's id.** It works today. But a rotation changes the id, a revoke
  leaves the row behind, and each request reads a second table. Every application with this need would build the same one.
- **The name of the app password.** It is free text for people, and nothing can be found or revoked by it safely.
- **An application scope for it** (`agent-session:8f3a`). The scope says what a token may do, and an app password has one.
- **A bag of properties** (JSON, or a list of claims). It invites permissions into it, has no index and no rule for its size,
  and nobody asked for a second value.
- **Counting toward `MaxPerUser`** and telling applications to raise it. The cap would then no longer limit what it is for.
- **Not counting them.** Nothing would stop a loop.
- **A cap per holder kind.** A setting per kind of the application, for a limit that is a safety net.
- **Changing the holder in a rotation.** The replaced secret would belong to one session and its successor to another, and a
  revoke by holder would miss one of them.
