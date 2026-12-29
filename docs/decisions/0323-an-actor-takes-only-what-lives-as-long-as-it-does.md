---
type: Architecture Decision Record
title: "ADR-0323: An actor takes only what lives as long as it does"
description: "What an actor takes in its constructor stays with it until it passivates. A service the build knows to be scoped or transient fails the build (ELACT015), because its database session would keep a pooled connection for that long. A method takes it as a [FromServices] parameter instead, which the facade leaves out and which comes from a scope of the call. A service is asked for by its key, so an actor can take a role lease."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-29T10:45:00Z }
status: stable
---
# ADR-0323: An actor takes only what lives as long as it does

- Status: Accepted (2026-12-29)
- Date: 2026-12-29
- Amends: [ADR-0042](0042-in-memory-actors.md) ("DI": which services a constructor may name, and how they are resolved)
- Amended by: [ADR-0324](0324-a-node-timer-takes-the-services-of-a-run-as-parameters.md) (proposed; decision 2: `[FromServices]` lives in
  `Elarion.Abstractions.DependencyInjection`, because node timers take it too)
- Related: [ADR-0309](0309-an-actor-is-live-memory-of-one-process.md) (what lasts belongs to a durable block),
  [ADR-0310](0310-a-role-lease-elects-a-holder-and-routes-nothing.md) (a role lease is registered by its role),
  [ADR-0066](0066-low-allocation-connection-dispatch.md) (the same rule for a singleton handler),
  [spec 0157](../../specs/0157-actors-in-one-process.md) FR-009 and FR-015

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
   transient is the error `ELACT015`. The message names the way out, which is the next point. `IServiceProvider` counts as scoped, since
   the one an actor gets is that of its activation, and everything resolved from it stays as long.

2. **A method takes what one call needs, as a parameter.** `[FromServices]` of `Elarion.Actors` marks it, or `[FromKeyedServices]` for a
   service with a key. The facade leaves such a parameter out, so a caller neither sees nor passes it. The generated code of the call
   creates a scope, resolves all of them from it, and ends it before the caller has the answer. A call that interleaves with
   another in a `[Reentrant]` actor therefore has a scope of its own, and a method without a service pays for none. The scope carries nothing of the
   caller, as before. A method enters a tenant on its first line, which works because the services look for the tenant when they are
   used and not when they are created; a test holds that for a store per tenant.

   Where a call has no such scope, the build refuses the parameter with `ELACT016`. A stream is read after the call that attached it.
   `IActorLifecycle` has defaults, so `OnActivateAsync` with another parameter would compile and never run. Both take
   `IServiceScopeFactory` and create a scope themselves.

3. **"Knows" is one table, the one of ADR-0066** (`ServiceLifetimeKnowledge`): the framework's own services, an EF Core context, and
   the `[Service]` classes of the compilation. It now has every public service the packages register per scope, and a test compares
   it with the registrations. A store that one provider registers per scope and another as a singleton counts as scoped, so
   an application changes its provider without changing an actor. `ISqlDatabase` is the one exception. It is a singleton that holds
   no connection, and an actor that writes in batches takes it. Only an application with a database per tenant has it per scope, and there the
   scope of an actor has no tenant, so it cannot use it from the constructor.

4. **What the build does not know is allowed.** A singleton handler refuses an unknown service (`ELSG012`), because it has another
   choice: to stay scoped. An actor has none, and most of what is unknown is a client or a connection registered by hand as a
   singleton. The same holds for a service with a key: its lifetime cannot be seen, and a role lease is a singleton.

5. **The generated code asks as the container would.** A key is passed on, whatever constant it is. A parameter with the default
   `null` gets the service when it is registered and `null` otherwise. Any other parameter needs its service, and
   a nullable type alone does not make it optional. The constructor, the parameters of a method and durable objects follow the same rule
   from the same code.

6. **The scope of the activation stays.** It holds what the application registers as transient or scoped and the build does not know,
   and disposes it when the actor passivates.

## Consequences

- An application whose actor takes a scoped service gets a build error with this release. The parameter moves from the constructor to
  the methods that use it.
- The safe way is now the short one: a scoped service is one parameter, and it cannot be kept by accident unless somebody assigns it to
  a field. A test of the plain class passes a double as an argument.
- `Microsoft.AspNetCore.Mvc` has an attribute of the same name. The generator takes either, because the MVC one on an actor's method would
  otherwise be an ordinary parameter and ask the caller for the service. A file that imports both namespaces, such as an endpoint that takes
  `[FromServices] IActorSystem`, has to write one of them out. The compiler says so (`CS0104`).
- A call pays for its scope also when it returns before it uses the service: 0.3 kB for a small service and 1 kB for `IDurableObjects` with the
  session under it (`ActorCallBenchmarks`; the time was below the noise of the measurement). It takes no connection, since the session does
  that with its first statement. An actor for which 1 kB per call is too much creates the scope itself, behind its condition.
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
- **Only `IServiceScopeFactory`, and a scope the method creates.** This was the first version of this record. It is correct and stays
  possible, but it makes the safe way three lines and the refused one a single parameter, and each method has to get it right
  again.
- **The attribute of ASP.NET Core MVC and none of our own.** A module does not reference ASP.NET Core, and an actor is in a module.
- **No attribute, as in a minimal API,** which asks the container at run time whether a type is a service. The facade is written by the
  build, which knows only some services. A wrong guess would put a service into the signature callers see, or take a value out of it.
- **A name of our own**, such as `[FromScope]`. It would avoid the conflict above, and everybody would have to learn it for something
  .NET already has a word for.
- **Services as parameters of `OnActivateAsync`.** The runtime calls it through an interface. The generated code would need a second way
  to start an actor, for one method that few actors have.
- **`ELACT012` for streams as well.** It is about the token, and spec 0157 says that it refuses nothing else.
- **An `IActorContext.CreateScope()` or a helper that runs a delegate in a scope.** Where a scope of one's own is needed, `IServiceScopeFactory`
  is what every .NET application uses for it in a hosted service.
- **A warning.** The failure appears under load and looks like a database that is too small. A warning that nobody reads costs the
  same afternoon as none, and no application needs the refused form.
- **An error for unknown services as well.** Half of the actors in the samples and pages take one, and each is right.
- **No scope for the activation.** Transient services that must be disposed would live in the root provider until the process stops.
- **Let the SQL session give its connection back between statements.** It would help actors, and it would change the session for
  everybody: temporary tables, session settings and the row security of a tenant are bound to the connection.
- **Closest existing blocks**: the scope that `WriteBehindBuffer` and the workers of queues create per batch is the same recipe, not a
  block to reuse. `ELSG011` and `ELSG012` are about a handler registered once; the rule for unknown services differs, so the
  diagnostic is one of its own.
