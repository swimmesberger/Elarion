---
type: Research note
title: "RPC over HTTP with one URL per operation: what the established protocols and APIs do"
description: "How gRPC, Connect, Twirp, tRPC, Smithy RPC v2, Google AIP-136, Slack, Dropbox and Telegram shape URLs, methods, errors, safe calls and batching, the status of the HTTP QUERY method and its .NET support, and what MCP requires of its transport; input for decision 13 of the next-generation concept."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T20:10:00Z }
status: draft
sources:
  - https://github.com/grpc/grpc/blob/master/doc/PROTOCOL-HTTP2.md
  - https://github.com/grpc/grpc/blob/master/doc/statuscodes.md
  - https://github.com/grpc/grpc/blob/master/doc/http-grpc-status-mapping.md
  - https://connectrpc.com/docs/protocol
  - https://connectrpc.com/docs/go/get-requests-and-caching
  - https://connectrpc.com/docs/web/get-requests-and-caching
  - https://github.com/connectrpc/connect-go/blob/main/connecthttp/option.go
  - https://github.com/twitchtv/twirp/blob/main/docs/spec_v7.md
  - https://github.com/trpc/trpc/blob/main/www/v11/docs/rpc.md
  - https://github.com/trpc/trpc/blob/main/www/v11/docs/client/links/httpBatchLink.md
  - https://github.com/trpc/trpc/blob/main/www/v11/docs/openapi.md
  - https://smithy.io/2.0/additional-specs/protocols/smithy-rpc-v2-cbor.html
  - https://github.com/aip-dev/google.aip.dev/blob/master/aip/general/0136.md
  - https://docs.slack.dev/apis/web-api/
  - https://docs.slack.dev/apis/web-api/rate-limits/
  - https://docs.slack.dev/tools/node-slack-sdk/web-api/
  - https://docs.dropboxapi.com/dropbox-api/docs/technical-reference/request-response-formats
  - https://docs.dropboxapi.com/dropbox-api/api-reference/user-endpoints/files/list-folder
  - https://docs.dropboxapi.com/dropbox-api/api-reference/overview
  - https://core.telegram.org/bots/api
  - https://www.rfc-editor.org/rfc/rfc10008.txt
  - https://datatracker.ietf.org/doc/draft-ietf-httpbis-safe-method-w-body/
  - https://www.rfc-editor.org/rfc/rfc9457.txt
  - https://github.com/dotnet/aspnetcore/blob/main/src/Http/Http.Abstractions/src/HttpMethods.cs
  - https://github.com/dotnet/aspnetcore/blob/main/src/Http/Routing/src/Builder/EndpointRouteBuilderExtensions.cs
  - https://github.com/dotnet/aspnetcore/issues/61089
  - https://github.com/dotnet/aspnetcore/issues/68331
  - https://github.com/dotnet/aspnetcore/issues/67825
  - https://github.com/dotnet/runtime/blob/main/src/libraries/System.Net.Http/src/System/Net/Http/HttpMethod.cs
  - https://github.com/dotnet/runtime/blob/main/src/libraries/System.Net.Http/ref/System.Net.Http.cs
  - https://github.com/dotnet/runtime/issues/114489
  - https://github.com/dotnet/runtime/issues/113522
  - https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.http.httpmethods.query
  - https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpmethod.query
  - https://www.jsonrpc.org/specification
  - https://github.com/OAI/OpenAPI-Specification/blob/main/versions/3.1.1.md
  - https://github.com/OAI/OpenAPI-Specification/blob/main/versions/3.2.0.md
  - https://spec.open-rpc.org/
  - https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http
  - https://modelcontextprotocol.io/specification/2026-07-28/basic/transports
  - https://modelcontextprotocol.io/specification/2026-07-28/basic
  - https://modelcontextprotocol.io/specification/2026-07-28/changelog
  - https://modelcontextprotocol.io/specification/2025-06-18/changelog
  - https://modelcontextprotocol.io/specification/2025-03-26/changelog
---
# RPC over HTTP with one URL per operation

Scope: Elarion's handlers are operations (`invoices.create`), and today the first-class wire is JSON-RPC 2.0 on one
URL (`POST /rpc`, operation name in the body). Decision 13 of [Next generation](../next-gen.md) proposes
`POST /rpc/{operation}` as the default wire of the generated client; when this note was commissioned it kept
`POST /rpc` for batches, connections and MCP, which the decision has since dropped. This note collects what established specifications and APIs do for the same shape. It is input for that
decision and makes no recommendation.

Method: primary sources only (the specification, the RFC, first-party documentation or first-party source), all
read on 2026-12-05. Each claim carries the key of its source; the keys resolve to the URLs at the bottom. Quotes
omit a source's bracketed cross-references. Where a primary source could not be reached or does not say
something, the note says so; section 8 lists those gaps.

