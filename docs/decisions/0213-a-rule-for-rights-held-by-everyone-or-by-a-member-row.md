---
type: Architecture Decision Record
title: "ADR-0213: A rule for rights held by everyone or by a member row, once a second application needs it"
description: "No building block yet for a right that a row gives everyone by a flag, or a caller by a member row with a flag, gated by a permission, with the caller's own part withdrawn under a session claim; the shape one application wrote by hand is recorded with the block it would become, to be built when a second use appears."
status: draft
---
# ADR-0213: A rule for rights held by everyone or by a member row, once a second application needs it

- Status: Proposed
- Date: 2026-12-14
- Related: [ADR-0089](0089-resource-authorization-composes.md) (resource authorization composes),
  [ADR-0095](0095-one-resource-rule-for-list-point-check-and-complement.md) (one rule for the list, the point check
  and the complement), [ADR-0013](0013-resource-and-data-level-authorization.md) (the resource grants table)

## Context

An application gave its shared mailboxes per-right access: reading, sending and deleting, each given to **everyone** by
a flag on the mailbox row (`EveryoneReads`, `EveryoneSends`, `EveryoneDeletes`) and to **individual members** by a row
of an application-owned membership table with a flag per right (`CanSend`, `CanDelete`). It composed the rule from
the `QueryAuthorizers` building blocks, and the complement and the inverse came from the same rule. One private helper
held the shape, called once per right:

```csharp
private static IQueryAuthorizer<Mailbox> Granting(
    Expression<Func<Mailbox, bool>> everyone, Expression<Func<MailboxMember, bool>> member, string? permission = null) {
    var mailboxes = QueryAuthorizers.AnyOf(
        QueryAuthorizers.Rows(ForEveryone(everyone)),                 // a shared row's flag: everyone
        QueryAuthorizers.UnlessClaim(ViewAsClaim.ClaimType,           // what is the caller's own is off while viewing as
            QueryAuthorizers.ForUser<Mailbox, Guid>(Expr.Expand((Mailbox m, Guid userId) =>
                m.OwnerUserId == userId                               // a personal row: its owner
                || (m.OwnerUserId == null && m.Members.Any(x => x.UserId == userId && member.Invoke(x)))))));
    return Gated(permission is null                                   // RequireUserId, then the base permission
        ? mailboxes
        : QueryAuthorizers.WhenPermission(permission, mailboxes));    // and the right's own permission
}
```

Its parts, in the terms of the published page:

1. **Everyone**, by a predicate over the row: `Rows(row => row.IsShared && row.EveryoneHas)`.
2. **The caller**, by a member row of a collection navigation whose principal id is the caller's and whose flag holds:
   `ForUser((row, id) => row.Members.Any(m => m.UserId == id && m.Has))`, with the owner of a personal row as a
   second arm of the same relation.
3. **Withdrawn for a session**: the caller's part under `UnlessClaim`, so a view-as session shows what everyone may.
4. **Gated**: `AllOf(RequireUserId, WhenPermission(base, …))`, and for a right beyond reading also its own permission.

Everything in it is already a building block and invertible; what the helper adds is the arrangement, and the
expression splice that puts a member-row predicate inside a `ForUser` relation (`Expr.Expand` and `Invoke`). The
framework's own sharing, `[ResourceFilter(Shared = true)]` over `elarion_resource_grants`, does not fit: it stores one
row per principal, resource and operation in a framework table, while this application keeps its access as columns of
its own tables, with "everyone" as a flag rather than a role, and edits the rights of a member in one row.

## Decision

**No building block now.** The shape has one user. A block designed from one use would fix choices a second use may
make differently: whether "everyone" is a flag or a role, whether the owner arm belongs to it, which part a session
withdraws, whether the gate is part of it. The composition from building blocks works, is invertible, and costs one
private helper in the application.

**When a second application, or a second access table in the same one, needs it**, the block to decide on is:

```csharp
// A right held by everyone where the row says so, and by the caller where a member row says so.
QueryAuthorizers.Members<Mailbox, MailboxMember, Guid>(
    members: mailbox => mailbox.Members,          // a collection navigation, or a join as Via takes it
    principal: member => member.UserId,
    holds: member => member.CanSend,              // optional: a member row without a flag holds every right
    everyone: mailbox => mailbox.EveryoneSends);  // optional: the row's own flag for everyone
```

- It is a `ForUser` over the member rows, or'ed with a `Rows` over the flag, so it is invertible by construction and
  needs no expression splicing in the application.
- It grants and does not gate: the permission, the owner arm and the session withdrawal stay `WhenPermission`,
  `ForUser` and `UnlessClaim` around it, as the published page composes every other rule.
- Per right, an application either builds one rule per right (as this one does) or one rule with `ForOperations` per
  operation; the block takes no operation of its own.

## Consequences

- An application with this shape keeps writing the helper, about fifteen lines, and the expression splice it needs.
- The next request for it starts from this record and from two uses, and the block's options are decided against both.
- Nothing changes in the framework now.

## Rejected alternatives

- **Building the block now** from one application's rule: see the decision.
- **Pointing applications at the resource grants table** instead: it has no "everyone" short of a role, stores a row per
  operation, and makes the application give up its own tables for its access data.
- **A member-row option on `[ResourceFilter]`**: generated filters take property names, so the member flag per right
  would need one filter per right, and the generator would grow a second sharing model next to `Shared`.
