---
type: Architecture Decision Record
title: "ADR-0210: The pipeline carries the handler's own result"
description: "The pipeline of a handler with declared errors is built over its Result<T, TError…>, not over Result<T>: the result has the members a stage asks for, describes a declared error as an AppError when a stage or a transport asks, and takes an AppError that carries a case back as the case; a declared error states its code and kind through IDeclaredError<TSelf>, written for a partial type by a generator the contracts package bundles; the transports keep Result<T> through one adapter outside the pipeline, the generated conversions and ErrorUnionCaller go, and a stored failure keeps its case; a switch that misses a case fails the build, as the compiler's CS8509 for an expression and as ELRPC032 for a statement."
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
   for a result that only passes through. A stage reads `Error` once.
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
   declared. The generator does nothing else.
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
7. **An `AppError` that carries a case is the case.** `Failure(AppError)` of a result with declared errors, and its
   conversion from `AppError`, store the case when the error's `Data` is one of the result's error types under that
   type's code, and the `AppError` otherwise. A stage that copies an error (the visibility stage hides members of its data) therefore hands the caller
   the case, and a handler that forwards another handler's `AppError` gets the case it declares.
8. **The transports keep `Result<T>`.** `IHandler<TRequest, Result<T>>` of such a handler is `ErrorUnionHandler` around
   the pipeline, outside every stage: the value, or `Failure(result.Error)`. It is generic, since the result describes
   itself. A transport must build the `AppError` to answer anyway, so this is where it is built.
9. **A stored failure keeps its case.** The generated idempotency payload policy writes the data of a stored error with
   the JSON metadata of its own type from the canonical options, and a replay reads a declared error's data back as
   the case before it creates the failure. Storing such a failure no longer throws, and a replay answers what the
   first call answered. Both steps are `StoredErrors` in `Elarion.Abstractions`, beside the stored result's envelope,
   so the generated policy calls them and holds no serialization code of its own.

10. **A `switch` that misses a case fails the build, in both forms.**
    - *The expression.* The build file `Elarion` ships to every assembly that has the package in its graph
      (`buildTransitive/Elarion.targets`) adds CS8509 to `WarningsAsErrors`. This is the compiler's diagnostic, so it
      holds for every `switch` expression of the assembly, over an enumeration as much as over a result. An
      application that wants the warning back adds CS8509 to `WarningsNotAsErrors`; there is no Elarion property for
      it.
    - *The statement.* A new analyzer in `Elarion.Generators` reports the error `ELRPC032` for a `switch` statement
      over a `Result<T, TError…>` that leaves a case without a section: the value, each declared error, and
      `AppError`. A section handles a case when one of its labels has no `when` clause and a pattern every value of
      that case matches. A `default` section handles the remaining cases, as `_` does in an expression, unless it
      only throws: that section is what the compiler asks for when every other section returns (CS0161), not a
      decision about a case. A union result that another Elarion package declares joins the rule in the ADR that
      adds it.

    *Measured* on the .NET 11 SDK with a build file imported where a package's is: a `switch` expression that misses
    a case of a union, and one that misses a value of an enumeration, are errors; with CS8509 in the project's
    `WarningsNotAsErrors` both are warnings again; a `switch` statement that misses a case of a union reports nothing
    in either build.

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
- **An Elarion diagnostic for the expression as well**, leaving CS8509 alone. A missing case would be reported twice
  where warnings are errors, and the rule for an expression is the compiler's own, with the compiler's own way out.
- **`ELRPC032` for every union**, not only for Elarion's results. The compiler has no rule for the statement form,
  and a rule of ours about a type we do not own would be a style rule on the application's code.
- **A `default` section that always counts**, as `_` does. A statement whose sections all return needs a `default`
  that throws to compile, and that section would then hide every case added later.

## Consequences

- Handlers and their callers do not change. A caller in process no longer goes through two conversions, and what it
  switches over is the value the handler returned.
- A decorator written over `TResponse` sees the result with declared errors and reads it as before, through
  `ResultInspection` or its constraints. A decorator that names `Result<T>` instead of `TResponse` does not fit such a
  handler and fails to compile in the generated registration.
- A stage that reads `Error` of a declared error twice builds two `AppError` values. The stages that read it (the
  audit outcome, the idempotency owner) read it once.
- `Result<T, TError…>` gains public members (`Error`, `Success`, `Failure`) and three interfaces; the union's own
  members stay on `IUnionMembers`.
- Every declared error type becomes `partial`, which is a breaking and mechanical change, and gains an interface.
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
  `.editorconfig` or a `.globalconfig`), and the diagnostics reference gains `ELRPC032`.
- A contract assembly that references only `Elarion.Abstractions` gets neither: that package ships no build file and
  not this analyzer. Such an assembly declares results and does not read them.
- Spec 0038 changes with the implementation: FR-006 (the handler's own result is the pipeline, not a view of it) and
  FR-007 (the stages see the handler's result; the transports see `Result<T>`). The published pages on results and
  errors say how a stage and a caller see a declared error.
- `ErrorContractGeneratorTests` asserts the removed wrapper and changes with it. The implementation adds tests for the
  visibility stage over a result with declared errors, for a stored and replayed declared error, and runs the SQL
  writes of ADR-0173 against PostgreSQL.
