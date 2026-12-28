export interface JsonSchema {
  $ref?: string
  type?: string | string[]
  properties?: Record<string, JsonSchema>
  required?: string[]
  items?: JsonSchema
  /** The schema of a dictionary's values, or whether an object may hold more than `properties` names. */
  additionalProperties?: JsonSchema | boolean
  enum?: Array<string | number | boolean | null>
  /**
   * The one value the node admits (JSON Schema 2020-12). The server exports the type discriminator of each case of a
   * polymorphic record (`[JsonPolymorphic]`) this way; the generator renders it as that literal. Only a scalar is
   * supported.
   */
  const?: string | number | boolean | null
  format?: string
  default?: unknown
  oneOf?: unknown[]
  anyOf?: unknown[]
  allOf?: unknown[]
  /**
   * Marks the Elarion binary-file envelope (`{ contentType, fileName?, data }`, base64 `data`), emitted by the
   * server exporter for `ElarionFile` payloads. The generator maps it to a native `File`: params accept a
   * `File`, results materialize one; the client converts to/from the wire envelope at the call boundary.
   */
  'x-elarion-file'?: boolean
  /**
   * Marks an Elarion uploaded-file reference (`UploadedFile`): a string, the blob id of a file staged through the
   * direct-upload endpoint (ADR-0105). Params accept a `File`/`Blob` there, which the generated client uploads
   * before the call and replaces by the returned reference, or a reference (`UploadedFileRef`) uploaded earlier;
   * results carry the reference.
   */
  'x-elarion-upload'?: boolean
  /**
   * The largest size in bytes an `x-elarion-upload` member accepts (`[UploadLimits(MaxBytes = …)]`, ADR-0100). The
   * generated params schema rejects a larger `File`/`Blob` before uploading it; the server enforces it regardless.
   */
  'x-elarion-max-bytes'?: number
  /**
   * The media types an `x-elarion-upload` member accepts (`[UploadLimits(ContentTypes = …)]`), compared
   * case-insensitively with parameters ignored, as the server compares them.
   */
  'x-elarion-content-types'?: string[]
  /**
   * The file-name extensions an `x-elarion-upload` member accepts (`[UploadLimits(FileExtensions = …)]`, ADR-0105),
   * each with its leading dot, compared case-insensitively against the end of the file name, as the server compares
   * them.
   */
  'x-elarion-file-extensions'?: string[]
  // Constraint keywords (JSON Schema 2020-12). exclusiveMinimum/exclusiveMaximum are numbers, not booleans.
  minLength?: number
  maxLength?: number
  pattern?: string
  minimum?: number
  maximum?: number
  exclusiveMinimum?: number
  exclusiveMaximum?: number
  /** A step the value must be a multiple of: `0.1` for at most one decimal place (`[MaxDecimalPlaces(1)]`, ADR-0128). */
  multipleOf?: number
  minItems?: number
  maxItems?: number
  /**
   * Explicit error messages of the DataAnnotations behind the constraint keywords, keyed by keyword (for example
   * `{ pattern: 'Code must be three capital letters.' }`), emitted by the server exporter only for attributes
   * that declare a message. The generator passes each one to the matching Zod check, so client-side
   * pre-validation reports the server's text.
   */
  'x-elarion-error-messages'?: Record<string, string>
  /**
   * The permission a caller must hold to receive this response member ([VisibleWith] on the server, ADR-0103), or the
   * permissions any one of which shows it; the server omits it for everyone else. The generator documents it on the
   * generated property.
   */
  'x-elarion-visible-with'?: string | string[]
  /**
   * The `required` members of a request the server also reads without, each as its type's default (ADR-0315). For the
   * build that compares the schema with the last release; the generated types ask for them all the same.
   */
  'x-elarion-reader-fills'?: string[]
  /** The declared values of an enum that travels as a number, for the same comparison: the generated type is a number. */
  'x-elarion-enum-numbers'?: number[]
}

/**
 * One declared error of a method (ADR-0080): the kind it fails with (the kind's default code, for example
 * `not_found`) and, when the error carries a typed payload, the schema of `error.data.data`.
 */
