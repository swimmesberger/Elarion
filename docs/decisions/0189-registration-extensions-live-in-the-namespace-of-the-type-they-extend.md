---
type: Architecture Decision Record
title: "ADR-0189: Registration extensions live in the namespace of the type they extend"
description: "A host-facing registration extension of Elarion lives in the namespace of the type it extends (Microsoft.Extensions.DependencyInjection, Microsoft.Extensions.Hosting, Microsoft.AspNetCore.Builder) rather than in its feature's namespace, so a host calls it with the usings the SDK adds implicitly; types stay in their feature namespace."
status: stable
---
# ADR-0189: Registration extensions live in the namespace of the type they extend

- Status: Accepted
- Date: 2026-12-09
- Related: [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (the composition entry already lives
  in `Microsoft.Extensions.Hosting`)

## Context

Every Elarion package put its registration extensions in its own namespace: `AddElarionMigrations` in
`Elarion.Migrations`, `AddElarionTenantScoping` in `Elarion.MultiTenancy`, `AddElarionSettingsDataProtection` in
`Elarion.Settings.DataProtection`, `MapElarionStream` in `Elarion.AspNetCore.Streams`. A host's `Program.cs` needed a
`using` per package for calls that read like the ASP.NET Core ones beside them, and the compiler's answer to a missing
one is that `IServiceCollection` has no such method, which does not say which namespace to add. Moving an application
onto the composition entry showed four of them in one host. The composition entry itself (`builder.AddElarion(…)`,
`app.UseElarion()`, `app.MapElarion()`) already lived in the namespaces of the types it extends, so the two kinds of
call followed different rules.

The .NET ecosystem places these extensions in the namespace of the extended type: `AddDbContext`, `AddJwtBearer`,
`AddOpenTelemetry` are in `Microsoft.Extensions.DependencyInjection`; `UseAuthentication` and `MapGrpcService` are in
`Microsoft.AspNetCore.Builder`. The web and worker SDKs import those namespaces implicitly.

## Decision

A host-facing registration extension lives in the namespace of the type it extends:

| Extended type | Namespace |
| --- | --- |
| `IServiceCollection`, and builders it hands back (`AuthenticationBuilder`, `IGrpcServerBuilder`) | `Microsoft.Extensions.DependencyInjection` |
| `IHostApplicationBuilder`, `IElarionBuilder` | `Microsoft.Extensions.Hosting` |
| `IApplicationBuilder`, `WebApplication`, `IEndpointRouteBuilder`, `IEndpointConventionBuilder` | `Microsoft.AspNetCore.Builder` |

The extension class gets a file of its own, starting with `// ReSharper disable once CheckNamespace`. Its name does
not repeat a Microsoft class of the same namespace, which would make a static call ambiguous: those classes take an
`Elarion` prefix (`ElarionAuthorizationServiceCollectionExtensions`, `ElarionResilienceServiceCollectionExtensions`,
`ElarionSqliteServiceCollectionExtensions`), and the in-memory event bus's class, which shared its name with the
core's, became `InMemoryEventBusServiceCollectionExtensions`. A class that extended two kinds of host type was split
(MCP: `ElarionMcpServiceExtensions` and `ElarionMcpEndpointRouteBuilderExtensions`).

The rule is for extension methods only. Types (options, attributes such as `[SwitchableModules]`, stores, results)
stay in their feature namespace, and so does an extension class that also extends a type that is not host-facing
(the session's, which extends `HandlerDispatcher` too), or that is not a registration (`ElarionComposition`,
`ElarionHttpResults`). `RegistrationNamespaceTests` holds the rule over every Elarion assembly and checks that no two
extensions in one of those namespaces share a signature.

## Consequences

- A host calls Elarion's registrations with the SDK's implicit usings; a `using` is needed only for a type it names.
- Three namespaces held nothing but extensions and are gone: `Elarion.Substitution`, `Elarion.AspNetCore.Streams`
  and `Elarion.FeatureFlags.FeatureManagement`. A host with a `using` of one fails to build until the line is removed;
  a `using` of a namespace that still has types becomes unused and stays harmless.
- Code that names an extension class (a static call, a `cref`, generated code) names it in its new namespace. The
  generators emit the new names.
- A future registration has one place to go, which a reviewer can check without knowing the package.
- The tenant stores of the SQL tier (`AddElarionTenantStores`, `AddElarionPostgreSqlTenantStores`,
  `AddElarionSqliteTenantStores`) keep their namespace for now: the SQL tier's tenancy was being redesigned in
  parallel, and moving them belongs to that change. The test lists them as exempt.

## Rejected alternatives

- **One `Elarion` namespace for every extension.** A host would still need one `using`, and the compiler's error
  would not name it; the convention of the platform needs none.
- **Global usings shipped in the packages' `buildTransitive` props.** It hides the namespaces behind MSBuild, applies
  to every project that references a package transitively (including class libraries that never register anything),
  and does nothing for a project that turns implicit usings off.
- **Leave the namespaces and improve the error.** An analyzer that suggests the `using` helps only an IDE user and
  keeps the two rules for the entry and for the registrations.
