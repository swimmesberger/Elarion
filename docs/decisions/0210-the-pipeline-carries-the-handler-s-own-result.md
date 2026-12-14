---
type: Architecture Decision Record
title: "ADR-0210: The pipeline carries the handler's own result"
description: "The pipeline of a handler with declared errors is built over its Result<T, TError…>, not over Result<T>: the result has the members a stage asks for, describes a declared error as an AppError when a stage or a transport asks, and takes an AppError that is exactly that description back as the case; a declared error states its code and kind through IDeclaredError<TSelf>, written for a partial type by a generator the contracts package bundles; the transports keep Result<T> through one adapter outside the pipeline, the generated conversions and ErrorUnionCaller go, and a stored failure keeps its case; a switch that misses a case fails the build, as the compiler's CS8509 for an expression and as ELRPC032 for a statement."
status: stable
---
# ADR-0210: The pipeline carries the handler's own result

- Status: Accepted (implemented 2026-12-14)
- Date: 2026-12-13
- Amends: [ADR-0170](0170-declared-errors-are-the-cases-of-the-result.md) (decision 3, and the rejected alternative
  "The union as the pipeline currency")
- Related: [ADR-0146](0146-pipeline-stages-and-slots.md) (the stages this is about),
  [ADR-0103](0103-one-permission-decision-and-members-visible-by-permission.md) (the visibility stage, which is rewritten),
  [ADR-0023](0023-canonical-json-serialization.md) (the stored result's envelope),
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (which assemblies run a generator),
  [spec 0038](../../specs/0038-declared-errors-as-a-union.md) (FR-006 and FR-007 change)

## Context

[ADR-0170](0170-declared-errors-are-the-cases-of-the-result.md) made a handler's own errors the cases of its result,
`Result<T, TError1, …>`, and kept the pipeline on `Result<T>`. The generator wraps such a handler in
`ErrorUnionHandler`, which turns a declared error into an `AppError` whose `Data` is the error, and registers the
handler's own result as an `ErrorUnionCaller`, which turns that `AppError` back into the case for a caller in process.
Both conversions are generated per handler. The reason given was that every decorator would otherwise have to be
generic over the union and every transport would read seven shapes.

Three observations say the first half of that reason does not hold.

- **The stages are generic already.** Every decorator is written over `TResponse`. The ones that refuse a request are
  constrained on `IResultFailureFactory<TResponse>`; the others read a response through `ResultInspection`. A stage
  asks three things of a result: whether it succeeded, the failure as an `AppError`, and a failure made from an
  `AppError`. `Result<T, TError…>` answers only the first, and that alone is why the conversions exist.
- **The conversion costs what it was meant to save.** Measured on the .NET 11 SDK with runtime async: a declared error
  that reaches a caller in process through both conversions costs 43 ns and 48 B; the same result passed through a
  stage unchanged costs 4 ns and nothing. Reading a struct result through a generic constraint never boxes; the
  interface test of `ResultInspection` boxes only in code the JIT has not optimised yet.
- **The way back is a reconstruction.** `ErrorUnionCaller` recognises a case by the type of `AppError.Data` and the
  code. A stage that rebuilds the error loses the case for the caller, and so does a replay: the idempotency store's
  envelope is written with the framework's JSON context, which does not know a module's error types. Storing a
  failure whose data is a declared error throws `NotSupportedException` today, for a command with
  `[Idempotent(StoreFailures = Definitive)]`.

A spike built the pipeline over the union for all six arities. The test project compiles, and of the 6,403 tests that
ran one fails: the generator test that asserts the wrapper's text. A handler with a declared error compiles unchanged
with a transaction, idempotency, caching, auditing, resilience, a feature gate and an exclusive key. The visibility
stage does not, because `VisibilityDecorator` names `Result<TValue>`. The tests against PostgreSQL did not run in the
spike (the container runtime was out of locks), so the SQL writes of
[ADR-0173](0173-unique-constraints-are-declared-errors.md) are not yet verified against this change.

A caller reads such a result with a `switch`, and what the compiler says about a missing case depends on the form.
In a `switch` expression it is the warning CS8509, which is an error only where the project turns warnings into
errors. In a `switch` statement it is nothing. A handler that gains a declared error therefore changes no build of a
caller that reads it with a statement, and only warns one that reads it with an expression.

## Decision

**The pipeline of a handler with declared errors carries the handler's own result. `Result<T>` is what the transports
read, through one adapter outside the pipeline.**

1. **Every stage is built over `Result<T, TError…>`.** The generator emits the pipeline of such a handler with the
   handler's result as `TResponse`, and registers it as `IHandler<TRequest, Result<T, TError…>>`. A caller in process
   resolves the pipeline itself and gets the struct the handler returned, or the failure a stage created.
   `ErrorUnionCaller` and the two generated conversions (`__ToResult`, `__FromResult`) are removed.
2. **The result has the members a stage asks for.** Each arity implements `IResultError` (`Error`) and
   `IResultFailureFactory<TSelf>` (`Failure(AppError)`), as `Result<T>` does. A new interface,
   `IValueResult<TSelf, TValue>`, holds the success value and `Success(TValue)`; `Result<T>` and every arity implement
   it. The stages that rebuild a response (visibility, and the generated cache and idempotency payload policies) are
   written against it, so `VisibilityDecorator` no longer names `Result<TValue>`.
3. **A result describes a declared error when asked.** `Error` of a result that holds a declared error is an
   `AppError` with the case's code, kind and message and the case as `Data`, built at that moment. Nothing is built
   for a result that only passes through, and each read builds a new `AppError`, so a stage that needs it more than
   once keeps it. The getter of each arity only hands the result's fields to one shared method, so that it is inlined
   into generic code that reads it through `IResultError` and the result is not boxed for the call.
4. **A declared error states its code and kind as members of its type.** `Elarion.Abstractions` holds
   `IDeclaredError<TSelf>`: the static abstract `Code` and `Kind`, and the instance property `Message`. The error
   type parameters of every `Result<T, TError…>` are constrained to it, so the result reads `TError1.Code` and
   `TError1.Kind` directly: no reflection and no code generated per handler. A type that is not a declared error is
   no longer accepted as a case by the compiler; `ELRPC017` stays, as the message that says what to do.
5. **A generator writes those members from `[DeclaredError]`.** The attribute stays the one declaration, and the
   schema is still derived from it. For each type marked with it, the new generator `Elarion.Abstractions.Generators`
   writes a partial declaration that implements the interface: `Code` and `Kind` from the attribute's arguments, as
   explicit implementations so a property of the error with one of those names is untouched, and `Message` from the
   attribute's `Message` or the kind's sentence, unless the type has a public `string Message` property, which then
   is the implementation. The type, and each type that contains it, is `partial`; one that is not is the error
   `ELRPC031`. `ELRPC020` (an invalid code, the kind `DecisionRequired`) is reported there as well, where the error is
   declared. A declared error that is a class is `sealed`; one that is not is the error `ELRPC033`. A result finds
   the case of an error by the type it is given as, so a derived error handed over as its base would be the base's
   case, under the base's code, and no `switch` would reach the arm of the derived one. The generator does nothing
   else.
6. **The contracts package bundles that generator, and only it does.** `Elarion.Abstractions` carries it in
   `analyzers/dotnet/cs`, the way `Elarion` carries `Elarion.Generators`, so a contract assembly, which references
   only the contracts, gets it. An assembly that references `Elarion` gets it from the same package, once. The rule for
   an assembly that declares an error is the rule for one that declares a handler: it references `Elarion` or
   `Elarion.Abstractions` directly. So that the rule does not rest on how NuGet treats analyzers today (see below),
   `Elarion` declares its dependency on `Elarion.Abstractions` without excluding analyzers
   (`PrivateAssets="contentfiles;build"` on the project reference, `exclude="Build"` in the package).

   *Measured* with packages of the same shape on the .NET 11 SDK (a contracts package that bundles a generator, a
   core package that depends on it, a package above the core): the generator ran, once, in an assembly that
   references only the contracts package, only the core package, both, and only the package above the core. It ran
   whether or not the dependency excluded analyzers: NuGet hands every analyzer in the restore graph to the compiler
   and applies the exclusion to none of them, which is its long-standing behaviour
   ([NuGet/Home#6279](https://github.com/NuGet/Home/issues/6279)). The implementation repeats the measurement on the
   packed `Elarion.Abstractions` and `Elarion` (`ResultCasesPackageTests`); the generator and the build file of
   decision 10 also reached a project that references only a project that references `Elarion`. The same holds for
   the generators `Elarion` and `Elarion.Sql` bundle: a module built with the packages referenced directly, through
   `Elarion.AspNetCore` and `Elarion.Sql.PostgreSql` only, and through a project reference only got the same
   generated files, and an executable that references only that project got the bootstrapper. The published pages
   that said analyzer assets are not transitive were corrected with this change.
7. **An `AppError` that is what a case describes is the case.** `Failure(AppError)` of a result with declared errors,
   and its conversion from `AppError`, store the case when the error is exactly what decision 3 builds for it: its
   `Data` is one of the result's error types, and its code, kind and message are that error's. Any other error is
   stored as the `AppError` it is. So a handler that forwards another handler's failure gets the case it declares,
   and so does a replay (decision 9), while an error that a decorator changed (another message, another kind) keeps
   the change. Turning that one back into the case would describe it anew, and undo the decorator on the wire as
   well, because the adapter of decision 8 reads `Error` again. No framework stage depends on this: the visibility
   stage rebuilds only an error whose data is the success value, which a declared error never is.
8. **The transports keep `Result<T>`.** `IHandler<TRequest, Result<T>>` of such a handler is `ErrorUnionHandler` around
   the pipeline, outside every stage: the value, or `Failure(result.Error)`. It is generic, since the result describes
   itself. A transport must build the `AppError` to answer anyway, so this is where it is built.
9. **A stored failure keeps its case.** The generated idempotency payload policy writes the data of a stored error with
   the JSON metadata of its own type from the canonical options, and a replay reads a declared error's data back as
   the case before it creates the failure. Storing such a failure no longer throws, and a replay answers what the
   first call answered. Both steps are `StoredErrors` in `Elarion.Abstractions`, beside the stored result's envelope,
   so the generated policy calls them and holds no serialization code of its own. A stored failure that the error's
   type no longer describes is replayed as the `AppError` that was stored, by decision 7 when the attribute's kind or
   message changed since, and by `StoredErrors` when the payload no longer reads as the type: a replay that threw
   there would fail every retry of the request until the stored result expires. Its code, kind, message and data on
   the wire are those of the first answer either way.

10. **A `switch` that misses a case fails the build, in both forms.**
    - *The expression.* The build file `Elarion` ships to every assembly that has the package in its graph
      (`buildTransitive/Elarion.targets`) adds CS8509 to `WarningsAsErrors`. This is the compiler's diagnostic, so it
      holds for every `switch` expression of the assembly, over an enumeration as much as over a result. An
      application that wants the warning back adds CS8509 to `WarningsNotAsErrors`; there is no Elarion property for
      it.
    - *The statement.* A new analyzer in `Elarion.Generators` reports the error `ELRPC032` for a `switch` statement
      over a `Result<T, TError…>` that leaves a case unhandled: the value, each declared error, and `AppError`. A
      section handles a case when one of its labels has no `when` clause and a pattern every value of that case
      matches. Taking the case apart counts when each pattern on a member always matches (`NotFound(var id)`,
      `NotFound { Id: var id }`); a pattern that tests a member (`NotFound { Id: 1 }`) handles only some values. Two
      sections that test a member and cover the case between them are therefore reported, and the statement gets a
      section that names the case.
    - *The catch-all.* A catch-all is a `default` section or a pattern that names no case of the result (`_`, `var`,
      `{ }`, `object`, `not …`). It handles the remaining cases unless its section or arm can only leave by throwing.
      That one treats the remaining cases as unreachable, which is not a decision about a case, and it would hide
      every case added later. The rule is the same in both forms: `ELRPC032` is reported for a `switch` expression
      too, when a catch-all arm throws and the arms before it leave a case out, because the compiler stops checking
      behind a catch-all. A section or an arm that throws for a case it names (`case OrderClosed: throw …`) handles
      that case. A statement whose sections all return needs something for the compiler after it (CS0161): a
      `throw` after the `switch`, not in a catch-all.

    A union result that another Elarion package declares joins the rule in the ADR that adds it.

    *Measured* on the .NET 11 SDK with a build file imported where a package's is: a `switch` expression that misses
    a case of a union, and one that misses a value of an enumeration, are errors; with CS8509 in the project's
    `WarningsNotAsErrors` both are warnings again; a `switch` statement that misses a case of a union reports nothing
    in either build. `ISwitchExpressionOperation.IsExhaustive` is `false` for a `switch` expression over a union
    that names every case, so an analyzer cannot ask the compiler for its own verdict.

11. **Naming a handler under a result it does not answer is an error.** A handler is registered under the result it
    returns, so a handler that gains a declared error changes the type a caller resolves. A caller that still
    injects `IHandler<TRequest, Result<T, TError1>>` compiles, and its `switch` is exhaustive over that older result,
    so neither the compiler nor `ELRPC032` reports anything, and resolving the handler fails at run time. A second
    analyzer reports `ELRPC034` where code names `IHandler<TRequest, X>` and the request's handler answers another
    result, when one of the two declares errors. The handler's own result and `Result<T>` are the two names that
    exist. The handler of a request is the class the request is nested in, in whichever assembly, or else the one
    class of the same compilation that implements `IHandler<TRequest, …>` for a request declared there. A request
    with several handlers (an event with its consumers) is not checked, and neither is a request declared apart from
    its handler when the caller is in another assembly: there a result reaches the caller through a contract
    interface, whose return type the caller's `switch` is compiled against.

These choices are revisable before 1.0. The implementation repeats the measurements of decisions 6 and 10 with the
real packages, as a test that packs them and builds a fixture application.

## Rejected alternatives

- **Keeping the conversion inside the pipeline** (ADR-0170, decision 3). It was chosen to keep the stages off the
  union, and they do not need to know it: the three members are enough. It costs an allocation and two generated
  methods per handler, and a way back that a stage or a replay can break.
- **Reading `[DeclaredError]` by reflection, once per error type**, which is what the spike does. It needs no
  generator and no `partial`, but it makes reflection the default path of every failed result, needs a trimming
  annotation on the error type parameters to read `Message`, and leaves a case without a declaration to an analyzer.
- **Writing the interface by hand where no generator runs.** The members would stand beside the attribute the schema
  is derived from, and nothing can check that the two agree: a static property is not a constant in metadata.
- **Bundling the generator in `Elarion` as well as in `Elarion.Abstractions`.** An assembly that references both
  directly would run it twice and get every member twice.
- **A description registered by generated code** (the handler's registration fills a static per error type). A
  result read before the host is composed, as in a unit test of a handler, would have no description, and the answer
  would depend on what was registered first.
- **Passing a generated description to each stage.** Every stage that reads an error would take it, and so would every
  decorator an application writes for a slot.
- **Transports generic over the result.** Each endpoint emitter would become generic over the result and its value for
  no gain: the `AppError` is built at the transport in either design.
- **Storing each declared error in a field of its own type**, so a struct error is not boxed. The result grows by a
  field per error (72 bytes with six), and a declared error is a record that is serialized at the transport. The
  24 B it would save are not the cost that matters on that path.
- **Leaving exhaustiveness to each application's warning settings.** The result's promise, that a new declared error
  is seen by every caller, would hold only in applications that turn warnings into errors.
- **A project template that sets it.** The only template creates a packaged module, and a template reaches a project
  on the day it is created; an application that exists gets nothing, and one that was created drifts.
- **Setting `TreatWarningsAsErrors` from the package.** It would turn every warning of every analyzer the application
  uses into an error. One diagnostic with one reason is what the package can answer for.
- **An Elarion diagnostic for the expression as well**, leaving CS8509 alone. The compiler knows when several arms
  that test a member cover a case together, and an analyzer cannot ask it: the operation's `IsExhaustive` is `false`
  for an exhaustive `switch` over a union (decision 10, *Measured*). A rule of our own would refuse expressions the
  compiler accepts, and report a missing case twice where warnings are errors. `ELRPC032` reads an expression only
  behind a catch-all arm that throws, which is where the compiler says nothing.
- **`ELRPC032` for every union**, not only for Elarion's results. The compiler has no rule for the statement form,
  and a rule of ours about a type we do not own would be a style rule on the application's code.
- **A catch-all that always counts**, as `_` does for the compiler. A statement whose sections all return gets a
  `default` that throws from whoever wants it to compile, and that section would then hide every case added later.
- **The rule for `default` only**, which is what this ADR first said. `case var _: throw …;` and `_ => throw …` in an
  expression did the same and were accepted, so the rule could be avoided by spelling the catch-all differently.
- **Taking an `AppError` back as the case by its code alone**, which is what this ADR first said. An error whose
  message or kind a decorator changed became the case again and was described anew, so the change was lost for a
  caller in process and on the wire.
- **No way back from an `AppError` to the case**, with the replay creating the case through the union's own member.
  A handler that forwards another handler's failure would then hand its caller an `AppError` for an error it
  declares, and a stage has no member but `Failure(AppError)` to create a failure from.
- **The request's marker naming the handler's result**, so that inferred dispatch resolves it. The marker states the
  success value, which a contract may publish; the declared errors are the handler's, and naming them on the request
  would make every new error a change of the request type.
- **Declared errors that may be inherited from.** The case of a value would depend on the type of the expression
  it was passed as, not on what it is.

## Consequences

- Handlers and their callers do not change. A caller in process no longer goes through two conversions, and what it
  switches over is the value the handler returned.
- A decorator written over `TResponse` sees the result with declared errors and reads it as before, through
  `ResultInspection` or its constraints. A decorator has two type parameters, so it cannot name `Result<T>` as its
  response; what it can do is test the response in its body (`response is Result<Order>`), and that test is false
  for a handler with declared errors, without a diagnostic. `HandlerMetadata.ResponseType` stays `Result<T>`, the
  response the transports and the schema see, while the decorator's `TResponse` is the handler's own result.
- A stage that reads `Error` of a declared error twice builds two `AppError` values. The audit stage reads it once
  per failure. The idempotency stage reads it twice for a failure it stores, once to decide and once to write, on a
  path that ends in a write to the store.
- A failure costs a transport one `AppError` at the adapter, and one more in each stage that reads the error. A
  handler that built the `AppError` itself paid for one. What this ADR saves is the conversion for a caller in
  process, which now allocates nothing.
- `IDeclaredError<TSelf>` is implemented in contract assemblies that are compiled before the application is. A
  member added to it without a default implementation breaks each of them when its type is loaded.
- A caller that resolves a handler directly is told at build time when the handler's errors change (`ELRPC034`), as
  a caller that goes through a contract interface is told by its `switch`.
- `Result<T, TError…>` gains public members (`Error`, `Success`, `Failure`) and three interfaces; the union's own
  members stay on `IUnionMembers`.
- Every declared error type becomes `partial`, and `sealed` when it is a class, which is a breaking and mechanical
  change, and gains an interface.
  Its JSON shape does not change: the explicit implementations are not properties of the type.
- A contract assembly runs one generator, for its declared errors only. It still has no manifest and no
  registration, and the host still reads its ports from its attributes. The published pages that say a contract
  assembly runs no generator, and the packages reference, change with the implementation.
- The generator runs in every assembly whose restore graph holds `Elarion.Abstractions`, not only where an error
  is declared. It looks for one attribute and writes nothing where it finds none.
- `Elarion.Abstractions` stays free of run-time dependencies; what it gains is a build-time asset. Inside this
  repository, a project that declares an error references the new generator project as an analyzer, as the samples
  reference `Elarion.Generators` today, and a generator test that compiles a declared error runs it.
- An application with a `switch` expression that is not exhaustive, over any type, no longer builds after the
  upgrade, and one with a `switch` statement over a result that misses a case does not either. Both are named in
  `CHANGELOG.md` with the way out (`WarningsNotAsErrors` for CS8509, the severity of `ELRPC032` in an
  `.editorconfig` or a `.globalconfig`), and the diagnostics reference gains `ELRPC032`, `ELRPC033` and `ELRPC034`.
- A contract assembly that references only `Elarion.Abstractions` gets neither: that package ships no build file and
  not this analyzer. Such an assembly declares results and does not read them.
- Spec 0038 changes with the implementation: FR-006 (the handler's own result is the pipeline, not a view of it) and
  FR-007 (the stages see the handler's result; the transports see `Result<T>`). The published pages on results and
  errors say how a stage and a caller see a declared error.
- `ErrorContractGeneratorTests` asserts the removed wrapper and changes with it. The implementation adds tests for the
  visibility stage over a result with declared errors, for a stored and replayed declared error, and runs the SQL
  writes of ADR-0173 against PostgreSQL.
