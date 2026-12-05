---
type: Architecture Decision Record
title: "ADR-0136: Runtime packages target the current .NET release only"
description: "Runtime packages build for net11.0 and no longer for net10.0: both releases end support on the same day, the net10.0 build was the one no test ran, and one target framework gives one behaviour and C# 15 in shared source."
status: stable
---
# ADR-0136: Runtime packages target the current .NET release only

- Status: Accepted
- Date: 2026-12-05
- Amends: [ADR-0092](0092-runtime-async-on-net11.md) (there is no `net10.0` build left to keep compiler state
  machines), [ADR-0027](0027-declarative-request-validation.md) (the validation resolver is emitted in one shape)
- Related: [ADR-0098](0098-streamed-files-for-http-only-endpoints.md) (it asks to be revisited when `net10.0` is
  dropped), [Next generation](../next-gen.md) (the branch this decision was taken for)

## Context

Runtime packages built for `net10.0`, the long-term-support release, and `net11.0`, the current release, so that an
application that could not move yet kept a supported line. Four facts changed what that buys.

- **Both releases end on the same day.** Standard-term support now lasts two years. .NET 10 and .NET 11 both end
  on 2028-11-14 ([.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core), read
  2026-12-05).
- **The `net10.0` build was the untested one.** CI compiled and packed both frameworks and ran the suite on
  `net11.0` only.
- **The two builds had diverged in behaviour, not only in compiler.** Validation carried Microsoft's walker for
  Microsoft.Extensions.Validation 11 and a second code path for 10 (ADR-0027); OpenAPI used Microsoft.OpenApi 2.x
  on one and 3.x on the other; async methods compiled to runtime async on one and to state machines on the other
  (ADR-0092); the Typst process was ended with its parent on .NET 11 only.
- **Shared source was limited to C# 14.** C# 15 (union types, closed hierarchies, collection-expression arguments)
  needs the .NET 11 SDK's default language version, and unions need types of the .NET 11 runtime.

## Decision

Runtime packages target `net11.0` and nothing else. `*.Generators` projects stay on `netstandard2.0`, which the
compiler requires.

- `ElarionTargetFrameworks` in `Directory.Build.props` holds the one value. The property stays plural, so the next
  release is added in one place.
- Packages on the .NET release train have one version each in `Directory.Packages.props`. The Microsoft.Extensions
  abstractions (dependency injection, logging, hosting, options, configuration) are part of the framework on
  `net11.0`, so no project references them as packages.
- The `#if NET11_0_OR_GREATER` branches are resolved to their .NET 11 side. `ValidationResolverGenerator` emits one
  shape, against Elarion's copy of the walker.
- The schema export tool ships one build, `tools/net11.0/`.
- Shared source may use C# 15.

Which release the packages target when .NET 12 arrives (the next long-term-support release), and whether they then
target one release or two, is decided then.

## Consequences

- An application on .NET 10 cannot take a version of Elarion after this change. It moves to .NET 11 first; it loses
  no support time by doing so.
- An organisation that allows long-term-support releases only cannot use Elarion until .NET 12.
- .NET 11 raised its minimum instruction sets on x86/x64 and on Windows Arm64
  ([What's new in the .NET 11 runtime](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/runtime));
  hardware below them cannot run an Elarion host. Linux Arm64 is unchanged.
- Every published build is the build the tests ran.
- `Elarion` core has no package reference left beyond `Elarion.Abstractions`.
- The OpenAPI document is OpenAPI 3.2 by default, ASP.NET Core 11's default.
- A contributor needs the .NET 11 SDK and no .NET 10 runtime.
- ADR-0092's opt-out (`ElarionRuntimeAsync=false`) and its benchmark comparison remain; its statements about the
  `net10.0` build describe a build that no longer exists. Whether `PoolingAsyncValueTaskMethodBuilder` is still
  worth keeping for the opted-out build alone is open.
- ADR-0098's request body that holds synchronous writes was kept for `net10.0`; revisiting it is now due.

## Rejected alternatives

- **Keep both target frameworks.** It keeps applications on .NET 10 and LTS-only organisations. Rejected: it buys
  no support time, it ships a build no test runs unless CI doubles its test job, and it keeps every difference
  listed above.
- **Keep both and run the tests on both.** It removes the untested build. Rejected: it doubles the longest CI job to
  keep a framework that ends on the same day as the other, and the behaviour still differs between the two.
- **Target `net10.0` only.** One behaviour on the long-term-support release. Rejected: it gives up runtime async,
  OpenAPI 3.2 with the `QUERY` method, the hardened child process and C# 15, which are what the framework's next
  changes build on.
