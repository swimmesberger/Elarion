---
type: Architecture Decision Record
title: "ADR-0218: [Handler] becomes [Operation]"
description: "The attribute that gives a handler an operation name and exposes it under that name is called [Operation], its transports OperationTransports, and the handler's lifetime moves to an attribute of its own, [HandlerScope]; the old names fail the build with the name of their replacement."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T16:00:00Z }
status: deprecated
superseded_by: 0245
---
# ADR-0218: `[Handler]` becomes `[Operation]`

> Superseded: the rename happens as this record proposed, with two differences. `[Operation]` becomes the only
> declaration that lets a caller reach a handler, also beside `[HttpEndpoint]`, and the old names are removed without
> obsolete types ([ADR-0245](0245-a-handler-is-code-an-operation-is-the-way-in.md)). Nothing described here was built.

- Status: Superseded by [ADR-0245](0245-a-handler-is-code-an-operation-is-the-way-in.md)
- Date: 2026-12-16
- Related: [ADR-0002](0002-cross-module-communication.md) (deferred this rename as a follow-up),
  [ADR-0066](0066-low-allocation-connection-dispatch.md) (put the lifetime on `[Handler]`; its placement changes here),
  [ADR-0161](0161-the-operation-wire.md) (the operation wire),
  [ADR-0141](0141-an-operation-requires-its-own-permission-by-default.md) (the operation permission),
  [ADR-0219](0219-the-first-party-client-covers-http-only-endpoints.md) (HTTP-only endpoints)

## Context

A class is a handler because it implements `IHandler<TRequest, TResponse>` or `IStreamHandler<TRequest, TItem>`. The
generator registers it, gives it its pipeline and offers it to in-process callers without any attribute. `[Handler]`
does something else: it gives the handler an operation name and exposes it under that name on the operation wire, MCP,
connections and to agents. Its own documentation says so: "exposes a handler class as a named operation".

The name misleads in three ways:

- **It suggests that a handler needs it.** A handler with `[HttpEndpoint]` and no `[Handler]` reads like a mistake,
  though it is the intended form for a file download or a webhook. ADR-0219 has to explain the case, and the first
  question its review raised was why a handler would lack the handler attribute.
- **It hides an exposure decision.** Someone who adds `[Handler]` to "make it a handler" publishes it on every
  transport, agents included, because `Transports` defaults to `All`.
- **It mixes two subjects.** `[Handler(Scope = ServiceScope.Singleton)]` is about the handler's lifetime. An HTTP-only
  or in-process handler that wants to be a singleton has to become an operation to say so.

Everything around the attribute already says "operation": the operation wire, `MapElarionOperations`, the operation
permission, the operation schema. Only the attribute that creates one does not.

ADR-0002 named `[Operation]` "a coherent but broad breaking change" and left it out of its scope. It has become broader
since, and gets more expensive with every application written.

## Decision

1. **`[Operation]` replaces `[Handler]`**, with the same optional name, the same inference of an omitted one, and the
   same `Transports`. `HandlerTransports` becomes `OperationTransports`; its members keep their names and values.

   ```csharp
   [Operation("invoices.create", Transports = OperationTransports.Rpc)]
   [HttpEndpoint("invoices")]
   public sealed class CreateInvoice : IHandler<CreateInvoice.Command, Result<InvoiceId>> { … }
   ```

   `[Operation]` and `[HttpEndpoint]` are then two independent ways to expose a handler, and a handler with neither is
   called in process only.
2. **`[HandlerScope(ServiceScope.Singleton)]` takes over `Scope`.** It works on every handler, exposed or not, under the
   checks that hold today (`ELSG011` to `ELSG013`). This changes ADR-0066, which kept the lifetime on `[Handler]` to
   mirror `[Service(Scope = …)]`: `[Service]` registers the class it stands on, `[Handler]` never did.
3. **`[McpHandler]` becomes `[McpTool]`.** It only names the tool an operation becomes on MCP, and has the same fault.
4. **Names that are about handlers stay**: `IHandler`, `IStreamHandler`, the handler pipeline, `[HandlerDecorator]`,
   `[HandlerTelemetry]`, `HandlerMetadata`. So do `HandlerDispatcher` and `HandlerRoute`, which generated code and
   transports use and an application rarely writes.
5. **The old names fail the build and name their replacement.** `HandlerAttribute`, `HandlerTransports` and
   `McpHandlerAttribute` stay for one release as types marked `[Obsolete(…, error: true)]`, the way the replaced hosting
   calls did (ADR-0152). The generators know only the new names.
6. **Nothing on a wire changes.** Operation names, inferred ones included, URLs, the exported schema, permissions, MCP
   tool names and the generated client stay as they are. A test compares the exported schema of a sample before and
   after.

It ships as one breaking change of its own, before 1.0, with the published pages, the samples, the project templates
and the `elarion` skill in the same change. Accepted ADRs keep the old name: they are history.

## Consequences

- The code says what is exposed. Adding the attribute reads as publishing an operation, and its absence beside
  `[HttpEndpoint]` no longer looks like an omission.
- A singleton handler no longer has to be an operation.
- **Every consuming application breaks at compile time**, at nearly every exposed handler. The fix is a textual
  replacement of `[Handler` and `HandlerTransports`, with one case to do by hand: an attribute that sets `Scope`
  becomes two, and one that was there only for its `Scope` goes away, which also withdraws an exposure nobody intended.
- A packaged module compiled against the old names has to be rebuilt against the release that renames them.
- It is the second rename: the attribute was `[RpcMethod]` until it served MCP too. That name was too narrow and
  `[Handler]` is too wide; "operation" is the term the framework settled on for the thing itself.
- Older articles, answers and language models will keep suggesting `[Handler]`. The error message covers that for one
  release.

## Rejected alternatives

- **Keep `[Handler]` and document it better.** The documentation already says what it does. The reader who is misled
  reads the code, not the page.
- **Make `[Handler]` mean what it says**, required on every handler, with exposure declared elsewhere. The interface
  already identifies a handler; a second marker is one more thing to forget.
- **Add `HandlerTransports.None`** and expect `[Handler]` everywhere. An attribute whose purpose is to expose would
  then be written to not expose.
- **`[Rpc]`, `[RpcOperation]`.** Too narrow: MCP, connections and agents use it too. It is the reason `[RpcMethod]` went.
- **`[Expose]`, `[Public]`.** They say that a handler is reachable but not as what, and `[HttpEndpoint]` exposes as well.
- **Merge `[HttpEndpoint]` into it**, as `[Operation(Http = "…")]`. A route has a verb, a template and a binding of its
  own, and an HTTP-only endpoint is by definition no operation.
- **Let both names work for a release.** Every generator and analyzer that finds operations would look for two
  attributes, on the hot path of incremental generation, and a class could carry both. The replacement is mechanical
  enough that a failing build with the new name in its message serves as well.
- **A code fix.** Search and replace does the same in one step; it can be added if the `Scope` case proves tedious.
- **Wait until 1.0.** The cost only grows, and after 1.0 the name stays.
