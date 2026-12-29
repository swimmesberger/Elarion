# @swimmesberger/elarion-client-generator

Generate TypeScript RPC method contracts, Zod params/result schemas, and a portable fetch-based client for Elarion's
operation wire from an Elarion `rpc-schema.json` export. The package keeps its historical name; the wire it speaks is
not JSON-RPC: each operation has its own URL, the request body is the params DTO, and the answer is the result DTO or a
problem details body.

```bash
npm install --save-dev @swimmesberger/elarion-client-generator
npx elarion-client-generator --schema rpc-schema.json --out src/generated
```

Add `--watch` for a tight dev loop — the generator regenerates whenever `rpc-schema.json` changes (and survives the
partial/invalid states a build tool leaves the file in mid-write). Pair it with a server that re-exports the schema on
save (e.g. `dotnet watch`) so an edit to a handler flows straight to the typed client:

```bash
npx elarion-client-generator --schema rpc-schema.json --out src/generated --watch
```

The generated files are:

| File             | Purpose                                                                                                                                           |
|------------------|---------------------------------------------------------------------------------------------------------------------------------------------------|
| `rpc-types.ts`   | `RpcMethods` interface mapping method names to params/result types.                                                                               |
| `rpc-schemas.ts` | `rpcParamsSchemas` and `rpcResultSchemas` Zod maps for runtime params/result validation, plus `rpcLimits` (with `rpcLimitsOf` for one member's), `rpcUploadLimits`, `rpcPresets`, `rpcSortKeys`, `rpcMaxSortLevels`, `rpcSortKeyFamilies` and `rpcConstants` when the schema declares them. |
| `rpc-client.ts`  | Browser/Node.js fetch client with typed calls (one request per operation), headers, `AbortSignal`, typed errors from problem details, and Zod-backed params/result validation. |

A schema with operations carried by their route alone (an `[HttpEndpoint]` operation off the operation wire: one with
`Transports = OperationTransports.None`, or one that answers a file) also gives `http-client.ts` (`--http-client <file>` renames it):

```ts
import { createHttpApi } from './generated/http-client'

const http = createHttpApi({ headers: { Authorization: `Bearer ${token}` } })
const file: File = await http.banking.exportStatements({ ids, format: 'Pdf' })
```

It validates params, throws the errors of the RPC client, and exports `httpLimits`, `httpEndpointInfo` and
`httpEndpointUrl`.

The generated schema and client files import `zod`, so consuming applications should install `zod` as a runtime
dependency. They import each other with `.js` specifiers, for a bundler and `tsc` under `NodeNext`; pass
`--import-extension ts` to name the `.ts` files instead, so plain Node (type stripping, `node --test`) loads them
without a build step. They type-check under `strict`, and also with `exactOptionalPropertyTypes` and
`noUncheckedIndexedAccess`.

## Generated API client

```ts
import { createRpcApi } from './generated/rpc-client'

const rpc = createRpcApi({
  headers: { Authorization: `Bearer ${token}` },
})

const abort = new AbortController()
const client = await rpc.clients.get({ id: clientId }, { signal: abort.signal })
```

The generated API mirrors dotted operation names as nested properties, so `clients.get` becomes
`rpc.clients.get(...)`. The file also exports the lower-level `createRpcClient(...)`, whose
`call(method, params, options)` sends one operation by name.

### The wire

Each call is one HTTP request to the operation's own URL: the base URL, then `/` and the operation name, dot included
(`POST /rpc/clients.create`). The base URL is the `url` option when given (a string, relative or absolute, or a `URL`;
a trailing `/` is ignored), else the `prefix` the schema was exported with (the path the host maps the operations
under, exported as `rpcPrefix`), else `/rpc`. Set `url` for a reverse proxy that adds a path, or for another origin.

- A command is sent with `POST`. A query (an operation the schema marks `readOnly`) is sent with `QUERY` (RFC 10008),
  at the same URL with the same body; `queryMethod: 'POST'` sends queries with `POST` instead, for a deployment where
  something between browser and host refuses the method.
- For five seconds after a command, a client event or a (re)connect of the events client, a query asks for a
  [current answer](https://elarion.wimmesberger.dev/docs/capabilities/caching#ask-for-a-current-answer): it is sent with `fetch`'s cache mode `no-cache`,
  and the browser adds `Cache-Control: max-age=0` without a preflight. All generated clients of a page share the
  moment. A `fetch` of your own passes the whole `init` on.
- The body is the params DTO as JSON (`{}` when there are none), with `Content-Type: application/json` and
  `Accept: application/json, application/problem+json`. An idempotent operation's key travels in the
  `Idempotency-Key` header.
- `200` carries the result DTO as the body; `204` (an operation without a value) reads as `{}`. Both pass through
  `transformResult` and result validation. A success body that is not JSON throws `RpcProtocolError`.
- Any other status is an error: a problem details body (RFC 9457) throws `RpcError`; any other body (a proxy's HTML
  page, an empty `502`) throws `RpcTransportError` with the status, the status text and the body.

There is no batch: send the calls you need, in parallel when they are independent.

A schema exported for one module (a top-level `module` member) holds that module's operations and vocabulary only; its
client is the generator run over it, and exports the module's name as `rpcModule`. It also writes `vocabulary.ts`
(rename it with `--vocabulary <file>`): the module's `Modules`, `Permissions`, `Flags` and `Roles` with their literal
unions (an axis the module names nothing on is `never`), and `ModuleVocabulary`, which a packaged UI module passes to
`createContributionKit<ModuleVocabulary>()` so its `when` clauses are checked against the module's capabilities.

The API client uses `globalThis.fetch` in browsers and modern Node.js. Pass `fetch` explicitly for tests, older Node.js
runtimes, server-function forwarding, or framework-specific transport wrappers:

```ts
const rpc = createRpcApi({
  url: process.env.API_INTERNAL_URL + '/rpc',
  fetch,
  headers: async ({ methods }) => ({
    'X-RPC-Operation': methods.join(','),
  }),
})
```

The `headers` function sees what a request is for: `methods` holds the one operation of a call, and is empty for an
upload to the blob endpoint.

Result validation is enabled by default through `rpcResultSchemas`. Use `transformResult` for app-specific normalization
before validation, or set `validateResults: false` when another layer validates responses. An answer of a server that is
newer than the client passes with what the client does not know: an enum value, a kind of a union with a discriminator, a
member, and a value outside a declared limit. An answer with a known member missing or of another type throws
`RpcResultValidationError`, with the method, the field errors and the Zod error as `cause`.

Params validation is also enabled by default through `rpcParamsSchemas`: every call is checked against the exported schema's constraints (lengths, ranges, patterns, formats) before the request is sent, and a failure
throws `RpcParamsValidationError` locally — naming the method, with the underlying Zod error as `cause` — so tier-1
contract violations never reach the wire. Set `validateParams: false` to opt out. The error's `fieldErrors` groups the
issue messages by field path in the server's `ValidationErrorData.fieldErrors` notation (`"address.street"`,
`"lines[1].sku"`, `""` for the params object), and a constraint's explicit server message
(`x-elarion-error-messages` in the schema) is the message of its Zod check.

## Client-event subscriptions

When the schema carries an `events` block (the host registers Elarion client-event topics, ADR-0043), the generator
additionally emits `events-client.ts`: `createElarionEvents(...)` multiplexes topic-typed subscriptions over one
server-sent event stream, validates incoming payloads with the generated Zod schemas (`rpcEventPayloadSchemas`), and
exposes `$client.onConnected(...)` — fired on connect and every reconnect — as the "you may have missed events,
re-query" signal. It reads the stream with `fetch`, not the platform `EventSource`, so it sends `headers` (read again
for every connection, so a refreshed bearer token goes along), `credentials` and a `fetch` of your own. A stream that
ends, fails or is refused (a 401, a login page, a 502 during a restart) is opened again, backing off from 1 s to 30 s
(`reconnectDelay`), with the `Last-Event-ID` of the last event received. Event-free schemas produce byte-identical
output with no events file.

