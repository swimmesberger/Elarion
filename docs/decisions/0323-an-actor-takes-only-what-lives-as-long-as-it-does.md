---
type: Architecture Decision Record
title: "ADR-0323: An actor takes only what lives as long as it does"
description: "What an actor takes in its constructor stays with it until it passivates. A service the build knows to be scoped or transient fails the build (ELACT015), because its database session would keep a pooled connection for that long. A method that needs one creates a scope with IServiceScopeFactory. A service is asked for by its key, so an actor can take a role lease."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-29T10:45:00Z }
status: draft
---
# ADR-0323: An actor takes only what lives as long as it does

- Status: Proposed
- Date: 2026-12-29
- Amends: [ADR-0042](0042-in-memory-actors.md) ("DI": which services a constructor may name, and how they are resolved)
- Related: [ADR-0309](0309-an-actor-is-live-memory-of-one-process.md) (what lasts belongs to a durable block),
  [ADR-0310](0310-a-role-lease-elects-a-holder-and-routes-nothing.md) (a role lease is registered by its role),
  [ADR-0066](0066-low-allocation-connection-dispatch.md) (the same rule for a singleton handler),
  [spec 0157](../../specs/0157-actors-in-one-process.md) FR-009

## Context

ADR-0309 sends everything that has to last to the blocks that keep it: a durable object, a queue, a journal, a job, a role lease. An
actor therefore calls them from its methods, and the natural way to get at one is a constructor parameter. Two things went wrong
there, and neither showed before the application ran:

1. **A scoped service stayed for the life of the actor.** An activation has one DI scope, from the first call until the actor
   passivates, five minutes after the last one by default. `IQueue<T>`, `IJobs`, `IDurableObjects`, `IJournal<T>` and
   `IHandlerSender` are scoped, because each writes on the SQL session of its scope. That session keeps its connection from the
   first statement until the scope ends. In a trial, five actors with a session in the constructor were called once each, and all
   five kept an open connection while they were idle. A pool has 100 by default, so the hundred and first active key waits for a
   connection and fails, on a day with more keys than in any test. An EF Core context would also keep every entity it has read.
2. **A service with a key was resolved without it.** A role lease is registered by its role, so it is asked for with
   `[FromKeyedServices("printer")] IRoleLease`. The generator wrote `GetRequiredService<IRoleLease>()`. That compiled, and the first
   call threw. The generator of durable objects had the same defect.

## Decision

1. **The constructor of an actor takes what lives as long as the actor.** A parameter whose service the build knows to be scoped or
   transient is the error `ELACT015`. The message names the way out: take `IServiceScopeFactory`, create a scope in the method, and
   resolve the service from it. `IServiceProvider` counts as scoped, since the one an actor gets is that of its activation, and
   everything resolved from it stays as long.

2. **"Knows" is one table, the one of ADR-0066** (`ServiceLifetimeKnowledge`): the framework's own services, an EF Core context, and
   the `[Service]` classes of the compilation. It now has every public service the packages register per scope, and a test compares
   it with the registrations. A store that one provider registers per scope and another as a singleton counts as scoped, so
   an application changes its provider without changing an actor. `ISqlDatabase` is the one exception. It is a singleton that holds
   no connection, and an actor that writes in batches takes it. Only an application with a database per tenant has it per scope, and there the
   scope of an actor has no tenant, so it cannot use it from the constructor.

3. **What the build does not know is allowed.** A singleton handler refuses an unknown service (`ELSG012`), because it has another
   choice: to stay scoped. An actor has none, and most of what is unknown is a client or a connection registered by hand as a
   singleton. The same holds for a service with a key: its lifetime cannot be seen, and a role lease is a singleton.

4. **The generated code asks as the container would.** A key is passed on, whatever constant it is. A parameter with the default
   `null` gets the service when it is registered and `null` otherwise. Any other parameter needs its service, and
   a nullable type alone does not make it optional. Durable objects follow the same rule from the same code.

5. **The scope of the activation stays.** It holds what the application registers as transient or scoped and the build does not know,
   and disposes it when the actor passivates.

## Consequences

- An application whose actor takes a scoped service gets a build error with this release. The change is a few lines per method, and
  the page on the actor runtime shows them.
- What a method writes through its scope commits on its own and never with the caller, because a turn is a piece of work of its own. Several
  writes commit together only in a unit of work, which a handler sent through `IHandlerSender` brings. The page says both.
- The connection goes back to the pool at the end of the method, so the number of active keys no longer matters to the pool. The
  test runs twelve actors on two connections.
- A service of the application that only wraps a scoped one is found when it is a `[Service]`, which is scoped by default. One that
  has no state and was scoped only by that default is refused as well; `[Service(Scope = ServiceScope.Singleton)]` says what it is.
- A service registered by hand as scoped still gets through. The build would have to follow the registrations to know it, which it
  cannot do across assemblies.
- A new scoped service of a package needs its line in the table, and the test says so.

## Rejected alternatives

- **A scope for each turn, with the services passed in anew.** The constructor runs once, so a field would have to change behind the
  back of the class, or the parameter would be a proxy that finds the current scope, which is ambient state (ADR-0247). Every call
  would pay for a scope, also the many that only read a field, and those are what actors are for.
- **Services as parameters of a method**, marked with `[FromServices]` and left out of the facade. It is the shortest to write, and
  it may come later. It adds a second way to inject, needs rules for `[Reentrant]` and for streams, and saves two lines.
- **An `IActorContext.CreateScope()` or a helper that runs a delegate in a scope.** `IServiceScopeFactory` is what every .NET
  application uses for the same thing in a hosted service. A name of our own would have to be learned and does no more.
- **A warning.** The failure appears under load and looks like a database that is too small. A warning that nobody reads costs the
  same afternoon as none, and no application needs the refused form.
- **An error for unknown services as well.** Half of the actors in the samples and pages take one, and each is right.
- **No scope for the activation.** Transient services that must be disposed would live in the root provider until the process stops.
- **Let the SQL session give its connection back between statements.** It would help actors, and it would change the session for
  everybody: temporary tables, session settings and the row security of a tenant are bound to the connection.
- **Closest existing blocks**: the scope that `WriteBehindBuffer` and the workers of queues create per batch is the same recipe, not a
  block to reuse. `ELSG011` and `ELSG012` are about a handler registered once; the rule for unknown services differs, so the
  diagnostic is one of its own.
