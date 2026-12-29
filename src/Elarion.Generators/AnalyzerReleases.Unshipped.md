### New Rules

 Rule ID    | Category                           | Severity | Notes
------------|------------------------------------|----------|-------------------------------------------------------------------------------
 ELPIPE001  | Elarion.Generators                 | Error    | Decorator AppliesTo predicate must be public
 ELPIPE002  | Elarion.Generators                 | Error    | Decorator AppliesTo predicate has an unsupported signature
 ELPIPE003  | Elarion.Abstractions.Resilience    | Error    | Domain-event consumer cannot be resilient
 ELPIPE004  | Elarion.Abstractions.Resilience    | Warning  | Retrying resilient command handler is not idempotent
 ELPIPE005  | Elarion.Generators                 | Error    | Invalid handler decorator
 ELPIPE006  | Elarion.Generators                 | Error    | Host-wide decorator carries generic constraints
 ELPIPE007  | Elarion.Generators                 | Error    | Host-wide decorator outside the host
 ELSG001    | Elarion.Generators                 | Error    | Hosted service scope must be singleton
 ELSG002    | Elarion.Generators                 | Error    | Invalid explicit service contract
 ELSG003    | Elarion.Generators                 | Error    | Generic services are not supported
 ELSG011    | Elarion.Generators                 | Error    | Singleton handler dependency must be singleton
 ELSG012    | Elarion.Generators                 | Error    | Singleton handler dependency lifetime cannot be verified
 ELSG013    | Elarion.Generators                 | Error    | Singleton handler cannot use a scope-dependent pipeline feature
 ELSG014    | Elarion.Generators                 | Error    | Contract-set type must be an interface or abstract class
 ELSG015    | Elarion.Generators                 | Warning  | Contract set has no implementations
 ELSG016    | Elarion.Generators                 | Error    | Duplicate contract-set declaration
 ELSG017    | Elarion.Generators                 | Error    | Generic contract-set implementations are not supported
 ELSG018    | Elarion.Generators                 | Warning  | Contract-set implementation also registers the contract through [Service]
 ELSG019    | Elarion.Generators                 | Error    | Invalid contract-set method
 ELSG020    | Elarion.Generators                 | Warning  | Injected [Service] class is not registered as itself
 ELACT001   | Elarion.Generators                 | Error    | Invalid [Actor] type
 ELACT002   | Elarion.Generators                 | Error    | Invalid actor method
 ELACT003   | Elarion.Generators                 | Warning  | Actor is not in any module
 ELACT004   | Elarion.Generators                 | Error    | Ambiguous actor key
 ELACT005   | Elarion.Generators                 | Error    | Invalid actor constructor
 ELACT006   | Elarion.Generators                 | Warning  | ConfigureAwait(false) inside a [Reentrant] actor
 ELACT008   | Elarion.Generators                 | Error    | Actor event-consumer key cannot be resolved
 ELACT009   | Elarion.Generators                 | Error    | Actor [ConsumeEvent] method must be public
 ELACT010   | Elarion.Generators                 | Error    | Actor [ConsumeEvent] method must take one integration event
 ELACT012   | Elarion.Generators                 | Error    | Invalid actor stream method
 ELACT013   | Elarion.Generators                 | Error    | Virtual-sharded actor must be keyed
 ELEVT001   | Elarion.Generators                 | Error    | Event consumer must be declared on a [Service] class
 ELEVT002   | Elarion.Generators                 | Error    | Invalid event consumer signature
 ELEVT003   | Elarion.Generators                 | Warning  | Event consumer is not in any module
 ELEVT005   | Elarion.Generators                 | Error    | Invalid handler-form event consumer
 ELEVT006   | Elarion.Generators                 | Error    | Event consumers have the same durable identity
 ELEVT007   | Elarion.Generators                 | Warning  | A setting of an event consumer has no effect
 ELEVT008   | Elarion.Generators                 | Error    | The name of an event consumer cannot be used
 ELMCP003   | Elarion.Mcp                        | Warning  | MCP customization is ignored when MCP does not carry the operation
 ELHTTP001  | Elarion.Http                       | Warning  | HTTP endpoint handler has no resolvable request/response shape
 ELHTTP002  | Elarion.Http                       | Warning  | Duplicate HTTP endpoint route
 ELHTTP003  | Elarion.Http                       | Warning  | HTTP endpoint handler is not in any module
 ELHTTP004  | Elarion.Http                       | Warning  | Cannot infer HTTP verb
 ELHTTP005  | Elarion.Http                       | Warning  | HTTP endpoint request member cannot be bound
 ELHTTP006  | Elarion.Http                       | Warning  | CustomizeEndpoint hook has an unusable shape
 ELHTTP007  | Elarion.Http                       | Error    | A streamed file response cannot be cached or replayed
 ELHTTP008  | Elarion.Http                       | Warning  | Route parameter is not bound to the request
 ELHTTP009  | Elarion.Http                       | Warning  | Two HTTP endpoints have one client name
 ELHTTP010  | Elarion.Http                       | Error    | [RequestLimits] names no limit
 ELHTTP011  | Elarion.Http                       | Warning  | [RequestLimits] is not enforced
 ELHTTP012  | Elarion.Http                       | Error    | Invalid HTTP API name
 ELHTTP013  | Elarion.Http                       | Warning  | [HttpApi] on a class without routes
 ELMOD001   | Elarion.Modules                    | Warning  | Multiple app modules share a namespace
 ELMOD002   | Elarion.Modules                    | Warning  | Cross-module reference to a module-internal type
 ELMOD003   | Elarion.Modules                    | Warning  | Referenced assembly advertises an unsupported Elarion manifest schema version
 ELMOD004   | Elarion.Modules                    | Warning  | [ModuleEndpoints] names an unknown module
 ELMOD005   | Elarion.Modules                    | Warning  | [ModuleEndpoints] class declares no endpoint hook
 ELMOD006   | Elarion.Modules                    | Error    | Duplicate [AppModule] name
 ELMOD007   | Elarion.Modules                    | Warning  | Entity has more than one registered [ResourceFilter]
 ELMOD009   | Elarion.Modules                    | Info     | Modules depend on each other
 ELMOD011   | Elarion.Modules                    | Warning  | A module's implementation assembly exports a type
 ELMOD012   | Elarion.Modules                    | Error    | A module depends on a module the application does not compose
 ELMOD013   | Elarion.Modules                    | Error    | A module part names a module the application does not compose
 ELMOD014   | Elarion.Modules                    | Warning  | [SwitchableModules] names a module the application does not compose
 ELMOD015   | Elarion.Modules                    | Error    | An assembly belongs to a module in more than one role
 ELMOD016   | Elarion.Modules                    | Error    | A port belongs to no module
 ELMOD017   | Elarion.Modules                    | Error    | A port is not public
 ELMOD018   | Elarion.Modules                    | Warning  | A module references another module's implementation
 ELMOD019   | Elarion.Modules                    | Error    | Two modules declare the same operation name
 ELMOD020   | Elarion.Modules                    | Error    | A module reads a private relation of another module
 ELMOD021   | Elarion.Modules                    | Error    | A module writes a relation of another module
 ELMOD022   | Elarion.Modules                    | Error    | A migration script names a relation of an optional source
 ELMOD023   | Elarion.Modules                    | Error    | Invalid read surface
 ELMOD024   | Elarion.Modules                    | Error    | A module reads a module the application does not compose
 ELMOD025   | Elarion.Modules                    | Error    | A referenced module reads a private relation of another module
 ELMOD026   | Elarion.Modules                    | Error    | Invalid [OptionalSource]
 ELMOD027   | Elarion.Modules                    | Error    | A module names a relation in a schema no module of the application owns
 ELMOD029   | Elarion.Modules                    | Warning  | A module's migration script declares SECURITY DEFINER
 ELMOD030   | Elarion.Modules                    | Warning  | A module names a relation without a schema that several schemas hold
 ELMOD031   | Elarion.Modules                    | Error    | A module's database parts are invalid
 ELMOD032   | Elarion.Modules                    | Warning  | A module writes an entity another module owns the writes of
 ELMOD033   | Elarion.Modules                    | Warning  | Code under no module writes an entity a module owns the writes of
 ELMOD034   | Elarion.Modules                    | Warning  | [WrittenBy] names no writer
 ELMOD035   | Elarion.Modules                    | Warning  | A module completes a relation name at run time
 ELMOD036   | Elarion.Modules                    | Error    | [OptInModules] names no opt-in module
 ELMOD037   | Elarion.Modules                    | Error    | A module cannot be opt-in
 ELAPI001   | Elarion.Modules                    | Error    | Module API interface must be partial
 ELAPI002   | Elarion.Modules                    | Error    | Module API interface must be top-level
 ELAPI003   | Elarion.Modules                    | Warning  | Module API interface is not in any module
 ELAPI004   | Elarion.Modules                    | Error    | Duplicate module API method
 ELRPC001   | Elarion.Operations                 | Warning  | RPC method handler is not in any module
 ELRPC002   | Elarion.Operations                 | Error    | An operation does not answer a Result
 ELRPC003   | Elarion.Operations                 | Warning  | Duplicate operation name across the handler bus
 ELRPC004   | Elarion.Operations                 | Error    | Response member is omitted from the wire contract
 ELRPC005   | Elarion.Operations                 | Error    | A transport that routes by name cannot carry this operation
 ELRPC006   | Elarion.Operations                 | Error    | Invalid request preset
 ELRPC007   | Elarion.Operations                 | Error    | Duplicate request preset name
 ELRPC008   | Elarion.Operations                 | Error    | Request preset of a handler that is not on the operation wire
 ELRPC009   | Elarion.Operations                 | Error    | Invalid client constants class
 ELRPC010   | Elarion.Operations                 | Error    | Client constant cannot be exported
 ELRPC011   | Elarion.Operations                 | Error    | Duplicate client constant name
 ELRPC012   | Elarion.Operations                 | Warning  | Handler declares more than one sort map
 ELRPC013   | Elarion.Operations                 | Error    | Invalid timeout client tag
 ELRATE001  | Elarion.Operations                 | Error    | [RateLimit] names no policy
 ELRATE002  | Elarion.Operations                 | Error    | Rate-limited operation response cannot represent failure
 ELERR001   | Elarion.Errors                     | Error    | Invalid error code
 ELERR002   | Elarion.Errors                     | Error    | Conflicting error declaration
 ELERR003   | Elarion.Errors                     | Error    | Decision options are not an enum
 ELERR004   | Elarion.Errors                     | Warning  | Upload error declared with another payload
 ELRES001   | Elarion.Abstractions.Resilience    | Error    | Invalid resilience policy
 ELRES002   | Elarion.Abstractions.Resilience    | Error    | Duplicate resilience policy name
 ELCACHE001 | Elarion.Abstractions.Caching       | Error    | Handler cannot be both cacheable and cache-invalidating
 ELCACHE002 | Elarion.Abstractions.Caching       | Error    | Handler cache tags are required
 ELCACHE003 | Elarion.Abstractions.Caching       | Error    | Handler cache tag is invalid
 ELCACHE004 | Elarion.Abstractions.Caching       | Error    | Handler cache duration is invalid
 ELCACHE005 | Elarion.Abstractions.Caching       | Error    | Event-consumer handler cannot be cacheable
 ELCACHE006 | Elarion.Abstractions.Caching       | Error    | Cache-key property type is not supported
 ELCACHE007 | Elarion.Abstractions.Caching       | Error    | Cache-key property does not exist
 ELAUTH001  | Elarion.Abstractions.Authorization | Error    | Authorized handler response cannot represent failure
 ELAUTH002  | Elarion.Abstractions.Authorization | Error    | RequireResource id path does not resolve
 ELAUTH003  | Elarion.Abstractions.Authorization | Error    | [VisibleWith] member is not nullable
 ELAUTH004  | Elarion.Abstractions.Authorization | Error    | Response member visible by permission cannot be hidden
 ELAUTH005  | Elarion.Abstractions.Authorization | Error    | [VisibleWith] permission cannot be read
 ELAUTH006  | Elarion.Abstractions.Authorization | Error    | [RequireResource] argument cannot be read
 ELAUTH007  | Elarion.Abstractions.Authorization | Error    | [RequirePermissionFor] member does not resolve
 ELAUTH008  | Elarion.Abstractions.Authorization | Error    | [RequirePermissionFor] member is not an enum
 ELAUTH009  | Elarion.Abstractions.Authorization | Error    | Enum value has no permission resource
 ELAUTH010  | Elarion.Abstractions.Authorization | Error    | Permission requirement argument cannot be read
 ELAUTH012  | Elarion.Abstractions.Authorization | Error    | Permission set lists a permission its module does not declare
 ELAUTH013  | Elarion.Abstractions.Authorization | Error    | Permission set is invalid
 ELAUTH014  | Elarion.Abstractions.Authorization | Warning  | Permission is in none of its module's permission sets
 ELAUTH015  | Elarion.Abstractions.Authorization | Warning  | Handler in a module requires a role
 ELAUTH016  | Elarion.Abstractions.Authorization | Error    | Permission name contains a colon
 ELAUTH019  | Elarion.Abstractions.Authorization | Error    | A statement about callers needs an operation
 ELAUTH020  | Elarion.Abstractions.Authorization | Error    | A resource rule contradicts an operation that admits everyone
 ELAUTH021  | Elarion.Abstractions.Authorization | Warning  | Code that serves a request takes the handler, not the way in
 ELAUTH022  | Elarion.Abstractions.Authorization | Error    | An event consumer cannot be an operation
 ELPOL001   | Elarion.Abstractions.Authorization | Error    | [AuthorizationPolicy] must be on an IAuthorizationPolicy
 ELPOL002   | Elarion.Abstractions.Authorization | Warning  | Authorization policy is not in any module
 ELPERM001  | Elarion.Abstractions.Authorization | Warning  | Authorization requirement is not in any module
 ELPERM002  | Elarion.Abstractions.Authorization | Warning  | Permission produces a duplicate typed accessor
 ELFEAT001  | Elarion.Abstractions.Features      | Error    | Feature-gated handler response cannot represent failure
 ELFEAT002  | Elarion.Abstractions.Features      | Warning  | FeatureGate declares no feature name
 ELFLAG001  | Elarion.Abstractions.Features      | Error    | Feature flag is used but not declared
 ELFLAG002  | Elarion.Abstractions.Features      | Error    | Feature flag is declared more than once
 ELFLAG003  | Elarion.Abstractions.Features      | Error    | Feature flag has no owner
 ELFLAG004  | Elarion.Abstractions.Features      | Error    | Feature flag is not declared under a module
 ELFLAG005  | Elarion.Abstractions.Features      | Error    | Feature flag declares a blank name
 ELFLAG006  | Elarion.Abstractions.Features      | Warning  | Feature flag registry accessor collision
 ELVAR001   | Elarion.Abstractions.Features      | Error    | Duplicate variant key
 ELVAR003   | Elarion.Abstractions.Features      | Warning  | Variant contract has no default implementation
 ELVAR004   | Elarion.Abstractions.Features      | Error    | Conflicting variant selector
 ELVAR005   | Elarion.Abstractions.Features      | Warning  | Variant service declares a blank feature
 ELVAR006   | Elarion.Abstractions.Features      | Error    | Generic variant implementation is not supported
 ELVAR007   | Elarion.Abstractions.Features      | Error    | Variant implementation must also be a [Service]
 ELVAR008   | Elarion.Abstractions.Features      | Error    | Variant contract mixes selection axes
 ELVAR009   | Elarion.Abstractions.Features      | Warning  | Variant service declares a blank configuration key
 ELVAR010   | Elarion.Abstractions.Features      | Warning  | Variant registry accessor collision
 ELVAR011   | Elarion.Abstractions.Features      | Error    | Variant attribute argument cannot be read
 ELVAL001   | Elarion.Abstractions.Validation    | Error    | Validated handler response cannot represent failure
 ELVAL002   | Elarion.Abstractions.Validation    | Error    | Validation attributes are not enforced without Elarion.Validation
 ELVAL003   | Elarion.Abstractions.Validation    | Warning  | Asynchronous request validation runs before the transaction
 ELVAL004   | Elarion.Abstractions.Validation    | Error    | Validation root is not in any module
 ELIDEM001  | Elarion.Abstractions.Idempotency   | Error    | Idempotent handler response cannot represent failure
 ELIDEM002  | Elarion.Abstractions.Idempotency   | Warning  | [Idempotent] handler is not a command
 ELIDEM003  | Elarion.Abstractions.Idempotency   | Error    | [Idempotent] retention is invalid
 ELIDEM004  | Elarion.Abstractions.Idempotency   | Warning  | Handler cannot be both idempotent and cacheable
 ELIDEM005  | Elarion.Abstractions.Idempotency   | Error    | [Idempotent] operation is blank
 ELIDEM006  | Elarion.Abstractions.Idempotency   | Error    | Handlers of one idempotent operation disagree
 ELINBX001  | Elarion.Abstractions.Messaging     | Warning  | [AllowDuplicates] handler is not an integration-event consumer
 ELPREV001  | Elarion.Abstractions.Previews      | Error    | Previewable command handler does not return a preview outcome
 ELUPL001   | Elarion.Abstractions               | Error    | Invalid [UploadLimits] declaration
 ELUPL002   | Elarion.Abstractions               | Error    | [UploadLimits] is not on a handler request
 ELCEV001   | Elarion.Abstractions.ClientEvents  | Warning  | Client event is not in any module
 ELCEV002   | Elarion.Abstractions.ClientEvents  | Error    | Duplicate client-event topic name
 ELCEV003   | Elarion.Abstractions.ClientEvents  | Warning  | Client events are not registered without Elarion.ClientEvents
 ELCEV004   | Elarion.Abstractions.ClientEvents  | Error    | A per-tenant client event cannot allow any resource
 ELREQ001   | Elarion.Abstractions.Requests      | Error    | Self-typed request marker must name the implementing type
 ELREQ002   | Elarion.Abstractions.Requests      | Warning  | Handler response does not match the request's self-typed marker
 ELREQ003   | Elarion.Abstractions.Requests      | Warning  | Stream handler item does not match the request's self-typed marker
 ELREQ004   | Elarion.Abstractions.Requests      | Warning  | A command whose handler answers a value is sent as one that answers nothing
 ELID001    | Elarion.Identifiers                | Warning  | Prefer Guid.CreateVersion7() over Guid.NewGuid()
 ELSDEF001  | Elarion.Abstractions.Settings      | Error    | Invalid setting definitions container
 ELSDEF002  | Elarion.Abstractions.Settings      | Error    | Invalid setting declaration
 ELSDEF003  | Elarion.Abstractions.Settings      | Error    | Invalid setting key
 ELSDEF004  | Elarion.Abstractions.Settings      | Error    | Duplicate setting key
 ELSDEF005  | Elarion.Abstractions.Settings      | Error    | Secret setting declares a default
 ELSDEF006  | Elarion.Abstractions.Settings      | Error    | Pinnable setting must allow the global scope
 ELSDEF007  | Elarion.Abstractions.Settings      | Error    | Invalid setting default
 ELSDEF008  | Elarion.Abstractions.Settings      | Error    | Invalid fallback configuration key
 ELSDEF009  | Elarion.Abstractions.Settings      | Error    | Setting default breaks a limit of the setting
 ELRPC014   | Elarion.Operations                 | Warning  | A written resource is read by no query
 ELRPC015   | Elarion.Operations                 | Warning  | [Reads] or [Writes] does not match the request kind
 ELRPC016   | Elarion.Operations                 | Error    | Handler request or response type is in no JSON context
 ELRPC017   | Elarion.Operations                 | Error    | Error case is not a declared error
 ELRPC018   | Elarion.Operations                 | Error    | Error case repeats another case of the result
 ELRPC019   | Elarion.Operations                 | Error    | Two error cases declare the same code
 ELRPC021   | Elarion.Operations                 | Error    | Error code declared as a case and with [ProducesError]
 ELRPC022   | Elarion.Operations                 | Error    | [ProducesError] on a module is not read
 ELRPC023   | Elarion.Operations                 | Warning  | Request member is required without the serializer requiring it
 ELRPC030   | Elarion.Operations                 | Error    | Shared JSON context cannot be contributed by a module
 ELRPC032   | Elarion.Operations                 | Error    | Switch over a result misses a case
 ELRPC034   | Elarion.Operations                 | Error    | Handler is resolved under a result it does not answer
 ELTX001    | Elarion.Generators                 | Error    | [Transaction] on a handler without a unit of work of its own
 ELTX002    | Elarion.Generators                 | Error    | [Transaction] lock timeout cannot be read
 ELTX003    | Elarion.Generators                 | Warning  | [Transaction] lock timeout has no effect under idempotency
 ELTX004    | Elarion.Generators                 | Error    | [Exclusive] on a handler without a unit of work of its own
 ELTX005    | Elarion.Generators                 | Error    | [Exclusive] scope cannot be used
 ELTX006    | Elarion.Generators                 | Error    | [Exclusive] key member is not a member of the request
 ELTX007    | Elarion.Generators                 | Error    | [Exclusive] key member cannot be a key
 ELTX008    | Elarion.Generators                 | Warning  | [Exclusive] scope names a member of the request
 ELTX009    | Elarion.Generators                 | Warning  | A lock in a handler without a unit of work of its own
 ELJOB001   | Elarion.Generators                 | Error    | Job name cannot be used
 ELJOB002   | Elarion.Generators                 | Error    | Two jobs share a name
 ELJOB003   | Elarion.Generators                 | Error    | [Job] is not on the handler of a command
 ELJOB004   | Elarion.Generators                 | Error    | The enqueued command's handler is no job
 ELJOB005   | Elarion.Generators                 | Error    | A job has no caller
 ELJOB006   | Elarion.Generators                 | Error    | [JobKey] cannot be used
 ELJOB007   | Elarion.Generators                 | Error    | WhenWaiting.Merge on a command that cannot merge
 ELJOB008   | Elarion.Generators                 | Error    | [Schedule] is not on a job's handler
 ELJOB009   | Elarion.Generators                 | Error    | Schedule cannot be used
 ELJOB010   | Elarion.Generators                 | Error    | A schedule's command cannot be created
 ELJOB011   | Elarion.Generators                 | Error    | [NodeTimer] cannot be used
 ELJOB012   | Elarion.Generators                 | Error    | A key does not name one waiting job
