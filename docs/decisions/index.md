# Architecture decision records

* [ADR format](README.md) - when to write an architecture decision record, its format and its statuses.
* [ADR-0001](0001-event-transaction-phase.md) - Event dispatch timing and transactional delivery
* [ADR-0002](0002-cross-module-communication.md) - Direct cross-module communication
* [ADR-0003](0003-decorator-attachment-predicates.md) - Predicate-based decorator attachment (`AppliesTo`)
* [ADR-0004](0004-handler-result-caching.md) - Handler result caching (`[Cacheable]` / `[CacheInvalidate]`)
* [ADR-0005](0005-cross-module-error-channel.md) - Error channel on cross-module contracts (`Result` vs exceptions) and gRPC mapping
* [ADR-0006](0006-incremental-source-generator-conventions.md) - Incremental source generator conventions
* [ADR-0007](0007-data-is-platform-module-as-plugin.md) - The data layer is application logic — modules as plugins over it
* [ADR-0008](0008-bounded-contexts-and-the-graduation-path.md) - Bounded contexts and the graduation path (proposed)
* [ADR-0009](0009-authorization-building-blocks.md) - Authorization building blocks
* [ADR-0010](0010-event-bus-is-pub-sub-only.md) - The event bus is pub/sub-only; request/reply is unified under dispatch
* [ADR-0011](0011-runtime-settings-subsystem.md) - Runtime-changeable settings subsystem
* [ADR-0012](0012-dynamic-variable-references.md) - Referencing dynamic variables in attributes — form follows tier
* [ADR-0013](0013-resource-and-data-level-authorization.md) - Resource-based and data-level authorization
* [ADR-0014](0014-cross-assembly-generator-composition.md) - Cross-assembly generator composition
* [ADR-0015](0015-ef-core-transaction-participation.md) - EF Core stores enlist in the caller's ambient transaction
* [ADR-0016](0016-feature-flag-gating.md) - Feature-flag gating (`[FeatureGate]` over an OpenFeature-backed seam)
* [ADR-0017](0017-dependency-light-core.md) - Elarion core is dependency-light; provider defaults are opt-in packages
* [ADR-0018](0018-generated-infrastructure-is-framework-named.md) - Generated infrastructure is framework-named, not user-declared
* [ADR-0019](0019-variant-service-injection.md) - Variant service injection (transparent, via an opt-in async-resolving handler proxy)
* [ADR-0020](0020-postgres-unlogged-l2-cache.md) - PostgreSQL `UNLOGGED` table is the recommended L2 distributed cache
* [ADR-0021](0021-idempotency.md) - Idempotency (`[Idempotent]` over a single-transaction, unique-constrained key store)
* [ADR-0022](0022-inbox-idempotent-event-consumers.md) - Inbox pattern for integration-event consumers (idempotent consumers)
* [ADR-0023](0023-canonical-json-serialization.md) - Canonical JSON serialization configuration
* [ADR-0024](0024-postgres-listen-notify-settings-changes.md) - Cross-instance settings change notification over PostgreSQL LISTEN/NOTIFY
* [ADR-0025](0025-distributed-scheduler-coordination.md) - Cross-instance scheduler coordination (per-occurrence claims over EF Core/PostgreSQL)
* [ADR-0026](0026-openapi-http-transport.md) - OpenAPI for the HTTP transport
* [ADR-0027](0027-declarative-request-validation.md) - Declarative request validation
* [ADR-0028](0028-configuration-selected-service-variants.md) - Configuration-selected service variants (`[ConfigurationVariant]`)
* [ADR-0029](0029-variant-registry-and-catalog.md) - The variant registry (`ElarionVariants`), named defaults, and the host-seeded catalog
* [ADR-0030](0030-client-capability-bootstrap.md) - Client capability bootstrap — modules, flags/variants, and grants projected to the frontend over OpenFeature
* [ADR-0031](0031-imperative-handler-transport-mapping.md) - Imperative handler transport mapping (and why HTTP stays concrete)
* [ADR-0032](0032-frontend-contribution-model.md) - Frontend contribution model and the typed capability vocabulary
* [ADR-0033](0033-user-context-trace-and-log-enrichment.md) - User-context trace and log enrichment
* [ADR-0034](0034-abstractions-holds-contracts-not-implementations.md) - Abstractions holds contracts, not implementations
* [ADR-0035](0035-protocol-neutral-staged-upload-seam.md) - Protocol-neutral staged-upload seam (`IStagedUploadStore` supersedes `ITusUploadStore`)
* [ADR-0036](0036-blob-listing-virtual-hierarchy.md) - Blob listing is prefix + delimiter virtual hierarchy, not directories
* [ADR-0037](0037-read-replica-routing-and-consistency-tokens.md) - Read-replica query routing and read-your-writes consistency tokens (proposed)
* [ADR-0038](0038-client-assigned-entity-identity.md) - Client-assigned entity identity — UUIDv7 and a truthful key model
* [ADR-0039](0039-binary-file-responses.md) - File payloads — the in-memory `ElarionFile` tier and the staged-blob tier
* [ADR-0040](0040-host-declared-module-endpoints.md) - Host-declared module endpoint hooks (`[ModuleEndpoints]`)
* [ADR-0041](0041-blob-streaming-connections-clone-the-context-connection.md) - Blob streaming connections clone the context connection
* [ADR-0042](0042-in-memory-actors.md) - In-memory actors — mailbox-protected state machines with generated typed facades
* [ADR-0043](0043-client-events.md) - Client events — after-commit facts projected to the browser over SSE
* [ADR-0044](0044-streaming-requests-and-responses.md) - Request-driven server-streaming handlers
* [ADR-0045](0045-handler-action-audit-trail.md) - Handler-action audit trail (`[Auditable]` + `IAuditScope` + transactional EF sink)
* [ADR-0046](0046-actor-event-consumers.md) - Actor event consumers (`[ConsumeEvent]` on `[Actor]` methods → generated relay)
* [ADR-0047](0047-actor-state-snapshotting.md) - Actor state snapshotting (`IActorState<TState>` + `IActorSnapshotStore`, PostgreSQL default)
* [ADR-0048](0048-single-homed-actors.md) - Single-homed actors — a PostgreSQL home lease, not a cluster
* [ADR-0049](0049-role-leases.md) - Role leases — the leader-election primitive, extracted from the actor home
* [ADR-0050](0050-role-holder-proxy.md) - The role-holder proxy — an in-app ingress rule, not a cluster
* [ADR-0051](0051-postgresql-bulk-insert.md) - Bulk insert as an EF-shaped seam with a PostgreSQL binary COPY provider
* [ADR-0052](0052-ordered-streams.md) - Ordered streams — a sequencer-owned hub, actor stream methods, and a resumable SSE leg
* [ADR-0053](0053-bidirectional-client-connections.md) - Bidirectional client connections — a transport-neutral connection seam; adapters adopted whole
* [ADR-0054](0054-device-identity-and-provisioning.md) - Device identity and provisioning
* [ADR-0055](0055-data-rate-shaping-helpers.md) - Data-rate shaping helpers — write-behind buffer and keyed conflater
* [ADR-0056](0056-postgres-extensions-posture.md) - PostgreSQL extensions are within the one-Postgres positioning; ease the extension-image pain
* [ADR-0057](0057-postgresql-sql-migration-runner.md) - A Flyway-shaped PostgreSQL migration runner for EF-free (AOT) hosts
* [ADR-0058](0058-aot-sql-row-mapping.md) - AOT-native SQL row mapping — explicit generated mappers, not call-site interception
* [ADR-0059](0059-merged-handler-observability-decorator.md) - Merge the always-on tracing + context-enrichment decorators into one observability decorator
* [ADR-0060](0060-database-neutral-migration-core.md) - A database-neutral migration core, and a SQLite provider
* [ADR-0061](0061-virtual-sharded-actors.md) - Virtual-sharded actors — fixed role partitions without a cluster
* [ADR-0062](0062-role-affine-routing-and-outbox-delivery.md) - Role-affine routing and target-group outbox delivery
* [ADR-0063](0063-grpc-unary-transport.md) - gRPC ships as typed unary and server-streaming transport adapters
* [ADR-0064](0064-acknowledgment-gated-outbound-delivery.md) - Acknowledgment-gated outbound delivery is a codec-tier helper, adopted on second demand (proposed)
* [ADR-0065](0065-self-typed-request-markers-and-bound-connection-invoker.md) - Self-typed request markers enable inferred dispatch; ConnectionHandlerInvoker binds per connection
* [ADR-0066](0066-low-allocation-connection-dispatch.md) - Opt-in low-allocation dispatch profile for high-rate connections
* [ADR-0067](0067-connection-sessions-and-single-framer-emit-path.md) - Per-connection sessions and a single framer emit path
* [ADR-0068](0068-aot-sql-binary-copy.md) - Source-generated binary COPY and staged upsert for the AOT SQL tier (proposed)
* [ADR-0069](0069-producer-owned-hot-state-buffering.md) - Producer-owned hot-state primitives — bounded MPSC queue and staged-batch flusher
* [ADR-0070](0070-contract-set-registration.md) - Contract-set registration — unconditional composition of one contract's implementation set
* [ADR-0071](0071-generator-owned-http-endpoint-binding.md) - Generator-owned HTTP endpoint binding — RequestDelegate registrations, not RDG
* [ADR-0072](0072-per-endpoint-customization-and-created-envelope.md) - Per-endpoint HTTP customization hook and the created-resource envelope
* [ADR-0073](0073-leased-work-rows.md) - Leased work rows are a recognized pattern, extracted on second demand
* [ADR-0074](0074-reactive-client-capabilities.md) - Reactive client capabilities — stores over values, with the registry left pure
* [ADR-0075](0075-ambient-tenant-scoping.md) - Ambient tenant scoping — a model-level filter and a write-time stamp, not a per-call-site rule
* [ADR-0076](0076-web-push.md) - Web Push is a framework package — native crypto, a fail-closed endpoint allow-list, and a pluggable browser transport
* [ADR-0077](0077-sql-array-parameters.md) - SQL array parameters are an explicit wrapper, backed by a build-time diagnostic
* [ADR-0078](0078-settings-definitions-and-effective-value-resolver.md) - Settings are declared definitions with one effective-value resolver (proposed)
* [ADR-0079](0079-every-feature-flag-is-declared-and-has-exactly-one-owner.md) - Every feature flag is declared and has exactly one owner (proposed)
* [ADR-0080](0080-errors-are-a-declared-contract-with-a-stable-code.md) - Errors are a declared contract with a stable code (proposed)
* [ADR-0081](0081-one-migration-plan.md) - One migration plan — SQL, code and EF steps share a version sequence, a history and a lock (proposed)
* [ADR-0082](0082-requiredness-comes-from-nullability-in-both-directions.md) - Requiredness comes from nullability, in both directions (proposed)
* [ADR-0083](0083-installable-app-shell.md) - The installable-app shell is a framework npm package — safe caching rules built in, the privacy choice left to the app (proposed)
* [ADR-0084](0084-authenticating-proxy-identity.md) - Authenticating-proxy identity is an optional package on IdentityModel's ConfigurationManager (proposed)
* [ADR-0085](0085-handler-declarations-are-projected-not-copied.md) - Handler declarations are projected to clients and hosts, not copied (proposed)
* [ADR-0086](0086-one-answer-for-unexpected-errors.md) - One framework-owned answer for unexpected exceptions, on every transport (proposed)
* [ADR-0087](0087-transaction-scoped-locks-and-one-advisory-key-scheme.md) - Transaction-scoped locks are a framework helper with one advisory key scheme (proposed)
* [ADR-0088](0088-entity-lifecycle-events-for-soft-references.md) - Deletions of marked entities are domain events, published with their database cascades (superseded by ADR-0090)
* [ADR-0089](0089-resource-authorization-composes.md) - Resource authorization composes — hidden-as-missing, owner-derived filters, combinators (proposed)
* [ADR-0090](0090-references-between-records-stay-in-the-database.md) - References between records stay in the database — entity lifecycle events are removed
* [ADR-0091](0091-query-sources-and-requery-hints.md) - A query declares its source entities; committed writes to them become re-query hints (proposed)
* [ADR-0092](0092-runtime-async-on-net11.md) - The net11 build compiles with runtime async
* [ADR-0093](0093-typst-pdf-rendering.md) - Typst PDF rendering is a framework package — the pinned CLI, bundled by the build, one sandboxed workspace per document (proposed)
* [ADR-0094](0094-in-process-typst-engine.md) - An in-process Typst engine is an opt-in second implementation of ITypstCompiler — prototype findings (proposed)
* [ADR-0095](0095-one-resource-rule-for-list-point-check-and-complement.md) - One resource rule for the list, the point check, the complement and the inverse (proposed)
* [ADR-0096](0096-the-repository-is-the-memory.md) - Harness memory is off; the repository is the memory
* [ADR-0097](0097-adopt-the-agentic-repository-layout.md) - The repository follows the agentic repository template's layout, with docs/ shared between the knowledge bundle and the website
* [ADR-0098](0098-streamed-files-for-http-only-endpoints.md) - HTTP-only endpoints stream files through ElarionStreamedFile (proposed)
* [ADR-0099](0099-blob-stores-record-a-content-sha256.md) - Blob stores record the content's SHA-256 while they save it (proposed)
* [ADR-0100](0100-the-schema-exports-constants-presets-and-limits.md) - The schema exports declared constants, request presets and typed limits
* [ADR-0101](0101-a-decision-required-answer.md) - A request that needs the caller's decision answers DecisionRequired (proposed)
* [ADR-0102](0102-rules-are-expressions-composed-once.md) - A rule is one expression, composed into queries and compiled for memory (proposed)
* [ADR-0103](0103-one-permission-decision-and-members-visible-by-permission.md) - One permission decision for the gate and the code, and response members visible by permission
* [ADR-0104](0104-previewable-commands.md) - A command previews by running and rolling back, and commits only the outcome it previewed
* [ADR-0105](0105-uploaded-files-are-handler-parameters.md) - An uploaded file is a handler parameter
* [ADR-0106](0106-upload-policies-choose-the-staging-limits.md) - An upload names a policy that chooses its staging limits (proposed)
* [ADR-0107](0107-a-shared-entity-names-the-module-that-writes-it.md) - A shared entity may name the one module that writes it (proposed)
* [ADR-0108](0108-spreadsheet-records.md) - Spreadsheet records — a generated mapping in both directions, Elarion's own .xlsx writer, a library behind the reader
* [ADR-0109](0109-icalendar-model-reader-and-writer.md) - iCalendar — a fixed model over a lossless component tree, with Elarion's own reader, writer and recurrence engine
* [ADR-0110](0110-vcard-contacts.md) - vCard contacts — a fixed contact model over a lossless property list, Elarion's own reader and writer
* [ADR-0111](0111-caldav.md) - CalDAV — published calendars served from a store, calendar sources as handlers, app passwords, and a sync-step client
* [ADR-0112](0112-elarion-ships-ui-components.md) - Elarion ships UI components (headless state, styled components, the shell contract); the application keeps the look
* [ADR-0113](0113-carddav-address-books.md) - CardDAV — published address books on the WebDAV core, stored as vCard 3.0 and converted on request
* [ADR-0114](0114-contact-groups.md) - Contact groups — a group kind and members in the contact model, Apple's form in vCard 3.0 and KIND:group in 4.0
* [ADR-0120](0120-offset-pages-and-multi-key-sorts.md) - Offset pages have their own envelope (`OffsetPage<T>`, required total, no cursors), and a sort may combine several keys
* [ADR-0121](0121-member-scoped-permissions.md) - A handler may require the permission an enum request member names (`[RequirePermissionFor]`), enforced by the pipeline, exported and decided by `canCall` from params; `rpcLimitsOf` reads one member's limits (proposed)
* [ADR-0122](0122-typed-dynamic-values-and-runtime-sort-keys.md) - Typed dynamic values travel as a discriminated union, a sort map gains run-time key families, filters stay request members (proposed, draft)
* [ADR-0123](0123-after-commit-work.md) - After-commit work (`IAfterCommit`) runs once the outermost handler of the scope succeeded, outside every unit-of-work owner; `[TransactionIsolation]` chooses the isolation level of the framework transaction (proposed, implemented)
* [ADR-0124](0124-commands-invalidate-the-queries-that-read-what-they-write.md) - Every operation has resources (its name's prefix by default, `[Reads]`/`[Writes]` add); the generated client invalidates, after a command, the queries that read what it writes (proposed, implemented)
* [ADR-0125](0125-client-contracts-name-a-shape-shared-by-methods.md) - A client contract (`[ClientContract("Name")]`) names a shape several methods share, modules included; the export checks the shapes are equal and the client emits one named type (proposed)
* [ADR-0126](0126-handlers-may-share-an-idempotent-operation.md) - `[Idempotent(Operation = "…")]` puts handlers in one key space, so a key used through one command replays through another; they must agree on success type, scope and fingerprint (proposed, implemented)
* [ADR-0127](0127-a-failure-translator-sees-the-handler.md) - `IUnitOfWorkFailureTranslator.Translate` takes a `UnitOfWorkFailureContext` with the exception and the handler's `HandlerMetadata`, so a translator can answer for one module's handlers only (proposed, implemented)
* [ADR-0128](0128-decimal-bounds-and-scale-are-declared-from-decimals.md) - Decimal bounds and scale are declared from decimals: `[DecimalRange]` reads its bounds from named decimal members, `[MaxDecimalPlaces]` is exported as `multipleOf`
* [ADR-0129](0129-an-update-command-may-refuse-an-omitted-member.md) - An update command may refuse an omitted member: `[PresenceRequired]` keeps System.Text.Json's requiredness for nullable members; the ADR-0082 default stays
* [ADR-0130](0130-a-refused-request-body-names-its-members-and-enums-hold-declared-values.md) - A refused request body names its members and why, shaped like a failed validation under `invalid_params`; the canonical options fail a read whose enum member is no declared member
* [ADR-0131](0131-a-rule-names-a-set-of-the-queried-store-without-holding-it.md) - `QuerySets.Of<T>()` is a placeholder for the queried store's set, so a rule over a pointer or a link table is a static value; EF Core resolves it with `UseElarionQuerySets()`; `Via` also takes a single reference
* [ADR-0132](0132-a-request-brings-a-leased-work-rows-next-run-forward.md) - `BringForwardAsync` makes recurring leased work rows due at the earliest time a minimum spacing after their last attempt allows, never later than they were due and never while they back off
* [ADR-0133](0133-an-exception-outline-is-what-a-log-line-may-say-about-a-failure.md) - `exception.Outline()` gives the exception types, provider error codes and optionally the stack traces, never a message; it is logged as a value and no exception object is passed to the logger
* [ADR-0134](0134-old-migration-designer-files-carry-no-entities.md) - `Elarion.EntityFrameworkCore.Design` lets the newest EF Core Designer file take its model from the snapshot and removes the entities from the older ones when a migration is added, each only after the SQL that reads its model was generated both ways and found identical; `migrations remove` refuses to rebuild the snapshot from such a file
* [ADR-0135](0135-the-host-registers-the-kernel-services-with-one-generated-method.md) - A `[Service]` under no module is a kernel service; the host declares one `[GenerateKernelServiceRegistration]` partial method per assembly that registers them all, never gated; `ELSG021` warns about a kernel service nothing registers (superseded by ADR-0152)
* [ADR-0136](0136-runtime-packages-target-the-current-dotnet-release-only.md) - Runtime packages target `net11.0` only: both releases end support on the same day, the `net10.0` build was the one no test ran, and one target framework gives one behaviour and C# 15 in shared source
* [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) - The SQL tier generates the statements by key: a SQL record may declare its key, and find, update, delete, upsert and a partial update by that key are generated, with a version check that reports a lost update as a value; amends ADR-0058's "nothing generated ever contains a predicate".
* [ADR-0138](0138-a-concurrency-failure-has-a-default-answer.md) - A concurrency failure has a default answer: a stale row, a serialization failure, a deadlock and an unavailable lock are classified by the framework, by the database's code before the exception's type, and answered as a conflict with one of three codes; an application's translator is asked first.
* [ADR-0139](0139-a-new-database-starts-from-a-baseline-script.md) - A new database starts from a baseline script: `B{version}__name.sql` runs only on an empty history and stands for every step at or below its version, so old steps may be deleted and an application leaves EF Core's migrations without touching a deployed database.
* [ADR-0140](0140-the-module-model.md) - The module model: a type belongs to the module whose namespace contains it in the declaring assembly, or to the module its assembly names with `[assembly: ModulePart]` or `[assembly: ModuleContracts]`; dependencies are derived from injected types; only the modules the host names in `[assembly: SwitchableModules]` can be switched off, and an inconsistent composition refuses to start
* [ADR-0141](0141-an-operation-requires-its-own-permission-by-default.md) - An operation requires its own permission by default: every handler that can refuse a call requires an authenticated caller holding the permission named like its operation unless it declares who may call it or is `[AllowAnonymous]`; the host grants in one line, the catalog groups permissions by resource and by query or command, a caller is authorized where it enters, and the operation's resource is the default of its cache tags, its cache invalidation and its audit record.
* [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) - The SQL session is the unit of work: one scoped session owns the connection and the transaction of a request scope on both host tiers, EF Core contexts are created on its connection and enlist in its transaction, and the unit of work per `DbContext` is removed; amends ADR-0015.
* [ADR-0143](0143-module-migration-streams.md) - A module that declares its schema has a migration stream of its own: its own version sequence and history in its schema, on the application's one connection under the plan's one lock; streams run in module dependency order, the application's stream last, never interleaved, and a switched-off module's steps still run; amends ADR-0081's one version sequence and one history
* [ADR-0144](0144-mapped-types-are-generated-conversions.md) - Mapped types are generated conversions: an enum is stored by its name unless its property, its type or its assembly declares its number, a converter is a pair of static methods found on the property, the assembly or the type, a value object of several values is flattened into columns, PostgreSQL's own types need its provider, and hand-written statements bind through a registry the generated code fills.
* [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) - Framework stores are written once against the SQL session: a store is implemented on `ISqlSession` with generated row mappers and works unchanged with and without EF Core, and its table is a step of a migration stream the package ships; the outbox, idempotency and scheduling claims first, on PostgreSQL, with their EF Core packages removed
* [ADR-0146](0146-pipeline-stages-and-slots.md) - The handler pipeline has fixed stages and named slots: the framework places its own stages, the transaction stage included; an application decorator names a slot with `[HandlerDecorator]` and wraps every handler in its scope; a host-wide decorator reaches the handlers of referenced assemblies through one generated pipeline contributor; decorator lists and named pipelines are removed.
* [ADR-0147](0147-transaction-declaration-and-repeated-runs.md) - A command declares its transaction, and an aborted one runs again: `[Transaction]` replaces `[TransactionIsolation]` and declares the isolation level, the lock timeout and the repeated runs; every command's transaction waits at most five seconds for a lock by default; a transaction the database aborted with a serialization failure or a deadlock runs again from a clean start, three runs in all, when the scope owns it; amends ADR-0123 and ADR-0138.
* [ADR-0148](0148-ui-state-lives-in-the-headless-package.md) - The UI state lives in the headless package: list, selection and form state without TanStack Table or TanStack Form, a generated client bound once with `defineElarionClient`, bound components that take a hook's handle, the shell's points under `elarion.shell.` with icons as plain components; amends ADR-0112
* [ADR-0149](0149-json-metadata-is-found-and-checked-per-module.md) - JSON metadata is found and checked per module: a module's `JsonSerializerContext` classes are found by the membership rule and contributed by its generated registration, the `GetJsonTypeInfoResolver()` hook goes, Elarion's generator writes the metadata of the contract shapes it can describe, and `ELRPC016` is an error with a code fix for the rest; amends ADR-0023
* [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) - The schema snapshot and the database commands live in the application: `db migrate`, `db status`, `db snapshot`, `db dump`, `db reset` and `migration add` run inside the application before it builds; `db snapshot` runs the whole plan on a throwaway database and writes `elarion-sql-schema.json`, which the SQL generator reads for the drift check and for records from the schema; a stale snapshot is a warning in the build and a failure of `db status`
* [ADR-0151](0151-locks-on-the-sql-session-and-on-sqlite.md) - Locks on the SQL session, and what a lock is on SQLite: a row lock is a mode of the find by key and advisory locks take the names of the EF Core helpers; the mode is always written on both tiers; on SQLite a lock is the command's write transaction and the EF Core helpers accept SQLite on those terms; the concurrent test call ships in `Elarion.Testing`; amends ADR-0087
* [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) - One composition entry, and generation on reference: `builder.AddElarion(elarion => …)`, `app.UseElarion()` and `app.MapElarion()`; package defaults from the manifest, capability uses per handler, build- and start-time checks that refuse a host with a gap, no in-memory stand-in as a side effect; generation in every assembly that references Elarion, the bootstrapper in the application executable (`ElarionGeneration`, `ElarionBootstrapper`); supersedes ADR-0135
* [ADR-0153](0153-required-ports-and-extension-points.md) - A module declares its required ports and its extension points: `[RequiredPort]` needs exactly one implementation and the host refuses to start without it, naming the module and the port; `[ExtensionPoint]` takes any number of contributions; discovered at build time, gated with the module; `ELMOD016`, `ELMOD017`
* [ADR-0154](0154-test-support-and-required-data.md) - Test support for the SQL session, and required data as a step of the plan: `Elarion.Testing.Sql` leases a migrated database per parallel worker from a pool and gives each test a rolled-back scope or a reset that empties the tables and reruns the repeatable steps; `Elarion.Testing.PostgreSql` holds the Testcontainers server; required data is an `R__` script or an `IRequiredData`, seed data an `ISeedData` that `db seed` loads; the caller who built a data source owns it
* [ADR-0155](0155-a-deleted-row-moves-to-an-archive-table.md) - A deleted row moves to an archive table: a keyed SQL record declares `[SqlArchive]`, the generator writes the moves by key into the archive and back with the time and the caller, a record that reads the archive, set-based moves with the caller's predicate for child rows, and a purge after a retention period; the drift check compares the archive table with its live table; amends ADR-0137's decision 9
* [ADR-0156](0156-a-command-may-name-what-excludes-it.md) - A command may name what excludes it: `[Exclusive(scope, members…)]` makes commands with the same scope and key values run one after another, through an exclusive stage that takes the transaction-scoped advisory locks as the first statement of the command's unit of work; the unit of work takes the locks, and a lock in a handler without a unit of work of its own is a build warning; amends ADR-0146 and ADR-0147
* [ADR-0157](0157-rows-and-children-are-loaded-by-keys.md) - Rows and children are loaded by keys: a keyed SQL record loads several rows by their keys in one statement in key order and locks them in that order; a child declares its parent's key column with `[SqlForeignKey]` and the generator writes the children-by-keys statement and the grouping by parent; the column must store the parent key's type, checked in the build and against the snapshot, which makes the application's strongly typed id the key type foreign keys share; no navigation, no lazy loading; amends ADR-0137's decision 9 and ADR-0151
* [ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md) - Fixed-text statements are described in the schema snapshot: the generator registers every statement whose text the build knows, `db snapshot` describes them on its throwaway database and writes their parameter and result column types into `elarion-sql-schema.json`, and the build fails on a statement the database refuses (`ELSQL037`) and on a result that does not fit the record it reads (`ELSQL038`–`ELSQL040`); `SqlOrderBy` takes generated column tokens only, and non-constant text spliced through `Verbatim` is `ELSQL042`
* [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) - A store per tenant on the SQL tier: a database per tenant on PostgreSQL and a file per tenant on SQLite inside one instance; a tenant catalog on the configured database, provisioning that resumes, the plan split into the catalog's and the tenant's steps by the stream and run per store with each tenant's position recorded, a SQL session that refuses a scope without an active and current tenant, a catalog session the compiler tells apart, the loop across tenants, suspend, export and erase; each framework store says where it lives; an instance per tenant is configuration; amends ADR-0143 and ADR-0145
* [ADR-0158](0158-a-page-of-a-hand-written-statement.md) - A page of a hand-written statement: the SQL session reads the handler's statement as a derived table that it orders, seeks, limits and counts; a `SqlSortMap` maps sort keys to the sortable columns the generator writes on each SQL record (`Record.SortBy`); the envelopes, request contracts, sort grammar and cursor codec are the EF tier's, and `Elarion.Paging` no longer depends on EF Core; amends ADR-0100
* [ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md) - The framework's background work runs in every store: the loop across stores (`IStoreLoop`) in the contracts, absent on a host with one database, where a worker runs once as before; under a store per tenant `Elarion.Sql.Tenancy` runs the outbox's delivery, the purges, the sweeps and the settings' re-protection in every tenant store the node serves, four at a time, with scopes inside the tenant and one result each; one outbox cycle visits every tenant; actor snapshots stay refused and settings change notifications from a tenant store stay not built; amends ADR-0160
