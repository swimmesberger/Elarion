---
description: 'C# coding standards for the framework code'
applyTo: '**/*.cs'
---

# C# coding standards

The rules for every `.cs` file in this repository. This file is their source; `AGENTS.md` points here, and
`.claude/rules/csharp.md` scopes it for Claude Code. Mechanical formatting is in `.editorconfig`.

### Style

- Use the latest C# the target framework supports: runtime packages build for `net11.0` only (ADR-0136), so source
  is C# 15 (unions, `closed`, collection-expression arguments, extension indexers, labeled `break`/`continue`).
  Generator projects build for `netstandard2.0` and keep to what their own language version allows.
- Make classes `sealed` unless they intentionally support inheritance; document the extensibility contract.
- Use immutable records for DTOs, options, and data containers. Prefer nominal property-based records with
  `required` and `init` properties (nullable `init` for optional values); reserve positional records for tiny
  internal helpers and tests.
- Use read-only collection types (`IReadOnlyList<T>`, `ImmutableArray<T>`, and similar) for immutable public
  surfaces. Use concise primary constructors for DI services.
- Mint general identifiers with `Guid.CreateVersion7()`, not `Guid.NewGuid()`. Its important benefit for
  persisted values is index locality plus a debuggable timestamp; use it for never-persisted identifiers too
  for consistency. Never use v7 where guessability matters: it leaks creation time and has 74 random bits.
  Capability-style codes, tokens, and sharing values use v4 or a real CSPRNG token, and an id is never the
  only authorization gate.

## Naming

- Use PascalCase for types, methods, and public members; `_camelCase` for private instance fields; camelCase
  for locals and parameters; PascalCase for constants/static readonly members. Interfaces begin with `I` and
  type parameters with `T`.
- A host-facing registration extension lives in the namespace of the type it extends, not in its feature's
  namespace (ADR-0189): extensions of `IServiceCollection` (and of builders it returns, such as
  `AuthenticationBuilder` and `IGrpcServerBuilder`) in `Microsoft.Extensions.DependencyInjection`; of
  `IHostApplicationBuilder` and `IElarionBuilder` in `Microsoft.Extensions.Hosting`; of `IApplicationBuilder`,
  `WebApplication`, `IEndpointRouteBuilder` and `IEndpointConventionBuilder` in `Microsoft.AspNetCore.Builder`.
  The extension class gets a file of its own, starts with the `// ReSharper disable once CheckNamespace` comment,
  and its name does not repeat a Microsoft class in that namespace (prefix it with `Elarion`). Types stay in their
  feature namespace, and so does an extension class that also extends a type that is not host-facing.
  `RegistrationNamespaceTests` holds the rule.
- A type keeps its namespace when it moves to another package (ADR-0305), so a file's namespace may name a package that is gone.

## Formatting

- `.editorconfig` is the source of truth. Use file-scoped namespaces, single-line usings, and opening braces
  on the same line.
- Prefer early returns to deep nesting. Use pattern matching, switch expressions, and `nameof` when they
  clarify intent; leave the final `return` on its own line.

## Comments and public API docs

- Public APIs need XML documentation; include `<example>`/`<code>` for non-obvious APIs. Comments explain
  intent, constraints, or non-obvious trade-offs, never restate code. Document *why* for a non-obvious
  compatibility, source-generation, AOT, or performance pattern.

## Nullable reference types

- Non-nullable is the default. Validate nullability at entry points, use `is null`/`is not null`, and trust
  the type system instead of adding redundant null checks.

## Async and background work

- Do not fire-and-forget unobserved work. Thread `CancellationToken` through async flows; use
  `CancellationToken.None` only with a documented reason. Long-lived work belongs to a host-managed
  `IHostedService`, scheduler, explicit queue, or loop, not a hidden helper. Handle expected
  `OperationCanceledException` deliberately and do not log it as an error.
- Hot-path async methods return `ValueTask`/`ValueTask<T>`; keep `PoolingAsyncValueTaskMethodBuilder` where a method
  suspends on I/O. The build compiles with runtime async, where the compiler ignores the builder; a build
  with `ElarionRuntimeAsync=false` uses compiler state machines, where it keeps suspension allocation-free (ADR-0092).
- In generic code, inspect a response with `ResultInspection.IsSuccess`/`IsFailure`/`TryGetError`, never an inline
  `response is IResultLike { … }` pattern: inside a runtime-async method body the inline pattern boxes a struct
  `Result<T>` on every call.
- Do not carry state on the execution flow. Pass it as a parameter, keep it in a field of an object the code holds
  or in a scoped service, or let the registration the code resolves say it. An `AsyncLocal`, a `ThreadLocal` or a
  `[ThreadStatic]` field needs a decision record that says why none of those works and what was tried (`AGENTS.md`,
  ADR-0247); in review, a new one without that record is a finding.

## Telemetry

- Follow OpenTelemetry semantic conventions when they exist. Duration histograms record floating-point
  **seconds** (`s`), never milliseconds, and use semconv bucket boundaries through
  `InstrumentAdvice<double>`; SDK default buckets are millisecond-scaled and unsuitable for seconds-valued
  histograms. `Record*` helpers take `TimeSpan` so this unit decision lives in one place per meter.
- Reuse semconv names such as `rpc.server.call.duration`; namespace custom names and attributes with
  `elarion.*`. Metric tags stay bounded (type, operation, outcome), never payloads, keys, or user identity.
  Put high-cardinality identity on spans only. Explicitly unit-suffixed span tags such as `*_ms` are
  self-describing and exempt from the seconds rule.