## 1. URL shape and HTTP method per operation

| System | URL template (example) | Method | Operation name is in | Request encoding |
|---|---|---|---|---|
| gRPC over HTTP/2 [grpc] | `/{Service-Name}/{method}` (`/google.pubsub.v2.PublisherService/CreateTopic`) | `POST` only | path | `application/grpc[+proto\|+json]`; each message prefixed by a 1-byte compressed flag and a 4-byte length |
| Connect, unary [connect] | `/[Routing-Prefix/]{package.Service}/{Method}` (`/connectrpc.greet.v1.GreetService/Greet`), case-sensitive | `POST`; `GET` for side-effect-free methods (section 2) | path | `application/proto` or `application/json`, the bare message as the body; streaming uses `application/connect+proto\|+json` with framing |
| Twirp v7 [twirp] | `Base-URL [Prefix] "/" [Package "."] Service "/" Method` (`/twirp/example.echoer.Echo/Hello`); the prefix is "usually `/twirp`", may be empty | `POST` only | path | `application/protobuf` or `application/json` |
| tRPC v11 [trpc] | `{base}/{router.procedure}` (`/api/trpc/post.byId`); the separator `.` can be configured to `~`, `_` or `-` | `GET` for a query, `POST` for a mutation | path | query: `?input=<URL-encoded JSON>`; mutation: JSON body (also `multipart/form-data`, `application/octet-stream`) |
| Smithy RPC v2 CBOR [smithy] | `{prefix?}/service/{serviceName}/operation/{operationName}` (`v1/service/FooService/operation/BarOperation`) | `POST` only ("MUST") | path, plus the required header `Smithy-Protocol: rpc-v2-cbor` | `application/cbor`; no body and no `Content-Type` for an operation without input |
| Google AIP-136 custom method [aip136] | resource path, `:`, custom verb in camelCase (`/v1/{name=publishers/*/books/*}:archive`, `/v1/{project=projects/*}:translateText`) | "**must** be `GET` or `POST`" | path, after the colon | per the `google.api.http` annotation; `body` "**should** be `"*"`" |
| Slack Web API [slack] | `https://slack.com/api/METHOD_FAMILY.method` (`/api/chat.postMessage`) | `GET` or `POST` | path | query string, `application/x-www-form-urlencoded`, or JSON ("most write methods") |
| Dropbox API v2 [dropbox] [dropbox-lf] | `https://api.dropboxapi.com/2/files/list_folder` | `POST` ("in general"); content-download endpoints also accept `GET` | path | JSON body on RPC endpoints; on content endpoints the arguments move to the `Dropbox-API-Arg` header (or the `arg` URL parameter) because the body is the file |
| Telegram Bot API [telegram] | `https://api.telegram.org/bot<token>/METHOD_NAME` | `GET` and `POST`, for every method | path (method names are case-insensitive) | query string, `application/x-www-form-urlencoded`, `application/json`, `multipart/form-data` |

Notes on the table:

- Every system puts the operation name in the URL path. None of them puts it in the body, which is what JSON-RPC 2.0
  does [jsonrpc].
- Three shapes of path occur: `/{service}/{method}` from a protobuf service definition (gRPC, Connect, Twirp),
  one segment with a dotted or underscored name (`chat.postMessage`, `post.byId`, `files/list_folder`,
  `METHOD_NAME`), and Smithy's labelled segments. Slack describes its own API as "a collection of HTTP RPC-style
  methods" and adds "it's not a REST API" [slack].
- Twirp states its reason for the method: it "always uses HTTP POST method to send requests, because it closely
  matches the semantics of RPC methods" [twirp].
- tRPC documents one operational hazard of dots in a path: "Some firewalls block URLs with a `.` in them", which is
  why its separator is configurable; the server keeps accepting the dotted form [trpc].
- Smithy routes on "the last four segments of the URL" only, so a prefix never changes the operation, and it tells
  implementations to ignore HTTP binding traits for this protocol [smithy].
- AIP-136 is the one entry that sits inside a resource-oriented design: a custom method "**must** operate on a
  resource if the API can be modeled as such", and only stateless methods carry both verb and noun after the colon
  (`:translateText`) [aip136].

## 2. Side-effect-free calls and HTTP caching

### Connect: `GET` for methods declared free of side effects

- Eligibility comes from the service definition: "A request is considered to have no side effects if the
  associated RPC is annotated as such", with `option idempotency_level = NO_SIDE_EFFECTS;` [connect].
