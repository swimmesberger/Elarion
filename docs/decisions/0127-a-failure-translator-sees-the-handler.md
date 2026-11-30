---
type: Architecture Decision Record
title: "ADR-0127: A unit-of-work failure translator sees the handler whose unit of work failed"
description: "IUnitOfWorkFailureTranslator.Translate takes a UnitOfWorkFailureContext with the exception and the handler's HandlerMetadata, so a translator can answer for one module's handlers only; the bare-exception signature is replaced, not kept."
status: draft
---
# ADR-0127: A unit-of-work failure translator sees the handler whose unit of work failed

- Status: Proposed (implemented 2026-11-30)
- Date: 2026-11-30
- Related: [ADR-0003](0003-decorator-attachment-predicates.md) (introduced the translator),
  [ADR-0123](0123-after-commit-work.md) (`[TransactionIsolation]`, whose serialization failures a translator answers)

## Context

`IUnitOfWorkFailureTranslator.Translate(Exception)` received only the exception. A translator therefore answered for
every handler in the application or for none. With `[TransactionIsolation(IsolationLevel.Serializable)]` a consuming
application moved one module's commands onto the framework transaction. These commands answer a serialization failure,
a deadlock or a concurrency exception with a module-specific `Conflict`, and every other module keeps the default
answer. The translator could not tell those commands apart, so the application set a flag in a scoped service when
the handler started and read it back in the translator. That flag is mutable request state whose only job is to say
which handler is running. It also gives the wrong answer once one scope dispatches a second handler.

## Decision

`Translate` takes a `UnitOfWorkFailureContext` (`Elarion.Abstractions.Pipeline`, a record) with `Exception` and
`Handler`, the `HandlerMetadata` of the handler whose unit of work ended. A translator scopes its answer by a marker
attribute (`context.Handler.GetAttribute<T>()`), by the handler's namespace or by its request type, and returns `null`
for every other handler.

- `TransactionDecorator` already receives the handler's `HandlerMetadata` from the generated pipeline (ADR-0123). A
  decorator composed by hand without it falls back to the inner handler's type, which is the handler itself only when
  the decorator is innermost.
- The context is built only on the exception path, so a successful command allocates nothing extra.
- `Handler` is the outermost handler of the unit of work. A nested handler joins it and does not end it, and its
  exception reaches the outer decorator, which reports the outer handler.

The old signature is replaced, not overloaded. Two default interface members that call each other recurse when a
translator implements neither. A default only on the new member keeps the old member abstract, so every new translator
would have to implement a method nothing calls. Elarion is pre-1.0, and the migration changes one parameter.

## Consequences

- An application drops the scoped flag; its translator checks the handler instead.
- Existing translators fail to compile until they change `Exception exception` to `UnitOfWorkFailureContext context`
  and read `context.Exception`.
- The context is a record, so a later field (the isolation level, say) is an additive `init` property, not a third
  signature.

## Rejected alternatives

- **The method name (`"settlements.update"`) in the context.** A method name belongs to a transport. A handler sent
  in-process, or with no RPC binding, has none. The handler's type, namespace and attributes identify it in every
  case.
- **`[TranslateFailuresWith(typeof(T))]` on the handler, so a module's translator runs only for its handlers.** It adds
  a second registration path, and the generator would have to resolve a translator per handler. A translator that
  checks a marker attribute reaches the same result with the one existing seam. Revisit it if the cost of asking every
  translator ever shows up; today the translators run only when the unit of work has already failed.
- **Keep the old signature through a default interface method.** See the decision above.
