---
type: Architecture Decision Record
title: "ADR-0329: An agent belongs to the store that has its purpose"
description: "In a host with several stores a service account stays the application's and names no tenant. It is an agent of a store because its purpose is a row there, and it works in that store only. Only a person who runs the whole application gives an account its first purpose in a store."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-30T17:00:00Z }
status: stable
---
# ADR-0329: An agent belongs to the store that has its purpose

- Status: Accepted
- Date: 2026-12-30
- Amends: [ADR-0328](0328-an-independent-agent-acts-as-itself.md) (its point 12 on tenants)
- Related: [ADR-0327](0327-tenancy-is-a-package-over-stores.md), [ADR-0256](0256-a-service-account-owns-app-passwords-and-a-rotation-overlaps.md),
  [spec 0167](../../specs/0167-independent-agents.md), [spec 0168](../../specs/0168-operating-service-accounts.md)

## Context

ADR-0328 gave a service account a tenant, so that whoever manages the accounts decides whose data an agent reaches. The same day
ADR-0327 made a tenant a store: no table of the framework names one, core and the batteries ask for the store of a scope, and app
passwords with their service accounts are in the application's own store, because a sign-in is checked before a tenant is known.

Three questions stay: who manages the accounts, in which store an agent works, and how the administrator of one tenant is kept
from using the rights of an account that was made for another one. An application without tenants has one store and none of them.

## Decision

1. **A service account is the application's and names no store.** Its name is unique in the application. The module `AppPasswords`
   answers a call in the application's own store only (`service_account.own_store_required`). So the people who run the whole
   application manage the accounts, and those of a tenant do not see them.
2. **An account is an agent of a store when its purpose is there.** The row with its instructions, its tasks and its texts are in that
   store, as an application's data is. The agent is listed, woken, changed and stopped there, and each of its operations runs there,
   whatever way the application finds the store of a request. Nothing else says that it belongs there.
3. **Only somebody whose sign-in names no store gives an account its first purpose in one.** That is a person who works for the
   whole application and named the store with the request, or the application's code. From then on the people of the store change
   the text, mute occasions, and turn the agent on and off, each with their permission. An account without a purpose there is not found for
   them, so they do not learn of it.
4. **One account can have a purpose in several stores.** Those are several agents that share a name and rights: each has its own text,
   tasks, schedule and limits, and none sees the others. Taking a right from the account, or disabling it, reaches all of them.
5. **The application's own store has no agents,** as it has no mails and no workflows.

## Consequences

- An application without tenants notices nothing: its one store has the accounts and the purposes.
- A host with fifty tenants that all want the complaints agent needs one account and fifty purposes, where ADR-0328 needed fifty
  accounts. Who wants them to have different rights makes several accounts.
- Exporting or erasing a tenant takes its agents with it and leaves the accounts.
- The administrator of a tenant depends on the people who run the application for a new agent and for a change of its rights.
- A purpose can name an account that is gone: the two are in different databases, so no foreign key holds them together. Such an
  agent cannot run, and the page says why.

## Alternatives

- **A column with the store's key on the account.** It is the tenant column that ADR-0327 took out of eleven tables, with its null for
  the application without tenants and its unique index that has to treat null as a value.
- **The accounts in the store of each tenant.** Rights and purpose would be in one place, and a tenant could manage its own accounts. But a
  secret arrives before the store is known, so it needs an index as devices have, and every script of an application with tenants would have
  to say where it belongs. It can be added when an application needs its tenants to manage accounts.
- **Letting the people of a store pick any account.** Then they choose among the accounts of all tenants, see their names, and take
  the rights of the strongest one for their text.
- **A permission for it in the module of the agents.** An administrator of a tenant usually holds every permission, so it would be held by
  those it is meant to stop. ADR-0327 found the same for work across tenants.