- The request is `GET {path}?{query}` with these parameters, in the order the specification asks clients to send
  them "to maximize hit rates on shared caches" [connect]:

  | Parameter | Rule |
  |---|---|
  | `connect=v1` | clients "should send" it; servers and proxies "may reject traffic without this parameter" with 400 |
  | `base64=1` | optional; the message is then URL-safe base64 (RFC 4648 §5); required when the payload is binary |
  | `compression=<coding>` | optional; the message is compressed before encoding |
  | `encoding=<codec>` | required; `json`, `proto` or a custom codec |
  | `message=<payload>` | required; the request message, percent-encoded or base64 |

  Servers "must accept query parameters in any order and allow unknown query parameters".
- The specification asks for deterministic message encoding on `GET`, because distinct encodings of one message
  "could lead to sub-optimal cache behavior" [connect].
- Size: the protocol sets no numeric limit. Servers "may respond with an error if the query parameter is too long
  to fit in a header or results in a path or URL that is too long" [connect].
- Fallback to `POST` is a client-library feature, not a protocol rule. connect-go's `WithHTTPGetMaxURLSize(bytes,
  fallback)` sends a `POST` when the URL would exceed the limit and `fallback` is true, and otherwise fails with
  `resource_exhausted`; its comment names 4096 bytes as a limit that "works with most common proxies and CDNs".
  Without the option a client "may send a URL of any size" [connect-go].
- `GET` is opt-in on the client (`WithHTTPGet()` in Go, `useHttpGet: true` in the web transport); "all other
  requests will continue to use POST" [connect-get-web] [connect-go].
- `GET` does not make a response cacheable by itself: "a handler should also set the appropriate headers", such as
  `Cache-Control`. The Go documentation also shows conditional requests with `ETag` and `If-None-Match`, answered
  with `304 Not Modified` [connect-get-go].
- gRPC has no equivalent: the method is fixed to `POST` [grpc], and connect-go's comment says "the gRPC and
  gRPC-Web protocols are POST-only" [connect-go].

### tRPC: `GET` for every query

- Queries are `GET` with the "input JSON-stringified in query param":
  `myQuery?input=${encodeURIComponent(JSON.stringify(input))}`; mutations are `POST` with the input as the body
  [trpc].
- Method override exists in one direction and needs both sides: the server sets `allowMethodOverride: true`, the
  client sets `methodOverride: 'POST'`, and then "all queries and mutations will be sent to the tRPC Server as POST
  requests" [trpc].
- URL length is handled on the client: `maxURLLength` on the batch link (the documentation suggests 2083) limits
  how many calls share one URL, with `methodOverride: 'POST'` named as the alternative [trpc-batch].

### AIP-136, Slack, Dropbox

- AIP-136: "`GET` **must** be used for methods retrieving data or resource state", and since 2026-06-09 "`POST`
  **may** be used for data retrieval methods if the request payload could exceed URL size limitations". The stated
  rationale for two verbs is "a clear distinction for which methods do not mutate data, and which ones do" [aip136].
- Slack and Telegram accept `GET` for any method, with the arguments in the query string; neither page ties the
  verb to side effects or mentions caching [slack] [telegram].
- Dropbox supports `GET` with `ETag`-based caching (`If-None-Match`) and range requests on content-download
  endpoints only; RPC endpoints are `POST` [dropbox].

### The HTTP QUERY method: RFC 10008

Status. The draft `draft-ietf-httpbis-safe-method-w-body` ended at revision 14 and was published in **June 2026 as
RFC 10008, "The HTTP QUERY Method"**, Standards Track (Proposed Standard), authors J. Reschke, J. M. Snell and
M. Bishop [rfc10008] [query-draft]. It is no longer a draft.

Semantics, from the RFC [rfc10008]:

| Property | What RFC 10008 says |
|---|---|
| Safe | yes: "the client does not request or expect any change to the state of the target resource" (§2); registered as safe (§5.1) |
| Idempotent | yes: requests "can be retried or repeated when needed, for instance, after a connection failure" (§2) |
| Body | expected; "the content of the request and its media type define the query". Servers "MUST fail the request if the Content-Type request field is missing or is inconsistent with the request content" (§2) |
| Cacheable | yes: "The response to a QUERY method is cacheable". "The cache key for a QUERY request MUST incorporate the request content and related metadata" (§2.7) |
| Cache cost | "inherently more complex than caching responses to GET, as complete reading of the request's content is needed in order to determine the cache key" (§2.7) |
| Bridge to `GET` | a response may carry `Location` (a URI that repeats the query with `GET`) or `Content-Location` (a URI for this result) (§2.3, §2.4) |
| Discovery | the `Accept-Query` response header lists the media types a resource accepts for `QUERY` (§3) |
| Suggested statuses | 400 without a media type, 415 for an unsupported one, 422 when the query itself cannot be processed (§2.1) |
| Browsers | "A QUERY request from user agents implementing CORS will require a 'preflight' request, as QUERY does not belong to the set of CORS-safelisted methods" (§4) |

The RFC's own comparison (Table 1): `POST` is "potentially" unsafe and non-idempotent and its response is
cacheable "only for future GET or HEAD requests"; `GET` content has "no defined semantics"; `QUERY` is safe,
idempotent, cacheable and takes content.

### QUERY in .NET and ASP.NET Core

Confirmed from source and the API reference:

- `System.Net.Http.HttpMethod.Query` exists on `release/10.0`, `release/11.0` and `main` of dotnet/runtime, and not
  on `release/9.0` [runtime-httpmethod]. It was approved as "minimal QUERY verb support", milestone 10.0.0
  [runtime-114489], and has a page on learn.microsoft.com [learn-httpmethod].
- `Microsoft.AspNetCore.Http.HttpMethods.Query` (the string `"QUERY"`) and `HttpMethods.IsQuery(string)` exist on
  `release/10.0`, `release/11.0` and `main` of dotnet/aspnetcore, and not on `release/9.0` [aspnet-httpmethods]
  [learn-httpmethods]. They are the approved subset of the proposal in issue 61089 [aspnet-61089] [aspnet-68331].
- There is no `MapQuery` and no `[HttpQuery]`: `EndpointRouteBuilderExtensions` on `release/10.0`, `release/11.0`
  and `main` has `MapGet`, `MapPost`, `MapPut`, `MapDelete`, `MapPatch`, `MapMethods`, `MapGroup` and `MapFallback`
  only, and `HttpQueryAttribute.cs` does not exist on any of the three [aspnet-routing]. The two APIs are the open
  proposal "Add Map and Attribute for QUERY HTTP verb", opened 2026-08-10, labelled `api-ready-for-review`,
  milestone ".NET 12 Planning" [aspnet-68331].
- `MapMethods(pattern, IEnumerable<string> httpMethods, handler)` takes method names as strings [aspnet-routing],
  so it can be given `HttpMethods.Query`.
- `HttpClient.QueryAsync` (four overloads, the shape of `PostAsync`) is on `main` of dotnet/runtime only, closed as
  completed on 2026-11-19 with milestone 12.0.0; it is absent from `release/10.0` and `release/11.0`
  [runtime-ref] [runtime-113522]. On .NET 10 and 11 a client sends
  `new HttpRequestMessage(HttpMethod.Query, uri)` through `SendAsync` [runtime-114489].
- An issue closed as completed on 2026-07-16 reported that the CSRF protection middleware introduced in .NET 11
  preview 6 did not treat `QUERY` as a safe method [aspnet-67825].

Not confirmed: that Kestrel and the other ASP.NET Core servers accept `QUERY` on the wire (not tested, and no
primary statement was looked up), and how browsers, proxies or CDNs treat the method beyond the RFC's CORS remark.

## 3. Errors

| System | HTTP status on an application error | Body |
|---|---|---|
| gRPC [grpc] [grpc-codes] | always `:status 200`; the outcome is in trailers | `grpc-status` (number), `grpc-message`, optional `grpc-status-details-bin` |
| Connect, unary [connect] | non-200, "should match Error.code" per its table | `application/json`: `{"code": "...", "message": "...", "details": [{"type", "value", "debug"?}]}`; only `code` is required |
| Connect, streaming [connect] | "always have an HTTP status of 200 OK" | the error is in the final `EndStreamResponse` message |
| Twirp [twirp] | per its table | always JSON, whatever the request encoding: `{"code": "...", "msg": "...", "meta": {string: string}}` |
| tRPC [trpc] | from the error code ("we propagate HTTP status codes from the error thrown") | `{"error": {"json": {"message", "code": <JSON-RPC number>, "data": {"code": "<NAME>", "httpStatus", "path", "stack"}}}}` |
| Smithy RPC v2 CBOR [smithy] | the error shape's `httpError` trait, else 500 for a server error, else 400; success "MUST be 200" | the error shape in CBOR plus `__type` holding its absolute shape ID |
| Slack [slack] [slack-node] [slack-rate] | 200, or 429 with `Retry-After` when rate limited | `{"ok": false, "error": "<code>"}`; a success may carry `"warning"` |
| Dropbox [dropbox-lf] | 401, 403, 409 ("endpoint-specific error"), 429, 500 | JSON `{"error": <tagged union>, "error_summary": "...", "user_message"?}` |
| Telegram [telegram] | not stated on the page | `{"ok": false, "description": "...", "error_code": <int>}`; `error_code` contents are "subject to change" |

Code sets and their HTTP mapping. Connect and Twirp use the sixteen gRPC code names (gRPC's numeric codes 1–16,
with `OK` as 0 [grpc-codes]); Twirp adds `malformed` and `bad_route`. Connect: "Only the codes below are valid —
there are no user-defined codes" [connect].

| Code | Connect [connect] | Twirp [twirp] |
|---|---|---|
| `canceled` | 499 | 408 |
| `unknown` | 500 | 500 |
| `invalid_argument` | 400 | 400 |
| `malformed` | (none) | 400 |
| `deadline_exceeded` | 504 | 408 |
| `not_found` | 404 | 404 |
| `bad_route` | (none) | 404 |
| `already_exists` | 409 | 409 |
| `permission_denied` | 403 | 403 |
| `unauthenticated` | 401 | 401 |
| `resource_exhausted` | 429 | 429 |
| `failed_precondition` | 400 | 412 |
| `aborted` | 409 | 409 |
| `out_of_range` | 400 | 400 |
| `unimplemented` | 501 | 501 |
| `internal` | 500 | 500 |
| `unavailable` | 503 | 503 |
| `data_loss` (Twirp: `dataloss`) | 500 | 500 |

- The mapping is many-to-one, so the body's `code` is authoritative and the status is a projection of it. Connect
  makes that explicit in the other direction: a client infers a code from the HTTP status only "if Bare-Message is
  missing or malformed", with its own table (400 → `internal`, 401 → `unauthenticated`, 403 → `permission_denied`,
  404 → `unimplemented`, 429/502/503/504 → `unavailable`, others → `unknown`) [connect]. gRPC has the same table
  for responses without `grpc-status`, and forbids servers to use it to choose a status [grpc-http].
- gRPC explains the cost of its always-200 rule in its own specification: a non-gRPC content type should be
  answered with 415, to "prevent other HTTP/2 clients from interpreting a gRPC error response, which uses status
  200 (OK), as successful" [grpc].
- tRPC's code names are HTTP status names (`BAD_REQUEST` 400, `UNAUTHORIZED` 401, `FORBIDDEN` 403, `NOT_FOUND` 404,
  `METHOD_NOT_SUPPORTED` 405, `TIMEOUT` 408, `CONFLICT` 409, `PRECONDITION_FAILED` 412, `PAYLOAD_TOO_LARGE` 413,
  `UNSUPPORTED_MEDIA_TYPE` 415, `UNPROCESSABLE_CONTENT` 422, `PRECONDITION_REQUIRED` 428, `TOO_MANY_REQUESTS` 429,
  `CLIENT_CLOSED_REQUEST` 499, `INTERNAL_SERVER_ERROR` 500, `NOT_IMPLEMENTED` 501, `BAD_GATEWAY` 502,
  `SERVICE_UNAVAILABLE` 503, `GATEWAY_TIMEOUT` 504, plus `PARSE_ERROR` 400 and `PAYMENT_REQUIRED` 402). Each also
  has a JSON-RPC 2.0 number: the specification "tries to conform to JSON-RPC 2.0 where possible" and places its own
  codes in the implementation-defined range by "copying the last digits of HTTP 4XX errors" (`NOT_FOUND` is
  `-32004`) [trpc].
- Slack's HTTP status: the Web API overview only says every response has a top-level boolean `ok` [slack]. The
  sentence "The Web API only responds with 200 (yes, even for errors) or 429 (rate limiting)" is from Slack's
  first-party Node SDK documentation [slack-node]; 429 with `Retry-After` is on the rate-limit page [slack-rate].

RFC 9457, Problem Details for HTTP APIs (July 2023, Standards Track, obsoletes RFC 7807) [rfc9457]:

- It standardises a JSON object for "machine-readable details of errors in HTTP response content to avoid the need
  to define new error response formats for HTTP APIs", with the members `type` (a URI identifying the problem
  type), `status`, `title`, `detail` and `instance`, and extension members.
- Media type `application/problem+json`; an XML form uses `application/problem+xml`.
- The `status` member "is only advisory", and "generators MUST use the same status code in the actual HTTP
  response" (§3.1.2). The format therefore presupposes that errors map to HTTP status.
- None of the RPC protocols above uses it: Connect, Twirp, tRPC, Smithy, Slack and Dropbox each define their own
  error object. Elarion's `[HttpEndpoint]` transport answers failures with problem details today
  ([HTTP endpoints](../capabilities/transports/http-endpoints.mdx)).

## 4. Batching

- JSON-RPC 2.0, §6: "To send several Request objects at the same time, the Client MAY send an Array filled with
  Request objects." The server "should respond with an Array containing the corresponding Response objects", "MAY
  process a batch rpc call as a set of concurrent tasks, processing them in any order", and the responses "MAY be
  returned in any order within the Array"; the client matches them by `id`. A batch of notifications only returns
  nothing [jsonrpc].
- tRPC keeps batching with one URL per operation by joining names in the path: `httpBatchLink` "batches an array
  of individual tRPC operations into a single HTTP request", and "queries and mutations are batched separately".
  The request is `/api/trpc/postById,relatedPosts?batch=1&input=<URL-encoded {"0": ..., "1": ...}>`; the response
  is an array with one entry per call; "if the response has different statuses, we send back `207 Multi-Status`".
  The server can cap a batch with `maxBatchSize` (400 above it) and the client with `maxItems` [trpc]
  [trpc-batch].
- gRPC, Connect, Twirp and Smithy RPC v2 CBOR define no batch request: the word does not occur in the gRPC HTTP/2
  specification, the Connect protocol page, the Twirp v7 specification or the Smithy protocol page [grpc]
  [connect] [twirp] [smithy]. Slack, Dropbox and Telegram have no generic batch envelope either; Dropbox models
  bulk work as operations of their own ("Delete Batch", "Get Account Batch" in its endpoint list)
  [dropbox-ref].
- No first-party statement that HTTP/2 multiplexing makes batching unnecessary was found in the gRPC, Connect,
  Twirp or tRPC sources read. This is a common claim elsewhere; this note does not rest on it.

## 5. Description for tooling

- OpenAPI 3.1 can describe `POST /prefix/{operation}` endpoints as one path per operation. The Paths Object "holds
  the relative paths to the individual endpoints and their operations"; a Path Item "describes the operations
  available on a single path" and has one Operation Object per HTTP method (`get`, `put`, `post`, `delete`,
  `options`, `head`, `patch`, `trace`); each Operation may carry an `operationId`, a "unique string used to
  identify the operation" [oas31]. Because an operation is addressed by path and method, a single `POST /rpc`
  endpoint is one Operation Object, whatever the number of methods behind it; that is a consequence of the
  structure, not a sentence of the specification.
- OpenAPI 3.2.0 adds a `query` field to the Path Item ("a definition of a QUERY operation", still citing the draft)
  and `additionalOperations` for other methods [oas32]. OpenAPI 3.1 has neither.
- tRPC ships a first-party generator, marked alpha, that "generates an OpenAPI 3.1 specification from your tRPC
  router" [trpc-openapi]: an existing case of a one-URL-per-procedure RPC wire described with OpenAPI.
- OpenRPC is the counterpart for JSON-RPC: it "defines a standard, programming language-agnostic interface
  description for JSON-RPC 2.0 APIs", with an optional discovery method that "MUST be named `rpc.discover`"
  [openrpc].
- gRPC, Connect and Twirp take the contract from a protobuf service definition: the path grammar of gRPC and
  Connect is `?({proto package name} ".") {service name} "/" {method name}`, and Twirp developers "first define
  their APIs using proto files, then use Twirp tools to generate the client and the server libraries" [grpc]
  [connect] [twirp]. Smithy's contract is the Smithy model [smithy].
- Elarion's contract for the generated client is the schema (`rpc-schema.json`); an OpenAPI document is a separate
  artefact of the OpenAPI package ([OpenAPI](../capabilities/transports/openapi.mdx)).

## 6. What MCP requires of its transport

The latest revision found is **2026-07-28** (the documentation's `latest` resolves to it). Earlier revisions:
2024-11-05, 2025-03-26, 2025-06-18, 2025-11-25.

- Messages are JSON-RPC 2.0: "All messages between MCP clients and servers **MUST** follow the JSON-RPC 2.0
  specification" [mcp-basic]; custom transports "**MUST** preserve the JSON-RPC message format" [mcp-transports].
- Streamable HTTP uses one URL: "The server **MUST** provide a single HTTP endpoint path (hereafter referred to as
  the **MCP endpoint**) that supports POST", for example `https://example.com/mcp`. "Every JSON-RPC message sent
  from the client **MUST** be a new HTTP POST request to the MCP endpoint", and "the body of the HTTP POST **MUST**
  be a single JSON-RPC request or notification". The answer is `application/json` or a `text/event-stream` scoped
  to that request [mcp-http].
