---
type: Specification
title: "Spec 0063: a request body limit declared on the handler"
description: "A handler declares the largest request body it takes with [RequestLimits(MaxBytes = …)], without referencing ASP.NET; the generated HTTP mapping and the operation wire answer 413 with a stable code and the limit before the handler runs, raise the server's lower default, and the schema carries the limit to the client."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T11:00:00Z }
status: draft
---
# Spec 0063: a request body limit declared on the handler

## Intent

The published page [HTTP endpoints](../docs/capabilities/transports/http-endpoints.mdx) is the baseline: a handler in an
assembly without any web reference could not say how large a request it takes. `CustomizeEndpoint` needs an ASP.NET
reference, so a consuming application found its endpoints by name in a `[ModuleEndpoints]` hook of the host and added
`RequestSizeLimitAttribute` there, away from the handler and broken by a rename. A body over the limit was an
exception with no problem details. After this change the handler declares the limit and every transport that reads a
request body enforces it with the same answer.

## User scenarios

### An import declares its limit (P1)

- Given a handler with `[HttpEndpoint]` and `[RequestLimits(MaxBytes = 100)]`, when a larger body is sent, with or
  without a declared length, then the answer is `413` problem details with the code `request.too_large` and
  `data.maxBytes` `100`, and the handler did not run.
- Given the same on an operation, when it is called on the operation wire, then the answer is the same.
- Given a declared limit above the server's default and above the default for multipart forms, when a file between the
  two is sent, then the handler receives it.

### The limit is not a hint to strangers (P2)

- Given a handler the caller may not call, when a body over the limit is sent, then the answer is `401` or `403`.

## Requirements

- **FR-001**: `[RequestLimits(MaxBytes = …)]` on a handler MUST make its `[HttpEndpoint]` and the operation wire answer
  a larger request body with `413`, problem details, the code `request.too_large` and the limit as
  `RequestTooLargeData`, before the handler pipeline runs. The body counts as it arrives, a form with its files and
  envelope included.
- **FR-002**: The declared limit MUST apply above a lower default of the server or of multipart forms, unless the host
  put a size limit of its own on the endpoint. It MUST NOT lower the server's limit, so the client receives the answer.
- **FR-003**: A caller the handler's admission check refuses MUST get that answer instead.
- **FR-004**: A body over the server's own limit MUST have the same `413` answer, with or without a declaration.
- **FR-005**: The endpoint MUST carry the limit as metadata, and the OpenAPI document MUST list `413` for it. An
  endpoint without a declaration MUST NOT change.
- **FR-006**: The error contract MUST contain `request.too_large`, and the schema MUST contain `maxRequestBytes`, for a
  handler that declares a limit, and the generated client's method and endpoint info MUST carry it.
- **FR-007**: A declaration without a positive `MaxBytes` MUST be an error (`ELHTTP010`), and one that no transport of
  the handler enforces a warning (`ELHTTP011`).

## Success criteria

- **SC-001**: A module assembly without an ASP.NET reference states its endpoints' limits, and the host names none.

## Out of scope

- A default for a module or an assembly.
- MCP and connections: they carry messages under limits of their own.
- Files uploaded before the call: [upload limits and policies](../docs/decisions/0106-upload-policies-choose-the-staging-limits.md).
- A check in the generated client before it sends.

## Decisions

- [ADR-0215](../docs/decisions/0215-a-handler-declares-its-request-limit.md): a handler declares its request limit.