ELJOB013   | Elarion.Generators                 | Error    | The enqueue names a queue its job does not declare
 ELJOB014   | Elarion.Generators                 | Error    | A job's saved state has a type the build cannot know
 ELJOB015   | Elarion.Generators                 | Error    | MaxPostponed cannot be used
 ELTEN002   | Elarion.Generators                 | Error    | [AcrossTenants] cannot be used
 ELTEN003   | Elarion.Generators                 | Warning  | A job loops over the tenants
 ELDEV001   | Elarion.Generators                 | Error    | [DeviceKind] cannot be used
 ELWF001    | Elarion.Generators                 | Error    | Invalid workflow
 ELWF002    | Elarion.Generators                 | Error    | Two workflows share a name
 ELWF003    | Elarion.Generators                 | Error    | A workflow takes no constructor parameters
 ELWF004    | Elarion.Generators                 | Error    | A signal is a static readonly field of its workflow
 ELWF005    | Elarion.Generators                 | Error    | A signal's name cannot be used
 ELWF006    | Elarion.Generators                 | Error    | Two signals of a workflow share a name
 ELWF007    | Elarion.Generators                 | Error    | A workflow method reads a value a replay would not get again
 ELWF008    | Elarion.Generators                 | Error    | A workflow method awaits something that is not its run
 ELWF009    | Elarion.Generators                 | Error    | Two steps of a workflow share a name
 ELWF010    | Elarion.Generators                 | Error    | A step with a constant name inside a loop
 ELWF011    | Elarion.Generators                 | Error    | A step's name cannot be used
 ELWF012    | Elarion.Generators                 | Error    | A step, wait or delay inside using, try … finally or lock
 ELWF013    | Elarion.Generators                 | Error    | A step's request has no handler
 ELWF014    | Elarion.Generators                 | Error    | A scheduled workflow's input cannot be created
 ELDUR001   | Elarion.Generators                 | Error    | [DurableObject] cannot be used
 ELDUR002   | Elarion.Generators                 | Error    | A durable object's method cannot be called through its interface
 ELDUR003   | Elarion.Generators                 | Warning  | A durable object keeps nothing in its fields
 ELDUR004   | Elarion.Generators                 | Error    | A [ReadsOnly] method of a durable object changes it
 ELDUR005   | Elarion.Generators                 | Error    | A durable object sets an alarm without IDurableAlarm
 ELQUE001   | Elarion.Generators                 | Error    | Queue name cannot be used
 ELQUE002   | Elarion.Generators                 | Error    | Two handlers take the messages of one queue
 ELQUE003   | Elarion.Generators                 | Error    | The key, order or expiry of a queue cannot be used
 ELQUE004   | Elarion.Generators                 | Error    | [ConsumeQueue] cannot be used
 ELQUE005   | Elarion.Generators                 | Error    | A handler takes messages of no queue
 ELQUE006   | Elarion.Generators                 | Error    | [ConsumedOutside] cannot be used
 ELJRN001   | Elarion.Generators                 | Error    | [Journal] cannot be used
 ELJRN002   | Elarion.Generators                 | Error    | A type cannot be an entry of a journal
 ELJRN003   | Elarion.Generators                 | Error    | [ConsumeJournal] cannot be used
 ELJRN004   | Elarion.Generators                 | Error    | Two consumers of a journal share a name
 ELJRN005   | Elarion.Generators                 | Error    | A type that derives from a journal is no entry of it
 ELCALL001  | Elarion.Generators                 | Error    | [ClientCall] cannot be used
 ELCMD001   | Elarion.Generators                 | Error    | [ClientCommand] cannot be used
 ELWHK001   | Elarion.Abstractions.Webhooks      | Error    | Webhook event cannot be used
 ELWHK002   | Elarion.Abstractions.Webhooks      | Error    | Two webhook events share a name
 ELWHK003   | Elarion.Abstractions.Webhooks      | Warning  | Webhook event is not in any module
 ELWHK004   | Elarion.Abstractions.Webhooks      | Error    | A webhook event is a type of its own
 ELWHK010   | Elarion.Abstractions.Webhooks      | Error    | The name of a webhook receiver cannot be used
 ELWHK011   | Elarion.Abstractions.Webhooks      | Error    | Webhook receiver cannot be used
 ELWHK012   | Elarion.Abstractions.Webhooks      | Error    | The scheme of a webhook receiver cannot be used
 ELWHK013   | Elarion.Abstractions.Webhooks      | Warning  | Webhook receiver takes nothing