- Batching: added in 2025-03-26 ("Added support for JSON-RPC batching") and removed in 2025-06-18 ("Remove support
  for JSON-RPC batching") [mcp-0326] [mcp-0618]. It has not returned; the 2026-07-28 rule of a single message per
  `POST` excludes it [mcp-http].
- 2026-07-28 mirrors the operation name into HTTP headers "so that intermediaries (load balancers, gateways,
  observability tooling) can route and inspect requests without parsing the body": `Mcp-Method` on all requests,
  `Mcp-Name` on `tools/call`, `resources/read` and `prompts/get`, both "**REQUIRED** for compliance", beside
  `MCP-Protocol-Version`. A server must reject a mismatch between header and body with `400` and the JSON-RPC error
  `-32020` (`HeaderMismatch`) [mcp-http] [mcp-changelog].
- The same revision maps some errors to HTTP status while keeping the JSON-RPC error body: `404 Not Found` with
  code `-32601` for an unimplemented method, `400` for an unsupported protocol version, `202 Accepted` without a
  body for an accepted notification [mcp-http].
- The same revision removes the `initialize` handshake, protocol-level sessions and the `Mcp-Session-Id` header,
  the `GET` stream endpoint, and SSE resumability; long-lived notifications arrive on the response stream of a
  `subscriptions/listen` request [mcp-changelog].