export interface RpcErrorSchema {
  kind: string
  data?: JsonSchema
  /**
   * A declared decision (ADR-0101, kind `decision_required`): the options the caller picks from, in declaration order,
   * and whether it answers per item. The generated `withDecisions` helper asks the application and resends.
   */
  decision?: RpcDecisionSchema
}

/** The answer shape of a declared decision. */
export interface RpcDecisionSchema {
  options: string[]
  perItem?: boolean
}

export interface RpcMethodSchema {
  params: JsonSchema
  result: JsonSchema
  /** The declared error contract, keyed by stable error code; omitted when the method declares none. */
  errors?: Record<string, RpcErrorSchema>
  // Set by the server exporter for [Idempotent] handlers; the generated client sends an idempotency key (the
  // Idempotency-Key header) with these operations by default.
  idempotent?: boolean
  /** Set when a call without an idempotency key is refused (`[Idempotent(KeyRequired = true)]`). */
  keyRequired?: boolean
  /** The HTTP API the operation is a route of as well (ADR-0233), for the comparison with the last release only. */
  httpApi?: string
  /** The largest request body in bytes (`[RequestLimits]`, ADR-0220); omitted when the handler declares none. */
  maxRequestBytes?: number
  /** The module the operation belongs to; read only to document it, a module schema holds its module's operations. */
  module?: string
  /** The operation's former names (`[Operation(Aliases = …)]`), which the server still answers; the client calls the present one. */
  aliases?: string[]
  /** What a caller needs, as far as a client can tell; omitted when the handler declares nothing. */
  requires?: RpcMethodRequirementsSchema
  /** Set when the request is an IQuery: the operation only reads, and the client sends it with the QUERY method. */
  readOnly?: boolean
  /** The handler's [ClientTag] hints by key; omitted when it declares none. */
  tags?: Record<string, string>
  /**
   * What the method reads (a query, `readOnly`) or writes (anything else), for client invalidation (ADR-0124): exported
   * only when the handler declares `[Reads]`/`[Writes]`, ordinal-sorted. Absent, the method's resource is its name's
   * prefix up to the last dot (`invoices.list` → `invoices`), none for a name without a dot.
   */
  resources?: string[]
  /**
   * Named request presets (`[RequestPreset]`, ADR-0100): each a params value in the wire form, carrying the required
   * members and every member that differs from the request's defaults. Omitted when the handler declares none.
   */
  presets?: Record<string, Record<string, unknown>>
  /** The keys of the sort map the handler declares, in declaration order; omitted when it declares none. */
  sortKeys?: RpcSortKeySchema[]
  /** How many keys one sort may combine (the sort map's `MaxLevels`); exported with `sortKeys`. */
  maxSortLevels?: number
  /**
   * The sort key families the handler's sort map declares (ADR-0122), in declaration order: a key that starts with a
   * family's prefix and is no declared key is resolved by the server per request. Omitted when it declares none.
   */
  sortKeyFamilies?: RpcSortKeyFamilySchema[]
}

/**
 * One `[HttpEndpoint]` handler that is not an operation (ADR-0219): a route of its own, called with plain HTTP. The
 * generator emits `http-client.ts` from these.
 */
export interface HttpEndpointSchema {
  verb: 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE'
  /** The whole path as the host mapped it, its parameters written `{name}`, `{name?}` and `{*name}`. */
  route: string
  params: JsonSchema
  /** Where each params member travels, by its name; absent when the params are the JSON body as a whole. */
  bindings?: Record<string, HttpBindingSchema>
  /** The JSON answer; absent for a file and for a success without a body. */
  result?: JsonSchema
  /** Set when a success is a file: its bytes as the body. */
  file?: boolean
  module?: string
  aliases?: string[]
  /** The HTTP API the route belongs to (`[HttpApi]`, ADR-0233); absent for a route of the application's own client. */
  httpApi?: string
  idempotent?: boolean
  keyRequired?: boolean
  maxRequestBytes?: number
  errors?: Record<string, RpcErrorSchema>
  requires?: RpcMethodRequirementsSchema
  readOnly?: boolean
  tags?: Record<string, string>
}

/** Where one params member of an HTTP endpoint travels: `body` is the JSON body itself. */
export interface HttpBindingSchema {
  in: 'route' | 'query' | 'header' | 'form' | 'body'
  name: string
}

