---
type: Architecture Decision Record
title: "ADR-0324: A node timer takes the services of a run as parameters"
description: "A node timer fills what one process keeps in memory, so its class lives as long as the process, while what it loads from lives as long as a run. A [NodeTimer] method takes such a service as a [FromServices] or [FromKeyedServices] parameter from the scope the run already has. The attribute moves from Elarion.Actors to a namespace of its own in Elarion.Abstractions. A singleton that is registered only under its interfaces is refused (ELJOB011), because the timer would fill another instance."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-29T17:00:00Z }
status: stable
---
# ADR-0324: A node timer takes the services of a run as parameters

- Status: Accepted (2026-12-29)
- Date: 2026-12-29
- Amends: [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md) (decision 10: what the method of a node timer may take) and
  [ADR-0323](0323-an-actor-takes-only-what-lives-as-long-as-it-does.md) (decision 2: where `[FromServices]` lives)
- Related: [spec 0069](../../specs/0069-schedules-and-node-timers.md) FR-029, FR-039 and FR-040

## Context

ADR-0323 lets a method of an actor take a scoped service as a parameter, because the actor lives longer than a call. The maintainer
asked whether that is of use beyond actors. It is where generated code calls a method of an object that outlives the call, and a look
at everything the generators call found one more such place:

| What generated code calls | How long the object lives | How it takes a scoped service |
| --- | --- | --- |
| A handler, a consumer of a queue or a journal, a job | one call | constructor |
| A handler that is a singleton by `[HandlerScope]` | the process | not at all: the build asks for singletons, or for the default scope |
| A durable object | one call | constructor |
| A `[ConsumeEvent]` method | one delivery, unless its class is a singleton | constructor, or the handler form |
| A workflow | one advance of a run | not at all, by design: only its steps reach the application |
| An actor | until it passivates | a parameter (ADR-0323) |
| **A `[NodeTimer]` method** | as long as the process, when it is of use | **no good way** |

A node timer is for what one process keeps in memory (ADR-0221). The object that keeps it has to be a singleton, and what it loads from
is scoped, as everything on the SQL session is. The published pages showed both in one class that nobody could use:

```csharp
public sealed class PriceListCache(IPriceLists lists) {
    [NodeTimer("5m")]
    public async Task RefreshAsync(CancellationToken ct) => Current = await lists.LoadAsync(ct);

    public PriceList? Current { get; private set; }
}
```

A module registers the class of a timer per scope, and each run has a scope of its own. So each run filled a new instance and threw
it away, and a reader got another one, whose `Current` was `null`. As a singleton the class could not take `IPriceLists` in its constructor. The
form that worked was a singleton with `IServiceScopeFactory` that creates a second scope inside the one the run already has.

## Decision

1. **The method of a node timer takes services as parameters.** `[FromServices]` marks one, or `[FromKeyedServices]` one with a key.
   They come from the scope of the run, so there is no second one, and they end with it. A key and a default of `null` mean what they
   mean in ADR-0323, from the same code. A static method takes them too, which until now had no way to a service at all. A
   `CancellationToken` stays as it is, and any other parameter is still `ELJOB011`.

   ```csharp
   [Service(Scope = ServiceScope.Singleton)]
   public sealed class PriceListCache {
       [NodeTimer("5m")]
       public async Task RefreshAsync([FromServices] IPriceLists lists, CancellationToken ct) => Current = await lists.LoadAsync(ct);

       public PriceList? Current { get; private set; }
   }
   ```

2. **The attribute lives in `Elarion.Abstractions`, in the namespace `Elarion.Abstractions.DependencyInjection`.** `[NodeTimer]` is in
   that package, and a module that has a timer need not know actors. The one of `Elarion.Actors` goes; it was never released. The
   namespace holds nothing else on purpose. `Microsoft.AspNetCore.Mvc` has an attribute of the same name, and a file that imports both
   namespaces has to write one out. The root namespace is imported by nearly every file of an application, also by those with endpoints of
   their own. The generator takes the MVC attribute as well, as it does for actors.

3. **A singleton the timer cannot reach is refused.** A `[Service]` class with an interface is registered under the interface and not as
   itself. The timer asks for the class, so it would get an instance of its own per run, and readers of the interface would never see
   what it loaded. For a singleton that is `ELJOB011`, which names the way out, `AsSelf = true`. A scoped service has nothing to keep, so there
   the second instance does no harm and stays allowed.

4. **Nothing else takes such parameters.** The table above says why. A `[ConsumeEvent]` method on a singleton is the one case left. Its class is scoped
   unless somebody changes it, and the form with a handler is the preferred one anyway, so it waits for a use.

## Consequences

- The pages show a class that works, and a test runs it: two runs, one instance, a service of its own for each run.
- The three parts of the framework that hand out services per call now read the same: an endpoint, an actor, a timer.
- A service that is not registered is found by the first run, which fails and is logged, and not by the container's check at the
  start, as one in a constructor is.
- A class whose timer assigns a member and that is not a singleton still builds, and still loses what it loaded. The pages, the
  attribute's documentation and the skill say that such a class is a singleton.
- An actor's file imports one more namespace.

## Rejected alternatives

- **A warning for a timer that assigns a member of a class that is no singleton.** It would have found the example above. The build does
  not see a class that the module registers by hand, so it would warn about right code, and it would miss a value that goes into a
  dictionary or through another method. The failure is not hidden either: the first reader gets nothing. This can be added later.
- **Register the class of a timer as a singleton by itself.** Its constructor could then take no scoped service, which timers that write
  elsewhere do today, and a service in Elarion is scoped unless it says otherwise.
- **Resolve a singleton by its interface and cast it.** It would need no `AsSelf`, until a decorator, a second implementation or a test's fake
  is registered for the interface. Then the cast fails while the application runs.
- **Services without an attribute.** A timer has no caller, so a parameter can be nothing but a service. A forgotten `int count` would then
  be asked from the container at run time instead of failing the build, and the same signature would mean something else on an actor.
- **One attribute for actors and another for timers.** Two names for the same thing, and a class that has both would need both.
- **The root namespace `Elarion.Abstractions`, or `Microsoft.Extensions.DependencyInjection` next to `[FromKeyedServices]`.** The
  first would break the endpoints of applications with `CS0104`. So would the second, which a web project imports in every file.
- **Only `IServiceScopeFactory`.** It is right and stays possible. It is four lines and a second scope for the one thing a timer is for.
- **Closest existing blocks**: the parameters of an actor's method (ADR-0323), which this extends, and the constructor, which cannot
  take a service that lives shorter than its class.