Consequence for the bound the question asks about: a transport that serves MCP must accept JSON-RPC 2.0 request
objects, one per `POST`, on a single path, and answer with JSON-RPC responses. JSON-RPC batching is not required
by MCP since 2025-06-18. Elarion's MCP transport is an adapter of its own over the handler dispatcher and does not
need the public JSON-RPC endpoint ([MCP](../capabilities/transports/mcp.mdx)).

## 7. What the precedents agree on, and where they differ

- **The operation name is in the URL path** in all nine systems of section 1. JSON-RPC 2.0 and MCP are the ones
  that keep it in the body, and MCP 2026-07-28 now requires it in a header as well, giving routing and inspection
  by intermediaries as the reason.
- **`POST` is the one method every system accepts.** gRPC, Twirp and Smithy allow nothing else. Where a second
  method exists it is `GET`.
- **`GET` is tied to declared absence of side effects in the schema-driven systems**: `idempotency_level =
  NO_SIDE_EFFECTS` in Connect, the query/mutation distinction in tRPC, "retrieving data" in AIP-136. Slack and
  Telegram accept `GET` for anything.
- **`GET` input is the whole request as one encoded query parameter**, not one parameter per field: `message=` with
  `encoding=` in Connect, `input=` in tRPC. Both then deal with URL length on the client (a size limit with a
  `POST` fallback in connect-go; `maxURLLength` or a `POST` override in tRPC), and AIP-136 allows `POST` for large
  reads for the same reason.