/** One allowed sort key: a bare key sorts in `direction`; `+key`/`-key` force ascending/descending. */
export interface RpcSortKeySchema {
  key: string
  direction: 'ascending' | 'descending'
  /** Set on the key applied when the request names none. */
  default?: boolean
}

/**
 * One sort key family: a key `<prefix><name>` whose names the server knows per request. A bare key sorts in `direction`;
 * `+key`/`-key` force ascending/descending.
 */
export interface RpcSortKeyFamilySchema {
  prefix: string
  direction: 'ascending' | 'descending'
}

/**
 * The per-method `requires` block of the server exporter: `anonymous` alone, or the requirements a client can
 * evaluate against its session (`authenticated`, `permissions`, `roles`, all of them, and one permission of every list
 * in `anyOfPermissions`), the member-scoped permissions it
 * can evaluate against a call's params (`memberPermissions`, all of them), plus `serverChecks` for requirements only
 * the server can evaluate (a policy, claim or resource check).
 */
export interface RpcMethodRequirementsSchema {
  anonymous?: boolean
  authenticated?: boolean
  permissions?: string[]
  /** One list per `[RequirePermission]` with `AnyOf`: its own permission first, then the alternatives. */
  anyOfPermissions?: string[][]
  roles?: string[]
  memberPermissions?: RpcMemberPermissionSchema[]
  serverChecks?: boolean
}

/**
 * One member-scoped permission (`[RequirePermissionFor]`, ADR-0121): the params member whose value names the resource,
 * as one wire name per segment; the permission each value requires, by the value's wire form; and the permissions any
 * one of which satisfies it instead.
 */
export interface RpcMemberPermissionSchema {
  member: string[]
  permissions: Record<string, string>
  anyOf?: string[]
}

/** One structured permission from the schema's capability vocabulary ({resource}.{verb} plus its parts). */
export interface RpcCapabilityPermission {
  permission: string
  resource: string
  verb: string
}

/**
 * The capability vocabulary block emitted by the server exporter (ADR-0032): module names with the
 * client-exposed flag each declares, the structured permission catalog, and role names. All optional — older
 * schemas (or hosts without the session/authorization registrations) simply omit it.
 */
export interface RpcSchemaCapabilities {
  modules?: Record<string, { features?: string[] }>
  permissions?: RpcCapabilityPermission[]
  roles?: string[]
  /**
   * The permission sets the module declares (ADR-0217): what a host grants to its roles. The generated client ignores
   * them, since code checks permissions, never sets; they are listed so a module version that widens a set is a diff.
   */
  permissionSets?: RpcCapabilityPermissionSet[]
  /**
   * The sections the host's contributors add to the capability snapshot, by name, with the JSON schema of each payload
   * (ADR-0274). The generated session client types `getSection` with them.
   */
  sections?: Record<string, JsonSchema>
}

/** One permission set of the schema's `capabilities.permissionSets`: its id, label and the permissions it holds. */
export interface RpcCapabilityPermissionSet {
  id: string
  module: string
  name: string
  label: string
  description?: string
  permissions: string[]
}

/**
 * One client-event topic from the schema's `events` block (ADR-0043): the payload contract published on the
 * topic. Delivery is at-most-once (SSE) — payloads are hints carrying ids/refs, not state.
 */
export interface RpcEventSchema {
  payload: JsonSchema
  /** The module that owns the topic; absent for one registered by hand. */
  module?: string
  /** What a subscriber must hold. */
  requires?: RpcMethodRequirementsSchema
}

export interface RpcSchema {
  /**
   * The path the host maps the operations under (`/rpc`, `/api/v1`, or `''` at the root), written by the export from
   * the mapped routes. Each operation is served at the prefix plus `/` and its name; the generated client uses it as
   * its default URL. Absent, the client defaults to `/rpc`.
   */
  prefix?: string
  /**
   * The module a module schema was exported for: it then holds that module's operations and vocabulary only, and the
   * generated client exports the name as `rpcModule`. Absent for the schema of a whole host.
   */
  module?: string
  /** The composed modules that come in a NuGet package, each with the package's id. */
  packages?: Record<string, string>
  methods: Record<string, RpcMethodSchema>
  /** The `[HttpEndpoint]` handlers that are not operations, by client name (ADR-0219); omitted when there is none. */
  endpoints?: Record<string, HttpEndpointSchema>
  capabilities?: RpcSchemaCapabilities
  /** Client-event topics by name, emitted by the server exporter when the host declares any (ADR-0043). */
  events?: Record<string, RpcEventSchema>
  /**
   * The constants each enabled module exports (`[ClientConstants]`, ADR-0100), by camel-cased module and member name:
   * numbers, strings, booleans, enum values in their wire form, and arrays of them.
   */
  constants?: Record<string, Record<string, unknown>>
}