```ts
import { createElarionEvents } from './generated/events-client'

const events = createElarionEvents({ url: '/events', headers: () => ({ Authorization: `Bearer ${getAccessToken()}` }) })
events.invoicing.invoiceChanged.subscribe((evt) => refetch(evt.invoiceId))
events.$client.onConnected(() => refetchAll())
```

## Error handling

An error answer with a problem details body is thrown as a typed `RpcError`:

- `status`: the HTTP status.
- `code`: the stable string error code, the body's `code` member, else the status's default (`400` `validation`,
  `401` `unauthorized`, `403` `forbidden`, `404` `not_found`, `409` `conflict`, `422` `business_rule`, `429`
  `rate_limited`, any other `internal`).
- `message`: the body's `detail`, else its `title`, else the status text.
- `data`: the body's `data` member, the typed payload the method declares for the code. A validation problem carries
  its messages as `errors` (by field path, `""` for the ones that belong to no field); the client turns them into the
  data of a validation error, `{ errors, fieldErrors }`: every message in order, and the map by path.
- `reference`: the support reference of an unexpected error (code `internal`).
- `kind`: the coarse category (`RpcErrorKind`: `validation`, `not_found`, `conflict`, `forbidden`, `unauthorized`,
  `business_rule`, `decision_required`, `rate_limited`, `internal`). The status alone does not tell it, since `409` answers a conflict
  and a decision alike: the client takes the kind the called method declares for the code in the schema, else the
  kind of the status (`409` with the code `decision_required` is a decision).

Methods list their declared errors in the schema, so `RpcMethodError<'method'>` is a union discriminated by `code`
with typed `data`, and `isRpcMethodError('method', error)` narrows a caught error. A getter per kind (`isValidation`,
`isNotFound`, `isConflict`, `isForbidden`, `isUnauthorized`, `isBusinessRule`, `isDecisionRequired`,
`isRateLimited`, `isInternal`)
lets a page branch on the kind without re-wrapping:

```ts
import { RpcError } from './generated/rpc-client'

try {
  await rpc.clients.get({ id })
} catch (error) {
  if (error instanceof RpcError && error.isNotFound) return renderNotFound()
  throw error
}
```

`declared` tells whether the called method declares the error's code. `rpcCallError('method', error)` gives a caught
error as `RpcCallError<'method'>`, an open union: the declared errors (`declared: true`), discriminated by `code`, and
the undeclared case (`declared: false`, any code), which a newer server's code or a failure of the transport falls
into. Narrowed by `declared`, a switch over the declared codes is exhaustive, so a handler that declares a new error
(a new case of its result, ADR-0170) breaks the build of every page that does not handle it:

```ts
import { rpcCallError } from './generated/rpc-client'

const error = rpcCallError('clients.get', caught)
if (error === undefined || !error.declared) throw caught
switch (error.code) {
  case 'clients.not_found': return renderNotFound(error.data.clientId)
  case 'unauthorized': case 'forbidden': return renderDenied()
  default: return error satisfies never
}
```

`timeoutMs` (with `timeoutFor(method)`, a handler's `[ClientTag("timeout", "180s")]` and a per-call `timeoutMs`) aborts
a request that takes too long with `RpcTimeoutError`; `mapError(error, context)` turns every thrown error into the
application's own (keep the original as `cause`); `isRetryable(error)` tells a failure a retry can clear (network,
timeout, `408`/`429`/`5xx`, `internal`, `idempotency.in_progress`, `concurrency.contended`, `concurrency.locked`) from
a decided answer; `isServiceUnavailable(error)` recognises a `503` (maintenance, a stopped installation), with or
without a problem details body.

## Framework adapters

The core client stays framework-neutral, but you can opt into a framework adapter emitted as a separate file. Pass
`--framework tanstack-start` to also emit `start-adapter.ts` (needs the `@tanstack/react-start` peer dependency):

```bash
npx elarion-client-generator --schema rpc-schema.json --out src/generated --framework tanstack-start
```

Pass `--framework elarion-ui` with a module's schema to emit `module-client.ts`: `use<Module>Client()`, the module's
client over the transport of the shell that composes it, bound for `@swimmesberger/elarion-ui-headless` (a peer the UI
package already has), and `create<Module>Client(transport)` for code that is no component. A module with HTTP endpoints also gets
`use<Module>HttpClient()` and `create<Module>HttpClient(transport)`. A schema that names no module is refused.

The TanStack Start adapter exports `createStartRpcApi` — a `createRpcApi` with request-scoped header forwarding pre-wired for SSR (the
`cookie` by default) — plus the isomorphic headers functions on their own: `forwardRequestHeaders(names)` and
`forwardRequestCookie`, and for a server entry `ssrStatusFor(error, { classify })` (`401`, `403`, `404`, `503`, with
the application's own error types mapped by `classify` first) and `withResponseStatus(result, status, headers?)`, which
takes a `Response` or TanStack Start's `{ response, … }` stream result and keeps its cleanup attached. The core client never imports the adapter, so consumers that don't opt in stay
framework-neutral and their output is byte-identical.

```ts
import { createStartRpcApi } from './generated/start-adapter'

export const rpc = createStartRpcApi()

// Behind an authenticating reverse proxy, forward its identity header too. The list replaces the default,
// so keep 'cookie' in it when the session cookie should still travel.
export const proxiedRpc = createStartRpcApi({
  forwardHeaders: ['cookie', 'cf-access-jwt-assertion'], // e.g. Cloudflare Access
})
```

## Client-side tracing

The generated client never imports an OpenTelemetry SDK. Instead it exposes an optional `instrumentation` hook so
client-side tracing stays a host decision and adds zero dependencies. The client calls `startSpan` once per call, reads
the returned span's `headers` to inject trace context into the outgoing request, then calls `setError`/`end` as the
request settles:

```ts
interface RpcInstrumentation {
  startSpan(context: { methods: readonly string[] }): RpcClientSpan | undefined
}

interface RpcClientSpan {
  readonly headers?: HeadersInit // e.g. { traceparent } — merged in last, so it stays authoritative
  setError(error: unknown): void
  end(): void
}
```

Minimal, dependency-free W3C context propagation (continues the server trace; ASP.NET Core reads `traceparent`
automatically):

```ts
const rpc = createRpcApi({
  instrumentation: {
    startSpan() {
      const traceId = crypto.getRandomValues(new Uint8Array(16))
      const spanId = crypto.getRandomValues(new Uint8Array(8))
      const hex = (bytes: Uint8Array) => [...bytes].map((b) => b.toString(16).padStart(2, '0')).join('')
      const traceparent = `00-${hex(traceId)}-${hex(spanId)}-01`
      return { headers: { traceparent }, setError() {}, end() {} }
    },
  },
})
```

Hosts that already run `@opentelemetry/api` pass a small adapter that starts a real `CLIENT` span and injects context
via the API's propagator — still no SDK in the generated client. Every failed call, an error answer included, marks its
span with `setError`.