- **`GET` alone caches nothing**: Connect states that handlers must set `Cache-Control` or `ETag` themselves, and
  asks for deterministic encoding and a fixed parameter order to make shared caches hit.
- **`QUERY` is now a standard (RFC 10008, June 2026)**: safe, idempotent, cacheable, with a body. None of the nine
  systems mentions it in the sources read. .NET has the method constants since .NET 10, no `MapQuery` or
  `[HttpQuery]` yet, and `HttpClient.QueryAsync` only on `main`; OpenAPI describes it from 3.2.
- **Errors split into two camps.** HTTP status derived from a closed code set, with the code repeated in a JSON
  body: Connect (unary), Twirp, tRPC, Smithy, Dropbox. Always 200 with the outcome elsewhere: gRPC (trailers),
  Connect streaming (final message), Slack (`ok: false`). In the first camp the mapping is many-to-one and the body
  code is authoritative.
- **Each protocol defines its own error object**; none uses RFC 9457, which is built on the status-mapped model.
- **Batching is the exception, not the rule.** Only JSON-RPC 2.0 and tRPC define it; tRPC shows it is compatible
  with one URL per operation (comma-joined names, `207` for mixed outcomes). MCP added JSON-RPC batching and
  removed it one revision later.
- **A one-URL-per-operation wire is describable by OpenAPI** as one path item per operation, which a single
  endpoint is not; the protobuf-based systems use their IDL instead, and OpenRPC covers the JSON-RPC single
  endpoint.