export interface GenerateRpcClientOptions {
  generatedBy?: string
  sourceLabel?: string
  typesFileName?: string
  schemasFileName?: string
  clientFileName?: string
  /** Output filename for the client-capability snapshot client + OpenFeature provider (default `session-client.ts`). */
  sessionClientFileName?: string
  /** The operation name the client-capability snapshot is served under (default `elarion.session`). */
  sessionOperationName?: string
  /** Output filename for the client-event subscription client (default `events-client.ts`; emitted only when the schema declares events). */
  eventsClientFileName?: string
  /** Output filename for the HTTP endpoint client (default `http-client.ts`; emitted only when the schema has endpoints). */
  httpClientFileName?: string
  /** Output filename for a module schema's capability vocabulary (default `vocabulary.ts`; emitted only for a module schema). */
  vocabularyFileName?: string
  /**
   * Emit an opt-in framework adapter alongside the neutral core client. `tanstack-start` produces
   * `start-adapter.ts` (request-scoped cookie forwarding via `@tanstack/react-start`); `elarion-ui`, for a module's
   * schema, produces `module-client.ts` (the module's client hook over the shell's transport, via
   * `@swimmesberger/elarion-ui-headless`) and throws for a schema that names no module. Omitted → no adapter,
   * so output stays byte-identical for consumers that do not opt in.
   */
  framework?: 'tanstack-start' | 'elarion-ui'
  /** Output filename for the framework adapter (default `start-adapter.ts`, or `module-client.ts` for `elarion-ui`). */
  frameworkAdapterFileName?: string
  /**
   * The extension of the relative imports between the generated files. `js` (the default) is what a bundler and
   * `tsc` with `moduleResolution: NodeNext` expect. `ts` imports the `.ts` files themselves, so plain Node (type
   * stripping, `node --test`) loads the generated modules without a build step; `tsc` then needs
   * `allowImportingTsExtensions` (with `noEmit`) or `rewriteRelativeImportExtensions`.
   */
  importExtension?: 'js' | 'ts'
}

export interface GeneratedRpcClientFiles {
  methodCount: number
  typesFileName: string
  schemasFileName: string
  clientFileName: string
  typesSource: string
  schemasSource: string
  clientSource: string
  /**
   * The client-capability snapshot client + OpenFeature provider (ADR-0020). Present only when the schema exposes
   * the session operation (default `elarion.session`); otherwise both fields are `undefined`.
   */
  sessionClientFileName?: string
  sessionClientSource?: string
  /**
   * The opt-in framework adapter. Present only when `framework` is requested (e.g. `tanstack-start`); otherwise
   * both fields are `undefined`.
   */
  frameworkAdapterFileName?: string
  frameworkAdapterSource?: string
  /**
   * The typed client-event subscription client (ADR-0043). Present only when the schema declares an `events`
   * block; otherwise both fields are `undefined` and every other output stays byte-identical.
   */
  eventsClientFileName?: string
  eventsClientSource?: string
  /**
   * The client of the HTTP endpoints that are not operations (ADR-0219). Present only when the schema has an
   * `endpoints` block; otherwise both fields are `undefined` and every other output stays byte-identical.
   */
  httpClientFileName?: string
  httpClientSource?: string
  /**
   * The capability vocabulary of a module schema (ADR-0200): the module's name, permissions, flags and roles, and
   * `ModuleVocabulary` for a packaged UI module's contribution kit. Present only when the schema names a module
   * (`module`); otherwise both fields are `undefined`.
   */
  vocabularyFileName?: string
  vocabularySource?: string
}
