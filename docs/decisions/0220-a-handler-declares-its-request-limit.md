---
type: Architecture Decision Record
title: "ADR-0220: A handler declares its request limit"
description: "[RequestLimits(MaxBytes = …)] in Elarion.Abstractions states the largest request body a handler takes; the generators project it to endpoint metadata, the binder counts the body and answers 413 with request.too_large before the handler runs, and the server's own limit is raised when it is lower but never lowered."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T11:00:00Z }
status: draft
---
# ADR-0220: A handler declares its request limit

- Status: Proposed
- Date: 2026-12-16
- Related: [ADR-0072](0072-per-endpoint-customization-and-created-envelope.md) (the `CustomizeEndpoint` hook, which
  needs an ASP.NET reference), [ADR-0105](0105-uploaded-files-are-handler-parameters.md) and
  [ADR-0106](0106-upload-policies-choose-the-staging-limits.md) (the limits of uploaded files),
  [ADR-0085](0085-handler-declarations-are-projected-not-copied.md),
  [ADR-0040](0040-host-declared-module-endpoints.md), [spec 0066](../../specs/0066-request-limit-on-the-handler.md)

## Context

How large a request a handler takes is a fact about the use case: an import takes 50 MB, a rename takes a kilobyte. A
module assembly without a web reference had no way to state it. ADR-0072's hook is a method over
`IEndpointConventionBuilder`; ADR-0106's policies are for files staged before the call. A consuming application
therefore kept a host hook that looked endpoints up by name.

ASP.NET's own means, `IRequestSizeLimitMetadata`, sets the server's limit for the request. A server that hits its limit
stops reading and may reset the connection, so the client can see a broken connection instead of an answer, an
in-memory test server does not enforce it, and the failure is an exception without problem details.

## Decision

1. **`[RequestLimits(MaxBytes = …)]` on the handler class**, in `Elarion.Abstractions`, beside `[UploadLimits]` and in
   its vocabulary. It is a transport-neutral statement: the largest request body in bytes.
2. **The transports that read a request body enforce it.** The generators write it to the endpoint as
   `ElarionRequestLimitMetadata` (`LimitElarionRequestBody(n)`), for an `[HttpEndpoint]` with a body and for the
   operation wire. The binder reads it from the endpoint, refuses a declared length over it, and counts a body without
   one. MCP and connections read messages with limits of their own and do not apply it; a handler only they serve gets
   a warning.
3. **The server's limit is raised when lower and never lowered**, as ADR-0106 does it, and the multipart limit likewise.
   A size limit the host put on that endpoint or its group is not raised, so a host can be stricter than the handler.
4. **One answer**: `413`, problem details, `request.too_large`, `RequestTooLargeData.MaxBytes`. The code is in the
   handler's error contract, with the kind validation, since the kinds have no size. The server's own limit answers the
   same way, on every endpoint the binder serves. The admission check comes first, as for every binding failure.
5. **The client is told**: `maxRequestBytes` in the schema and in the generated method and endpoint info. The client
   does not measure before it sends.

## Consequences

- A web-free module owns its limits, and the host hook that added them can go.
- A module can raise the server's default for its endpoint. That is the purpose; an operator who wants a ceiling sets
  it on the endpoint, or in the proxy in front, which has a limit of its own either way.
- The body is read before the handler's authorization runs, so a high limit lets an unauthenticated caller send that
  much. A host with large limits should also require authentication on its endpoints (`RequireAuthorization()`), which
  ASP.NET checks before the body.
- A form counts with its multipart envelope, so a file of exactly the limit is refused. The limit is on the request,
  not on the file.
- A form that middleware reads before the endpoint runs is limited by the server only.
- A body over the server's limit on an endpoint without a declaration now answers problem details instead of an
  unhandled `BadHttpRequestException`.

## Alternatives considered

- **`MaxRequestBytes` on `[HttpEndpoint]`.** Shorter for one transport, but an operation has the same need, and the
  limit would be declared twice on a handler with both.
- **Emit ASP.NET's `RequestSizeLimitAttribute`.** No code of our own, and the faults in the context: reset
  connections, no body in the answer, nothing on a test server.
- **`[MaxLength]` and friends on the request.** They bound members after the whole body was read and deserialized.
- **A pipeline decorator.** The pipeline gets a deserialized request; its size is gone.
- **A policy named by the handler, with the number in the host.** The number belongs to the use case; the host can
  still be stricter.
- **Check admission before reading any body.** It would close the third consequence for every endpoint at the price of
  evaluating authorization twice on every call; the host convention does it once.