## 8. What could not be verified from a primary source

- **Dropbox.** The classic page `https://www.dropbox.com/developers/documentation/http/documentation` renders with
  JavaScript only and now redirects to `docs.dropboxapi.com`; the note uses the pages there. They show the status
  codes per endpoint (401, 403, 409, 429, 500 on `list_folder`); a general error table, including 400, was not
  found on the pages read.
- **Slack.** No page of the Web API reference read states the HTTP status of an error response; the statement used
  is from the first-party Node SDK documentation.
- **Telegram.** The Bot API page does not state which HTTP status accompanies `ok: false`.
- **QUERY on the wire in ASP.NET Core.** Source and API reference confirm the constants and the missing `MapQuery`;
  that the servers accept and route the method was not tested.
- **QUERY outside .NET.** Support in browsers, proxies and CDNs was not investigated; the only statement used is
  the RFC's own remark on CORS preflight.
- **Batching and HTTP/2.** No first-party source read says that multiplexing replaces batching.
- **Datatracker history.** The publication status rests on the RFC text and the datatracker document page; the
  event history (IESG approval dates) was not read.
- **gRPC-Web and the Connect streaming grammar** were not examined beyond the statements quoted.

## Sources

All accessed 2026-12-05.

[grpc]: https://github.com/grpc/grpc/blob/master/doc/PROTOCOL-HTTP2.md
[grpc-codes]: https://github.com/grpc/grpc/blob/master/doc/statuscodes.md
[grpc-http]: https://github.com/grpc/grpc/blob/master/doc/http-grpc-status-mapping.md
[connect]: https://connectrpc.com/docs/protocol
[connect-get-go]: https://connectrpc.com/docs/go/get-requests-and-caching
[connect-get-web]: https://connectrpc.com/docs/web/get-requests-and-caching
[connect-go]: https://github.com/connectrpc/connect-go/blob/main/connecthttp/option.go
[twirp]: https://github.com/twitchtv/twirp/blob/main/docs/spec_v7.md
[trpc]: https://github.com/trpc/trpc/blob/main/www/v11/docs/rpc.md
[trpc-batch]: https://github.com/trpc/trpc/blob/main/www/v11/docs/client/links/httpBatchLink.md
[trpc-openapi]: https://github.com/trpc/trpc/blob/main/www/v11/docs/openapi.md
[smithy]: https://smithy.io/2.0/additional-specs/protocols/smithy-rpc-v2-cbor.html
[aip136]: https://github.com/aip-dev/google.aip.dev/blob/master/aip/general/0136.md
[slack]: https://docs.slack.dev/apis/web-api/
[slack-rate]: https://docs.slack.dev/apis/web-api/rate-limits/
[slack-node]: https://docs.slack.dev/tools/node-slack-sdk/web-api/
[dropbox]: https://docs.dropboxapi.com/dropbox-api/docs/technical-reference/request-response-formats
[dropbox-lf]: https://docs.dropboxapi.com/dropbox-api/api-reference/user-endpoints/files/list-folder
[dropbox-ref]: https://docs.dropboxapi.com/dropbox-api/api-reference/overview
[telegram]: https://core.telegram.org/bots/api
[rfc10008]: https://www.rfc-editor.org/rfc/rfc10008.txt
[query-draft]: https://datatracker.ietf.org/doc/draft-ietf-httpbis-safe-method-w-body/
[rfc9457]: https://www.rfc-editor.org/rfc/rfc9457.txt
[aspnet-httpmethods]: https://github.com/dotnet/aspnetcore/blob/main/src/Http/Http.Abstractions/src/HttpMethods.cs
[aspnet-routing]: https://github.com/dotnet/aspnetcore/blob/main/src/Http/Routing/src/Builder/EndpointRouteBuilderExtensions.cs
[aspnet-61089]: https://github.com/dotnet/aspnetcore/issues/61089
[aspnet-68331]: https://github.com/dotnet/aspnetcore/issues/68331
[aspnet-67825]: https://github.com/dotnet/aspnetcore/issues/67825
[runtime-httpmethod]: https://github.com/dotnet/runtime/blob/main/src/libraries/System.Net.Http/src/System/Net/Http/HttpMethod.cs
[runtime-ref]: https://github.com/dotnet/runtime/blob/main/src/libraries/System.Net.Http/ref/System.Net.Http.cs
[runtime-114489]: https://github.com/dotnet/runtime/issues/114489
[runtime-113522]: https://github.com/dotnet/runtime/issues/113522
[learn-httpmethods]: https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.http.httpmethods.query
[learn-httpmethod]: https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpmethod.query
[jsonrpc]: https://www.jsonrpc.org/specification
[oas31]: https://github.com/OAI/OpenAPI-Specification/blob/main/versions/3.1.1.md
[oas32]: https://github.com/OAI/OpenAPI-Specification/blob/main/versions/3.2.0.md
[openrpc]: https://spec.open-rpc.org/
[mcp-http]: https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http
[mcp-transports]: https://modelcontextprotocol.io/specification/2026-07-28/basic/transports
[mcp-basic]: https://modelcontextprotocol.io/specification/2026-07-28/basic
[mcp-changelog]: https://modelcontextprotocol.io/specification/2026-07-28/changelog
[mcp-0618]: https://modelcontextprotocol.io/specification/2025-06-18/changelog
[mcp-0326]: https://modelcontextprotocol.io/specification/2025-03-26/changelog
