using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Which contract types Elarion's generator writes JSON metadata for, and how (ADR-0149, stage two). Shared by
/// <see cref="ModuleDefaultServicesGenerator"/>, which emits the metadata, and <see cref="JsonContextCoverageAnalyzer"/>,
/// which counts a type it describes as covered, so the two cannot disagree.
/// </summary>
/// <remarks>
/// <para>
/// The roots of a module are the types the framework serializes for it: the request and response of each handler
/// (<c>Result&lt;T&gt;</c> unwrapped), the request and item of each stream handler, every
/// <c>IIntegrationEvent</c> and <c>IClientEvent</c> it declares, each entry type of its journals, the state behind each <c>IActorState&lt;T&gt;</c> an
/// actor of it takes, the state behind the <c>IDurableObjectContext&lt;TKey, TState&gt;</c> of each durable object of
/// it, the status and the configuration behind each <c>[DeviceKind]</c>, each <c>[DeviceCommand]</c> and
/// <c>[ClientCall]</c> and <c>[ClientCommand]</c> with its result, each <c>[SqlJson]</c> property of its <c>[SqlRecord]</c> types, and the value type of each
/// <c>SettingDefinition&lt;T&gt;</c> its <c>[SettingDefinitions]</c> containers declare, which the settings manager
/// stores as JSON. The module's contract assembly counts as its own (<see cref="ModuleMembership.ContractTypesOf"/>). A job's saved state is a root too: the <c>T</c> of each <c>IJobContext.SaveAsync&lt;T&gt;</c> and
/// <c>LoadAsync&lt;T&gt;</c> call written in the module (spec 0082). A call is in a method body, not a declaration, so
/// <see cref="RootsOf"/> does not see it: the generator finds the calls through a syntax provider and the coverage
/// analyzer through their operations, and both take the type from <see cref="JobStateType"/>.
/// </para>
/// <para>
/// A root is described when every type it reaches is: the shapes System.Text.Json's own generator describes the same
/// way, through the same <c>JsonMetadataServices</c> calls. A root that reaches a shape outside that set is not
/// described at all, and stays a hand-written context's to list; <see cref="Describe"/> says why.
/// </para>
/// <para>
/// A type a shared JSON context covers (ADR-0180) is left out of a module's closure, and the walk does not go past it:
/// its metadata comes from that context, which the module contributes instead. A shared context is announced by an
/// <c>[assembly: SharedJsonContext]</c> of a referenced assembly, or is this assembly's own generated shared metadata
/// (<c>[assembly: SharedJsonMetadata]</c>, <see cref="CoverOwnShared"/>).
/// </para>
/// </remarks>
internal sealed class JsonMetadataPlanner {
    public const string JsonMetadataServices = "System.Text.Json.Serialization.Metadata.JsonMetadataServices";

    /// <summary>The attribute that asks for an assembly's shared metadata (ADR-0180).</summary>
    public const string SharedJsonMetadataAttribute = "Elarion.Abstractions.Serialization.SharedJsonMetadataAttribute";

    /// <summary>The attribute that announces a shared JSON context (ADR-0180).</summary>
    public const string SharedJsonContextAttribute = "Elarion.Abstractions.Serialization.SharedJsonContextAttribute";

    private const string StjNamespace = "System.Text.Json.Serialization";

    private readonly Compilation _compilation;
    private readonly INamedTypeSymbol? _handler2;
    private readonly INamedTypeSymbol? _streamHandler2;
    private readonly INamedTypeSymbol? _result1;
    private readonly INamedTypeSymbol? _unit;
    private readonly INamedTypeSymbol? _integrationEvent;
    private readonly INamedTypeSymbol? _clientEvent;
    private readonly INamedTypeSymbol? _actorState1;
    private readonly INamedTypeSymbol? _sqlRecord;
    private readonly INamedTypeSymbol? _sqlJson;
    private readonly INamedTypeSymbol? _settingDefinitions;
    private readonly INamedTypeSymbol? _settingDefinition1;
    private readonly INamedTypeSymbol? _operationAttribute;
    private readonly INamedTypeSymbol? _jobAttribute;
    private readonly INamedTypeSymbol? _queueAttribute;
    private readonly INamedTypeSymbol? _consumedOutsideAttribute;
    private readonly INamedTypeSymbol? _journalAttribute;
    private readonly INamedTypeSymbol? _journalEntryAttribute;
    private readonly INamedTypeSymbol? _journalItem1;
    private readonly INamedTypeSymbol? _workflowAttribute;
    private readonly INamedTypeSymbol? _workflow1;
    private readonly INamedTypeSymbol? _signal1;
    private readonly INamedTypeSymbol? _durableObjectAttribute;
    private readonly INamedTypeSymbol? _durableContext2;
    private readonly INamedTypeSymbol? _deviceKindAttribute;
    private readonly INamedTypeSymbol? _deviceCommandAttribute;
    private readonly INamedTypeSymbol? _clientCallAttribute;
    private readonly INamedTypeSymbol? _clientCommandAttribute;
    private readonly INamedTypeSymbol? _converter;
    private readonly bool _hasUnsafeAccessor;
    private readonly Dictionary<ITypeSymbol, TypeShape> _shapes = new(SymbolEqualityComparer.Default);

    // The shared contexts' coverage: a type, and the fully qualified name of the context that describes it.
    private readonly Dictionary<ITypeSymbol, string> _shared = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IAssemblySymbol> _sharedRead = new(SymbolEqualityComparer.Default);

    private JsonMetadataPlanner(Compilation compilation) {
        _compilation = compilation;
        _handler2 = compilation.GetTypeByMetadataName("Elarion.Abstractions.IHandler`2");
        _streamHandler2 = compilation.GetTypeByMetadataName("Elarion.Abstractions.IStreamHandler`2");
        _result1 = compilation.GetTypeByMetadataName("Elarion.Abstractions.Result`1");
        _unit = compilation.GetTypeByMetadataName("Elarion.Abstractions.Unit");
        _integrationEvent = compilation.GetTypeByMetadataName("Elarion.Abstractions.Messaging.IIntegrationEvent");
        _clientEvent = compilation.GetTypeByMetadataName("Elarion.Abstractions.ClientEvents.IClientEvent");
        _actorState1 = compilation.GetTypeByMetadataName("Elarion.Actors.IActorState`1");
        _sqlRecord = compilation.GetTypeByMetadataName("Elarion.Sql.SqlRecordAttribute");
        _sqlJson = compilation.GetTypeByMetadataName("Elarion.Sql.SqlJsonAttribute");
        _settingDefinitions =
            compilation.GetTypeByMetadataName("Elarion.Abstractions.Settings.SettingDefinitionsAttribute");
        _settingDefinition1 = compilation.GetTypeByMetadataName("Elarion.Abstractions.Settings.SettingDefinition`1");
        _operationAttribute = compilation.GetTypeByMetadataName(OperationDefaults.OperationAttribute);
        _jobAttribute = compilation.GetTypeByMetadataName(HandlerRegistrationGenerator.JobAttributeMetadataName);
        _consumedOutsideAttribute = compilation.GetTypeByMetadataName(OutsideConsumerGenerator.AttributeMetadataName);
        _queueAttribute = compilation.GetTypeByMetadataName(HandlerRegistrationGenerator.QueueAttributeMetadataName);
        _journalAttribute = compilation.GetTypeByMetadataName(JournalRegistrationGenerator.JournalAttributeMetadataName);
        _journalEntryAttribute = compilation.GetTypeByMetadataName(JournalRegistrationGenerator.EntryAttributeMetadataName);
        _journalItem1 = compilation.GetTypeByMetadataName("Elarion.Abstractions.Journals.JournalItem`1");
        _workflowAttribute = compilation.GetTypeByMetadataName(WorkflowRegistrationGenerator.WorkflowAttributeMetadataName);
        _workflow1 = compilation.GetTypeByMetadataName(WorkflowRegistrationGenerator.WorkflowInterfaceMetadataName);
        _signal1 = compilation.GetTypeByMetadataName(WorkflowRegistrationGenerator.SignalMetadataName);
        _durableObjectAttribute =
            compilation.GetTypeByMetadataName(DurableObjectRegistrationGenerator.DurableObjectAttributeMetadataName);
        _durableContext2 = compilation.GetTypeByMetadataName(DurableObjectRegistrationGenerator.ContextMetadataName);
        _deviceKindAttribute = compilation.GetTypeByMetadataName(DeviceKindGenerator.DeviceKindAttributeMetadataName);
        _deviceCommandAttribute =
            compilation.GetTypeByMetadataName(DeviceCommandGenerator.DeviceCommandAttributeMetadataName);
        _clientCallAttribute = compilation.GetTypeByMetadataName(ClientCallGenerator.ClientCallAttributeMetadataName);
        _clientCommandAttribute =
            compilation.GetTypeByMetadataName(ClientCommandGenerator.ClientCommandAttributeMetadataName);
        _converter = compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonConverter");
        _hasUnsafeAccessor =
            compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.UnsafeAccessorAttribute") is not null;
    }

    /// <summary>A planner for <paramref name="compilation"/>, or <see langword="null"/> when it does not reference
    /// System.Text.Json's metadata services (no metadata can be written).</summary>
    public static JsonMetadataPlanner? Create(Compilation compilation) {
        return compilation.GetTypeByMetadataName(JsonMetadataServices) is null
            ? null
            : new JsonMetadataPlanner(compilation);
    }

    /// <summary>A type the framework serializes, where it comes from, and whether the build checks it.</summary>
    /// <param name="Type">The root type.</param>
    /// <param name="Role">What it is to the site: request, response, item, event, actor state, stored JSON, setting.</param>
    /// <param name="Site">The declaration a diagnostic about it is reported on.</param>
    /// <param name="Checked">Whether <c>ELRPC016</c> checks it: false for a handler dispatched in process only.</param>
    public sealed record Root(ITypeSymbol Type, string Role, ISymbol Site, bool Checked);

    /// <summary>The metadata name of the job context, whose <c>SaveAsync&lt;T&gt;</c> and <c>LoadAsync&lt;T&gt;</c> store
    /// and read a job's state as JSON (spec 0082).</summary>
    public const string JobContextMetadataName = "Elarion.Abstractions.Jobs.IJobContext";

    /// <summary>The role of a job's saved state, as <c>ELRPC016</c> names it.</summary>
    public const string JobStateRole = "job state";

    /// <summary>
    /// The state type a call of <c>IJobContext.SaveAsync&lt;T&gt;</c> or <c>LoadAsync&lt;T&gt;</c> stores or reads as
    /// JSON, its <c>T</c>, which may be a type parameter; <see langword="null"/> for any other call.
    /// </summary>
    /// <param name="method">The method a call binds to.</param>
    public static ITypeSymbol? JobStateType(IMethodSymbol method) {
        if (method is not { Name: "SaveAsync" or "LoadAsync", TypeArguments.Length: 1, ContainingType: { } owner }
            || owner.OriginalDefinition.ToDisplayString() != JobContextMetadataName)
            return null;

        return method.TypeArguments[0];
    }

    /// <summary>Whether <paramref name="type"/> is or contains a type parameter, so the build cannot know the type.</summary>
    public static bool IsOpen(ITypeSymbol type) {
        switch (type) {
            case ITypeParameterSymbol:
                return true;
            case IArrayTypeSymbol array:
                return IsOpen(array.ElementType);
            case INamedTypeSymbol named:
                for (var current = named; current is not null; current = current.ContainingType)
                    foreach (var argument in current.TypeArguments)
                        if (IsOpen(argument))
                            return true;
                return false;
            default:
                return false;
        }
    }

    /// <summary>The roots <paramref name="type"/> contributes to its module.</summary>
    public IEnumerable<Root> RootsOf(INamedTypeSymbol type) {
        if (type.IsGenericType && !type.IsUnboundGenericType && ContainsTypeParameter(type))
            yield break;

        if (type.TypeKind == TypeKind.Class && !type.IsAbstract) {
            var onTransport = IsOnATransport(type);
            // A job's command is stored as JSON (ADR-0221), so it is checked like a request on a transport; its response
            // is not kept.
            var stored = onTransport || (_jobAttribute is not null && HasAttribute(type, _jobAttribute));
            foreach (var contract in type.AllInterfaces) {
                if (Is(contract.OriginalDefinition, _handler2)) {
                    // A queue stores its messages one by one (ADR-0275), so a batch is no root, its message is.
                    var request = HandlerRegistrationGenerator.MessageOf(contract.TypeArguments[0]);
                    // The entries of a journal are roots where they are declared, and its own type may be abstract.
                    if (JournalRegistrationGenerator.JournalOf(request) is not null) continue;

                    var queued = _queueAttribute is not null && request is INamedTypeSymbol message && HasAttribute(message, _queueAttribute);
                    yield return new Root(request, "request", type, stored || queued);
                    if (UnwrapResponse(contract.TypeArguments[1]) is { } response)
                        yield return new Root(response, "response", type, onTransport);
                    // A declared error travels as the data of its AppError (ADR-0170).
                    if (ErrorUnionShape.TryRead(contract.TypeArguments[1], out _, out var cases))
                        foreach (var declared in cases)
                            if (!ErrorUnionShape.IsAppError(declared))
                                yield return new Root(declared, "declared error", type, onTransport);
                } else if (Is(contract.OriginalDefinition, _streamHandler2)) {
                    yield return new Root(contract.TypeArguments[0], "request", type, onTransport);
                    // A stream of a journal writes the value of each item (ADR-0275), and its number as the event's id.
                    var item = contract.TypeArguments[1];
                    yield return new Root(item is INamedTypeSymbol { TypeArguments.Length: 1 } numbered && Is(numbered.OriginalDefinition, _journalItem1)
                        ? numbered.TypeArguments[0]
                        : item, "item", type, onTransport);
                }
            }

            // A workflow's input is stored as JSON with its run (spec 0083), so it is checked like a job's command. The
            // answers of its steps are the responses of their handlers, roots of the handlers' own modules.
            if (_workflowAttribute is not null && _workflow1 is not null && HasAttribute(type, _workflowAttribute)) {
                foreach (var contract in type.AllInterfaces)
                    if (Is(contract.OriginalDefinition, _workflow1))
                        yield return new Root(contract.TypeArguments[0], "workflow input", type, true);

                // A signal's value is stored as JSON until a wait of a run answers it (FR-017), so it is checked too.
                if (_signal1 is not null)
                    foreach (var member in type.GetMembers())
                        if (member is IFieldSymbol { IsStatic: true, Type: INamedTypeSymbol { TypeArguments.Length: 1 } signal } field
                            && Is(signal.OriginalDefinition, _signal1))
                            yield return new Root(signal.TypeArguments[0], "signal value", field, true);
            }

            // What a device of the kind reports is stored as JSON (spec 0120), so it is checked like the state of an actor.
            if (_deviceKindAttribute is not null && HasAttribute(type, _deviceKindAttribute))
                foreach (var contract in type.AllInterfaces)
                    if (DeviceKindGenerator.IsKindInterface(contract))
                        yield return new Root(contract.TypeArguments[0], "device status", type, true);
                    else if (DeviceKindGenerator.IsConfiguredBy(contract)
                             && DeviceKindGenerator.ConfigurationOf(contract) is { } configuration)
                        yield return new Root(configuration, "device configuration", type, true);

            // Its arguments are stored and sent as JSON, and its result is read from it (spec 0121).
            if (_deviceCommandAttribute is not null && HasAttribute(type, _deviceCommandAttribute)) {
                yield return new Root(type, "device command", type, true);
                foreach (var contract in type.AllInterfaces)
                    if (DeviceCommandGenerator.IsCommandInterface(contract, 2))
                        yield return new Root(contract.TypeArguments[1], "device command result", type, true);
            }

            // Both cross the wire, and the database when the client is connected to another node (spec 0133).
            if (_clientCallAttribute is not null && HasAttribute(type, _clientCallAttribute)) {
                yield return new Root(type, "client call", type, true);
                foreach (var contract in type.AllInterfaces)
                    if (ClientCallGenerator.IsCallInterface(contract) && !ClientCallGenerator.IsUnit(contract.TypeArguments[0]))
                        yield return new Root(contract.TypeArguments[0], "client call result", type, true);
            }

            // Its arguments are stored and sent as JSON, and its result is read from it (spec 0144).
            if (_clientCommandAttribute is not null && HasAttribute(type, _clientCommandAttribute)) {
                yield return new Root(type, "client command", type, true);
                foreach (var contract in type.AllInterfaces)
                    if (contract.Arity == 1 && ClientCommandGenerator.IsCommandInterface(contract))
                        yield return new Root(contract.TypeArguments[0], "client command result", type, true);
            }

            foreach (var constructor in type.InstanceConstructors)
                foreach (var parameter in constructor.Parameters)
                    if (parameter.Type is INamedTypeSymbol { TypeArguments.Length: 1 } state
                        && Is(state.OriginalDefinition, _actorState1))
                        yield return new Root(state.TypeArguments[0], "actor state", type, true);

            // A durable object's state is stored as JSON between its calls (spec 0074), so it is checked like an actor's.
            if (_durableObjectAttribute is not null && _durableContext2 is not null && HasAttribute(type, _durableObjectAttribute))
                foreach (var constructor in type.InstanceConstructors)
                    foreach (var parameter in constructor.Parameters)
                        if (parameter.Type is INamedTypeSymbol { TypeArguments.Length: 2 } context
                            && Is(context.OriginalDefinition, _durableContext2))
                            yield return new Root(context.TypeArguments[1], "durable object state", type, true);
        }

        if (type.TypeKind is TypeKind.Class or TypeKind.Struct && !type.IsAbstract) {
            foreach (var contract in type.AllInterfaces)
                if (Is(contract, _integrationEvent) || Is(contract, _clientEvent)) {
                    yield return new Root(type, "event", type, true);
                    break;
                }
        }

        // What a journal stores (ADR-0275): each of its entry types, and its own when it is an entry itself.
        if (type is { TypeKind: TypeKind.Class, IsAbstract: false } && _journalAttribute is not null && _journalEntryAttribute is not null
            && (HasAttribute(type, _journalEntryAttribute) || HasAttribute(type, _journalAttribute)))
            yield return new Root(type, "journal entry", type, true);

        // The message of a consumer outside the application has no handler whose request it is (ADR-0291).
        if (type is { TypeKind: TypeKind.Class, IsAbstract: false } && _consumedOutsideAttribute is not null
            && HasAttribute(type, _consumedOutsideAttribute))
            yield return new Root(type, "queue message", type, true);

        if (_sqlRecord is not null && _sqlJson is not null && HasAttribute(type, _sqlRecord))
            foreach (var member in type.GetMembers())
                if (member is IPropertySymbol { IsStatic: false } property && HasAttribute(property, _sqlJson))
                    yield return new Root(property.Type, "stored JSON", property, true);

        // A setting's value is stored as JSON by the settings manager, on whichever host composes the module. Not
        // checked (ELRPC016): a value type the generator does not describe may come from the host's context, as before.
        if (_settingDefinitions is not null && _settingDefinition1 is not null && HasAttribute(type, _settingDefinitions))
            foreach (var member in type.GetMembers()) {
                var declared = member switch {
                    IPropertySymbol { IsStatic: true } property => property.Type,
                    IFieldSymbol { IsStatic: true, IsImplicitlyDeclared: false } field => field.Type,
                    _ => null,
                };
                if (declared is INamedTypeSymbol { TypeArguments.Length: 1 } definition
                    && Is(definition.OriginalDefinition, _settingDefinition1))
                    yield return new Root(definition.TypeArguments[0], "setting", member, false);
            }
    }

    private ITypeSymbol? UnwrapResponse(ITypeSymbol response) {
        if (response is INamedTypeSymbol { TypeArguments.Length: 1 } result && Is(result.OriginalDefinition, _result1))
            response = result.TypeArguments[0];
        else if (ErrorUnionShape.TryRead(response, out var value, out _))
            response = value;
        else if (response.ToDisplayString() == "Elarion.Abstractions.Result")
            return null;

        return Is(response, _unit) ? null : response;
    }

    // On a transport that routes by name, which serializes it with the module's context: not an operation on none of
    // them (OperationTransports.None), nor one they cannot carry (a streamed file, a stream), by the generators' rule.
    private bool IsOnATransport(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes())
            if (Is(attribute.AttributeClass, _operationAttribute))
                return RpcMethodEmission.CarriedTransports(attribute, type) != 0;

        return false;
    }

    /// <summary>
    /// Collects <paramref name="root"/> and every type it reaches into <paramref name="closure"/> when all of them can
    /// be described, and returns <see langword="null"/>; otherwise leaves <paramref name="closure"/> unchanged and
    /// returns why not.
    /// </summary>
    /// <param name="root">The root to describe.</param>
    /// <param name="closure">The types described so far, which the root's closure is added to.</param>
    /// <param name="shared">Receives the shared contexts that cover a type the root reaches, which the closure then
    /// leaves out; <see langword="null"/> describes every type the root reaches, shared or not.</param>
    public string? Describe(ITypeSymbol root, ISet<ITypeSymbol> closure, ISet<string>? shared = null) {
        var found = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var covered = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var contexts = new List<string>();
        var pending = new Stack<ITypeSymbol>();
        pending.Push(Normalize(root));
        while (pending.Count > 0) {
            var type = pending.Pop();
            if (closure.Contains(type) || !found.Add(type))
                continue;

            if (shared is not null && SharedContextOf(type) is { } context) {
                covered.Add(type);
                contexts.Add(context);
                continue;
            }

            var shape = ShapeOf(type);
            if (shape.Reason is not null)
                return shape.Reason;

            foreach (var dependency in shape.Dependencies)
                pending.Push(Normalize(dependency));
        }

        foreach (var type in found)
            if (!covered.Contains(type))
                closure.Add(type);
        foreach (var context in contexts)
            shared!.Add(context);
        return null;
    }

    /// <summary>
    /// The roots of this assembly's shared metadata when it asks for it (<c>[assembly: SharedJsonMetadata]</c>) and holds
    /// no module, so it cannot see the modules that will reach its types (ADR-0180, as amended by ADR-0187): every type
    /// declared under no module, nested types included, that can be a contract (<see cref="CanBeAContract"/>). An
    /// assembly with modules takes the types they reach instead (<see cref="ReachedSharedRoots"/>). Empty when the
    /// assembly does not ask.
    /// </summary>
    public IEnumerable<INamedTypeSymbol> SharedRoots(Func<INamedTypeSymbol, bool> isUnderAModule) {
        if (!AsksForSharedMetadata(_compilation.Assembly))
            yield break;

        foreach (var type in JsonMetadataEmitter.AllTypes(_compilation.Assembly.GlobalNamespace))
            if (!isUnderAModule(type) && CanBeAContract(type))
                yield return type;
    }

    /// <summary>
    /// The roots of this assembly's shared metadata when it asks for it and holds modules (ADR-0187): every type the
    /// modules' roots reach that the assembly declares under no module, nested types included, and whose definition is
    /// not generic. Computed in this compilation, so it is what the modules serialize and nothing else: an entity, a
    /// configuration class or a service under no module is no root unless a module's contract reaches it. A root
    /// whose closure cannot be described contributes nothing, as in the module's own metadata.
    /// </summary>
    /// <param name="moduleRoots">The roots of the assembly's modules (<see cref="RootsOf"/>).</param>
    /// <param name="isUnderAModule">Whether a type belongs to a module of the assembly.</param>
    public IEnumerable<INamedTypeSymbol> ReachedSharedRoots(
        IEnumerable<ITypeSymbol> moduleRoots, Func<INamedTypeSymbol, bool> isUnderAModule) {
        if (!AsksForSharedMetadata(_compilation.Assembly))
            yield break;

        // The walk stops at a type another assembly's shared context covers: that context describes it and what it
        // reaches. Nothing of this assembly is counted as covered yet, so its own types are walked through.
        var reached = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var contexts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in moduleRoots)
            Describe(root, reached, contexts);

        foreach (var type in reached)
            if (type is INamedTypeSymbol { IsGenericType: false } named
                && SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, _compilation.Assembly)
                && !isUnderAModule(named))
                yield return named;
    }

    /// <summary>
    /// Whether a type of an assembly without modules can be one of its shared roots (ADR-0187): a public (along its
    /// containing types), non-generic, non-static enum, or a class (a record included) that
    /// <list type="bullet">
    /// <item>is not generated (declared only in generated files, or marked <c>[GeneratedCode]</c> or
    /// <c>[CompilerGenerated]</c>);</item>
    /// <item>derives from no type of a <c>System</c> or <c>Microsoft</c> namespace but <c>object</c>, which leaves out
    /// attributes, exceptions, converters, JSON contexts and an EF Core <c>DbContext</c>;</item>
    /// <item>implements no interface of a <c>Microsoft</c> namespace, which leaves out an EF Core
    /// <c>IEntityTypeConfiguration&lt;T&gt;</c>, a design-time factory, a hosted service or an options setup;</item>
    /// <item>has a public instance property, its own or inherited, or declares derived types with
    /// <c>[JsonDerivedType]</c>, which leaves out services, handlers and other classes that hold no data.</item>
    /// </list>
    /// </summary>
    public static bool CanBeAContract(INamedTypeSymbol type) {
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Enum) || type.IsGenericType || type.IsStatic
            || type.IsImplicitlyDeclared || !IsPublic(type) || IsGenerated(type))
            return false;

        if (type.TypeKind == TypeKind.Enum)
            return true;

        for (var current = type.BaseType;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
            if (IsSystemType(current))
                return false;

        foreach (var contract in type.AllInterfaces)
            if (IsMicrosoftType(contract))
                return false;

        if (type.GetAttributes().Any(static a => StjAttributeName(a) == "JsonDerivedTypeAttribute"))
            return true;

        for (var current = type;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
            foreach (var member in current.GetMembers())
                if (member is IPropertySymbol {
                        IsStatic: false, IsIndexer: false, DeclaredAccessibility: Accessibility.Public
                    } property
                    && !(property.Name == "EqualityContract" && current.IsRecord))
                    return true;

        return false;
    }

    /// <summary>Whether <paramref name="assembly"/> asks for shared metadata.</summary>
    public static bool AsksForSharedMetadata(IAssemblySymbol assembly) {
        foreach (var attribute in assembly.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == SharedJsonMetadataAttribute)
                return true;
        return false;
    }

    /// <summary>
    /// Records this assembly's own shared metadata, <paramref name="contextFqn"/>, as covering the types of
    /// <paramref name="closure"/> it announces (<see cref="AnnouncedTypes"/>), so the modules of this assembly leave
    /// them out as the modules of a referencing assembly will.
    /// </summary>
    public void CoverOwnShared(IEnumerable<ITypeSymbol> closure, string contextFqn) {
        foreach (var type in AnnouncedTypes(closure, _compilation.Assembly))
            if (!_shared.ContainsKey(type))
                _shared[type] = contextFqn;
    }

    /// <summary>
    /// The types of <paramref name="types"/> a shared context of <paramref name="assembly"/> announces as covered: a type
    /// declared in the assembly, or an array, collection or nullable of one (<c>List&lt;Run&gt;</c>, <c>Kind?</c>). A
    /// primitive or a list of strings stays every module's own, so a module that reaches only those depends on no
    /// shared context.
    /// </summary>
    public static IEnumerable<ITypeSymbol> AnnouncedTypes(IEnumerable<ITypeSymbol> types, IAssemblySymbol assembly) {
        foreach (var type in types)
            if (Mentions(type, assembly))
                yield return Normalize(type);
    }

    /// <summary>The fully qualified name of the shared context that covers <paramref name="type"/>, or
    /// <see langword="null"/>.</summary>
    public string? SharedContextOf(ITypeSymbol type) {
        type = Normalize(type);
        foreach (var assembly in AssembliesOf(type))
            if (!SymbolEqualityComparer.Default.Equals(assembly, _compilation.Assembly) && _sharedRead.Add(assembly))
                ReadSharedContexts(assembly);

        return _shared.TryGetValue(type, out var context) ? context : null;
    }

    private void ReadSharedContexts(IAssemblySymbol assembly) {
        foreach (var attribute in assembly.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != SharedJsonContextAttribute
                || attribute.ConstructorArguments.Length != 2
                || attribute.ConstructorArguments[0].Value is not INamedTypeSymbol context
                || !IsUsableSharedContext(context))
                continue;

            var listed = new List<ITypeSymbol>();
            if (attribute.ConstructorArguments[1].Kind == TypedConstantKind.Array)
                foreach (var value in attribute.ConstructorArguments[1].Values)
                    if (value.Value is ITypeSymbol type)
                        listed.Add(type);

            foreach (var serializable in context.GetAttributes())
                if (serializable.AttributeClass?.ToDisplayString() == JsonContextDiscovery.JsonSerializableAttribute
                    && serializable.ConstructorArguments.Length > 0
                    && serializable.ConstructorArguments[0].Value is ITypeSymbol type)
                    listed.Add(type);

            var fqn = context.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            foreach (var type in AnnouncedTypes(listed, assembly))
                if (!_shared.ContainsKey(type))
                    _shared[type] = fqn;
        }
    }

    /// <summary>
    /// Whether a module of another assembly can contribute <paramref name="context"/>: a public, non-generic,
    /// non-abstract <c>JsonSerializerContext</c> (public along its containing types) with a public static
    /// <c>Default</c>.
    /// </summary>
    public static bool IsUsableSharedContext(INamedTypeSymbol context) {
        if (context.TypeKind != TypeKind.Class || context.IsAbstract || !IsPublic(context))
            return false;

        for (var current = context; current is not null; current = current.ContainingType)
            if (current.IsGenericType)
                return false;

        var derives = false;
        for (var current = context.BaseType; current is not null; current = current.BaseType)
            if (current.ToDisplayString() == JsonContextDiscovery.JsonSerializerContext)
                derives = true;

        return derives && context.GetMembers("Default").Any(static m =>
            m is IPropertySymbol { IsStatic: true, DeclaredAccessibility: Accessibility.Public, GetMethod: not null });
    }

    // A type only generated code declares: the analyzer sees generator output, the generator does not, and both must
    // find the same roots.
    // A [GeneratedCode] or [CompilerGenerated] type is generated wherever its file lies.
    internal static bool IsGenerated(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() is "System.CodeDom.Compiler.GeneratedCodeAttribute"
                or "System.Runtime.CompilerServices.CompilerGeneratedAttribute")
                return true;

        foreach (var reference in type.DeclaringSyntaxReferences)
            if (!reference.SyntaxTree.FilePath.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase))
                return false;
        return type.DeclaringSyntaxReferences.Length > 0;
    }

    private static bool IsPublic(INamedTypeSymbol type) {
        for (var current = type; current is not null; current = current.ContainingType)
            if (current.DeclaredAccessibility != Accessibility.Public)
                return false;
        return true;
    }

    private static bool Mentions(ITypeSymbol type, IAssemblySymbol assembly) {
        switch (type) {
            case IArrayTypeSymbol array:
                return Mentions(array.ElementType, assembly);
            case INamedTypeSymbol named:
                if (SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, assembly))
                    return true;
                foreach (var argument in named.TypeArguments)
                    if (Mentions(argument, assembly))
                        return true;
                return false;
            default:
                return false;
        }
    }

    private static IEnumerable<IAssemblySymbol> AssembliesOf(ITypeSymbol type) {
        switch (type) {
            case IArrayTypeSymbol array:
                foreach (var assembly in AssembliesOf(array.ElementType))
                    yield return assembly;
                break;
            case INamedTypeSymbol named:
                if (named.ContainingAssembly is { } own)
                    yield return own;
                foreach (var argument in named.TypeArguments)
                    foreach (var assembly in AssembliesOf(argument))
                        yield return assembly;
                break;
        }
    }

    /// <summary>The shape of one type, without the types it reaches.</summary>
    public TypeShape ShapeOf(ITypeSymbol type) {
        type = Normalize(type);
        if (!_shapes.TryGetValue(type, out var shape)) {
            shape = Classify(type);
            _shapes[type] = shape;
        }

        return shape;
    }

    // Reference types are described once whatever their annotation; typeof() drops it anyway.
    private static ITypeSymbol Normalize(ITypeSymbol type) {
        return type.IsReferenceType ? type.WithNullableAnnotation(NullableAnnotation.NotAnnotated) : type;
    }

    private TypeShape Classify(ITypeSymbol type) {
        var display = type.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);
        if (type is ITypeParameterSymbol || ContainsTypeParameter(type))
            return TypeShape.Unsupported(type, $"'{display}' is open generic");

        if (type is IArrayTypeSymbol array) {
            if (array.Rank != 1)
                return TypeShape.Unsupported(type, $"'{display}' is a multidimensional array");
            if (array.ElementType.SpecialType == SpecialType.System_Byte)
                return TypeShape.Value(type, "ByteArrayConverter");
            return TypeShape.Collection(type, "CreateArrayInfo", null, array.ElementType, null);
        }

        if (type is not INamedTypeSymbol named)
            return TypeShape.Unsupported(type, $"'{display}' is not a class, struct or enum");

        if (named.IsRefLikeType)
            return TypeShape.Unsupported(type, $"'{display}' is a ref struct");

        if (!IsAccessible(named))
            return TypeShape.Unsupported(type, $"'{display}' is not accessible from the module's generated code");

        if (PrimitiveConverter(named) is { } converter)
            return TypeShape.Value(type, converter);

        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return TypeShape.Nullable(type, named.TypeArguments[0]);

        if (ConverterAttribute(named) is { } typeConverter)
            return ConverterShape(named, typeConverter, display);

        if (named.TypeKind == TypeKind.Enum)
            return TypeShape.Enum(type);

        if (CollectionShape(named) is { } collection)
            return collection;

        if (IsSystemType(named))
            return TypeShape.Unsupported(
                type, $"'{display}' is a framework type Elarion's generator does not describe");

        return ObjectShape(named, display);
    }

    private TypeShape ConverterShape(INamedTypeSymbol type, INamedTypeSymbol converter, string display) {
        return IsCreatableConverter(converter)
            ? TypeShape.ForConverter(type, converter)
            : TypeShape.Unsupported(
                type, $"'{display}' names a converter without an accessible parameterless constructor");
    }

    private TypeShape ObjectShape(INamedTypeSymbol type, string display) {
        if (type.TypeKind == TypeKind.Struct)
            return TypeShape.Unsupported(type, $"'{display}' is a struct");
        if (type.TypeKind != TypeKind.Class)
            return TypeShape.Unsupported(type, $"'{display}' is an {type.TypeKind.ToString().ToLowerInvariant()}");
        if (type.IsStatic)
            return TypeShape.Unsupported(type, $"'{display}' is static");

        var dependencies = new List<ITypeSymbol>();
        string? numberHandling = null;
        Polymorphism? polymorphism = null;
        foreach (var attribute in type.GetAttributes()) {
            var name = StjAttributeName(attribute);
            switch (name) {
                case null:
                    continue;
                case "JsonNumberHandlingAttribute":
                    numberHandling = EnumValue(attribute, 0, "JsonNumberHandling");
                    continue;
                case "JsonPolymorphicAttribute":
                    polymorphism ??= new Polymorphism();
                    foreach (var argument in attribute.NamedArguments)
                        polymorphism.Settings.Add(argument.Key switch {
                            "TypeDiscriminatorPropertyName" => (argument.Key, Literal(argument.Value)),
                            "IgnoreUnrecognizedTypeDiscriminators" => (argument.Key, Literal(argument.Value)),
                            "UnknownDerivedTypeHandling" =>
                                (argument.Key, EnumLiteral("JsonUnknownDerivedTypeHandling", argument.Value)),
                            _ => (argument.Key, string.Empty),
                        });
                    continue;
                case "JsonDerivedTypeAttribute":
                    polymorphism ??= new Polymorphism();
                    if (attribute.ConstructorArguments.Length == 0
                        || attribute.ConstructorArguments[0].Value is not ITypeSymbol derived)
                        return TypeShape.Unsupported(type, $"'{display}' has a [JsonDerivedType] without a type");
                    var discriminator = attribute.ConstructorArguments.Length > 1
                        ? Literal(attribute.ConstructorArguments[1])
                        : null;
                    polymorphism.Derived.Add((derived, discriminator));
                    dependencies.Add(derived);
                    continue;
                default:
                    return TypeShape.Unsupported(type, $"'{display}' has [{name.Substring(0, name.Length - 9)}]");
            }
        }

        if (polymorphism is not null)
            foreach (var setting in polymorphism.Settings)
                if (setting.Value.Length == 0)
                    return TypeShape.Unsupported(type, $"'{display}' sets {setting.Key} on [JsonPolymorphic]");

        if (type.IsAbstract && polymorphism is null)
            return TypeShape.Unsupported(type, $"'{display}' is abstract and declares no derived types");

        var properties = new List<PropertyShape>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType) {
            if (current.IsGenericType && UndescribableGeneric(current) is { } generic)
                return TypeShape.Unsupported(type, generic);

            foreach (var member in current.GetMembers()) {
                if (member.IsStatic || member.IsImplicitlyDeclared && member is IFieldSymbol)
                    continue;

                if (member is IFieldSymbol field) {
                    if (field.DeclaredAccessibility == Accessibility.Public || HasStjAttribute(field, "JsonIncludeAttribute"))
                        return TypeShape.Unsupported(type, $"'{display}' has the field '{field.Name}'");
                    continue;
                }

                if (member is not IPropertySymbol { IsIndexer: false } property || !names.Add(property.Name))
                    continue;

                var include = HasStjAttribute(property, "JsonIncludeAttribute");

                // A type read from another assembly shows no non-public accessor, so what [JsonInclude] includes
                // cannot be seen.
                if (include && !current.Locations.Any(static l => l.IsInSource))
                    return TypeShape.Unsupported(
                        type, $"'{display}'.{property.Name} has [JsonInclude] and is declared in another assembly");

                if (property.DeclaredAccessibility != Accessibility.Public) {
                    if (include)
                        return TypeShape.Unsupported(type, $"'{display}' includes the non-public '{property.Name}'");
                    names.Remove(property.Name);
                    continue;
                }

                if (property.Name == "EqualityContract" && type.IsRecord)
                    continue;

                if (property.ReturnsByRef || property.ReturnsByRefReadonly || property.Type.IsRefLikeType)
                    return TypeShape.Unsupported(type, $"'{display}' has the ref property '{property.Name}'");

                var described = DescribeProperty(type, current, property, include, out var reason);
                if (described is null)
                    return TypeShape.Unsupported(type, $"'{display}'.{property.Name}: {reason}");

                properties.Add(described);
                if (described.Ignored is false && described.ConverterFqn is null)
                    dependencies.Add(property.Type);
            }
        }

        var shape = new ObjectShapeData(type, properties, numberHandling, polymorphism);
        if (!type.IsAbstract) {
            var reason = ChooseConstructor(type, shape);
            if (reason is not null)
                return TypeShape.Unsupported(type, $"'{display}': {reason}");
        }

        foreach (var property in properties)
            if (property.NeedsAccessor && !_hasUnsafeAccessor)
                return TypeShape.Unsupported(type, $"'{display}'.{property.Name} needs an UnsafeAccessor");

        return TypeShape.ForObject(type, shape, dependencies);
    }

    // A closed generic type is described like any other (ADR-0149), but for two shapes the generated code cannot hold.
    private static string? UndescribableGeneric(INamedTypeSymbol type) {
        // Node<T> with a Node<List<T>> member reaches a new type at every step, so its closure has no end.
        if (ArgumentDepth(type) > MaxArgumentDepth)
            return $"'{type.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)}' "
                   + "reaches itself with ever deeper type arguments";

        // The class that holds the setters repeats the definition's type parameters, whose names must then differ.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parameter in TypeParametersOf(type))
            if (!names.Add(parameter.Name))
                return $"'{type.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)}' "
                       + $"declares the type parameter '{parameter.Name}' twice";
        return null;
    }

    // Deeper than a contract nests, and low enough that a type which doubles at every level stops early.
    private const int MaxArgumentDepth = 8;

    private static int ArgumentDepth(ITypeSymbol type) {
        switch (type) {
            case IArrayTypeSymbol array:
                return ArgumentDepth(array.ElementType);
            case INamedTypeSymbol named:
                var deepest = 0;
                for (var current = named; current is not null; current = current.ContainingType)
                    foreach (var argument in current.TypeArguments)
                        deepest = Math.Max(deepest, 1 + ArgumentDepth(argument));
                return deepest;
            default:
                return 0;
        }
    }

    /// <summary>The type parameters of a type's definition, those of the types that contain it first.</summary>
    public static IReadOnlyList<ITypeParameterSymbol> TypeParametersOf(INamedTypeSymbol type) {
        var parameters = new List<ITypeParameterSymbol>();
        for (var current = type.OriginalDefinition; current is not null; current = current.ContainingType)
            parameters.InsertRange(0, current.TypeParameters);
        return parameters;
    }

    /// <summary>The type arguments of a closed type, in the order of <see cref="TypeParametersOf"/>.</summary>
    public static IReadOnlyList<ITypeSymbol> TypeArgumentsOf(INamedTypeSymbol type) {
        var arguments = new List<ITypeSymbol>();
        for (var current = type; current is not null; current = current.ContainingType)
            arguments.InsertRange(0, current.TypeArguments);
        return arguments;
    }

    private PropertyShape? DescribeProperty(
        INamedTypeSymbol type, INamedTypeSymbol declaring, IPropertySymbol property, bool include, out string? reason) {
        reason = null;
        string? jsonName = null;
        string? ignore = null;
        string? numberHandling = null;
        int? order = null;
        var required = property.IsRequired;
        INamedTypeSymbol? converter = null;
        foreach (var attribute in property.GetAttributes()) {
            switch (StjAttributeName(attribute)) {
                case null:
                case "JsonIncludeAttribute":
                    continue;
                case "JsonPropertyNameAttribute":
                    jsonName = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
                    continue;
                case "JsonIgnoreAttribute":
                    ignore = "global::System.Text.Json.Serialization.JsonIgnoreCondition.Always";
                    foreach (var argument in attribute.NamedArguments)
                        if (argument.Key == "Condition")
                            ignore = EnumLiteral("JsonIgnoreCondition", argument.Value);
                    continue;
                case "JsonRequiredAttribute":
                    required = true;
                    continue;
                case "JsonPropertyOrderAttribute":
                    order = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as int? : null;
                    continue;
                case "JsonNumberHandlingAttribute":
                    numberHandling = EnumValue(attribute, 0, "JsonNumberHandling");
                    continue;
                case "JsonConverterAttribute":
                    if (attribute.ConstructorArguments.Length == 0
                        || attribute.ConstructorArguments[0].Value is not INamedTypeSymbol named
                        || !IsCreatableConverter(named)) {
                        reason = "its [JsonConverter] names no converter with an accessible parameterless constructor";
                        return null;
                    }

                    if (property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }) {
                        reason = "a [JsonConverter] on a nullable value type";
                        return null;
                    }

                    converter = named;
                    continue;
                case var other:
                    reason = $"it has [{other.Substring(0, other.Length - 9)}]";
                    return null;
            }
        }

        var alwaysIgnored = ignore == "global::System.Text.Json.Serialization.JsonIgnoreCondition.Always";
        var getter = !alwaysIgnored && property.GetMethod is { DeclaredAccessibility: Accessibility.Public };
        SetterKind setter;
        if (alwaysIgnored || property.SetMethod is null)
            setter = SetterKind.None;
        else if (property.SetMethod.DeclaredAccessibility == Accessibility.Public)
            setter = property.SetMethod.IsInitOnly ? SetterKind.Accessor : SetterKind.Direct;
        else
            setter = include ? SetterKind.Accessor : SetterKind.None;

        return new PropertyShape(
            property,
            declaring,
            jsonName,
            ignore,
            alwaysIgnored,
            numberHandling,
            order,
            required,
            include,
            getter,
            setter,
            converter,
            IsGetNullable(property),
            IsSetNullable(property));
    }

    // System.Text.Json's constructor rule: [JsonConstructor], else the public parameterless one, else the only
    // public one. Every parameter binds to a property of the same name (ignoring case) and type.
    private static string? ChooseConstructor(INamedTypeSymbol type, ObjectShapeData shape) {
        IMethodSymbol? chosen = null;
        foreach (var constructor in type.InstanceConstructors)
            if (constructor.GetAttributes().Any(static a => StjAttributeName(a) == "JsonConstructorAttribute")) {
                if (constructor.DeclaredAccessibility != Accessibility.Public)
                    return "its [JsonConstructor] is not public";
                chosen = constructor;
            }

        if (chosen is null) {
            var publics = type.InstanceConstructors
                .Where(static c => c.DeclaredAccessibility == Accessibility.Public)
                .ToList();
            chosen = publics.FirstOrDefault(static c => c.Parameters.Length == 0)
                     ?? (publics.Count == 1 ? publics[0] : null);
            if (chosen is null)
                return "it has no constructor System.Text.Json can choose";
        }

        shape.Constructor = chosen;
        foreach (var parameter in chosen.Parameters) {
            var match = shape.Properties.FirstOrDefault(p =>
                string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)
                && SymbolEqualityComparer.Default.Equals(p.Property.Type, parameter.Type));
            if (match is null)
                return $"the constructor parameter '{parameter.Name}' binds to no property";
            if (parameter.RefKind != RefKind.None)
                return $"the constructor parameter '{parameter.Name}' is passed by reference";
            if (parameter.HasExplicitDefaultValue && DefaultLiteral(parameter) is null)
                return $"the default value of the constructor parameter '{parameter.Name}' cannot be written";
        }

        var setsRequired = chosen.GetAttributes().Any(static a =>
            a.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");
        if (!setsRequired)
            foreach (var property in shape.Properties)
                if (property.Property.IsRequired)
                    shape.MemberInitializers.Add(property);

        return null;
    }

    private static bool IsGetNullable(IPropertySymbol property) {
        if (!property.Type.IsReferenceType)
            return true;
        var attributes = property.GetAttributes();
        if (IsNotAnnotated(property.OriginalDefinition.Type, property.OriginalDefinition.NullableAnnotation))
            return HasNullabilityAttribute(attributes, "MaybeNullAttribute");
        return !HasNullabilityAttribute(attributes, "NotNullAttribute");
    }

    private static bool IsSetNullable(IPropertySymbol property) {
        if (!property.Type.IsReferenceType)
            return true;
        var attributes = property.GetAttributes();
        if (IsNotAnnotated(property.OriginalDefinition.Type, property.OriginalDefinition.NullableAnnotation))
            return HasNullabilityAttribute(attributes, "AllowNullAttribute");
        return !HasNullabilityAttribute(attributes, "DisallowNullAttribute");
    }

    /// <summary>Whether a value of a parameter may be null, as System.Text.Json's generator decides it.</summary>
    public static bool IsParameterNullable(IParameterSymbol parameter) {
        var type = parameter.Type;
        if (type.IsValueType)
            return type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
        return !IsNotAnnotated(parameter.OriginalDefinition.Type, parameter.OriginalDefinition.NullableAnnotation)
               || HasNullabilityAttribute(parameter.GetAttributes(), "AllowNullAttribute");
    }

    // One metadata serves Box<string> and Box<string?>, so the definition decides, and a member of type T takes null
    // unless T is constrained to notnull: System.Text.Json's rule.
    private static bool IsNotAnnotated(ITypeSymbol declared, NullableAnnotation annotation) {
        return annotation == NullableAnnotation.NotAnnotated
               && declared is not ITypeParameterSymbol { HasNotNullConstraint: false };
    }

    private static bool HasNullabilityAttribute(ImmutableArray<AttributeData> attributes, string name) {
        foreach (var attribute in attributes)
            if (attribute.AttributeClass is { Name: var n } cls && n == name
                && cls.ContainingNamespace?.ToDisplayString() == "System.Diagnostics.CodeAnalysis")
                return true;
        return false;
    }

    /// <summary>The C# literal of a parameter's default value, or <see langword="null"/> when it has none that can
    /// be written.</summary>
    public static string? DefaultLiteral(IParameterSymbol parameter) {
        if (!parameter.HasExplicitDefaultValue)
            return "null";
        var value = parameter.ExplicitDefaultValue;
        if (value is null)
            return "null";
        var type = parameter.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n
            ? n.TypeArguments[0]
            : parameter.Type;
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (type.TypeKind == TypeKind.Enum)
            return $"({type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}){Convert.ToInt64(value, invariant).ToString(invariant)}";
        return value switch {
            string text => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text, true),
            char ch => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(ch, true),
            bool flag => flag ? "true" : "false",
            int number => number.ToString(invariant),
            long number => number.ToString(invariant) + "L",
            uint number => number.ToString(invariant) + "U",
            ulong number => number.ToString(invariant) + "UL",
            short number => "(short)" + number.ToString(invariant),
            ushort number => "(ushort)" + number.ToString(invariant),
            byte number => "(byte)" + number.ToString(invariant),
            sbyte number => "(sbyte)" + number.ToString(invariant),
            double number when !double.IsNaN(number) && !double.IsInfinity(number) =>
                number.ToString("R", invariant) + "D",
            float number when !float.IsNaN(number) && !float.IsInfinity(number) =>
                number.ToString("R", invariant) + "F",
            decimal number => number.ToString(invariant) + "M",
            _ => null,
        };
    }

    private TypeShape? CollectionShape(INamedTypeSymbol type) {
        if (!type.IsGenericType || !IsSystemType(type))
            return null;

        var definition = type.OriginalDefinition.ToDisplayString();
        var fqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var args = type.TypeArguments;
        switch (definition) {
            case "System.Collections.Generic.List<T>":
                return TypeShape.Collection(type, "CreateListInfo", $"new {fqn}()", args[0], null);
            case "System.Collections.Generic.IList<T>":
                return TypeShape.Collection(type, "CreateIListInfo", null, args[0], null);
            case "System.Collections.Generic.ICollection<T>":
                return TypeShape.Collection(type, "CreateICollectionInfo", null, args[0], null);
            case "System.Collections.Generic.IEnumerable<T>":
            case "System.Collections.Generic.IReadOnlyCollection<T>":
            case "System.Collections.Generic.IReadOnlyList<T>":
                return TypeShape.Collection(type, "CreateIEnumerableInfo", null, args[0], null);
            case "System.Collections.Generic.HashSet<T>":
                return TypeShape.Collection(type, "CreateISetInfo", $"new {fqn}()", args[0], null);
            case "System.Collections.Generic.ISet<T>":
                return TypeShape.Collection(type, "CreateISetInfo", null, args[0], null);
            case "System.Collections.Generic.IReadOnlySet<T>":
                return TypeShape.Collection(type, "CreateIReadOnlySetInfo", null, args[0], null);
            case "System.Collections.Generic.Dictionary<TKey, TValue>":
                return DictionaryShape(type, "CreateDictionaryInfo", $"new {fqn}()");
            case "System.Collections.Generic.IDictionary<TKey, TValue>":
                return DictionaryShape(type, "CreateIDictionaryInfo", DictionaryOf(args));
            case "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>":
                return DictionaryShape(type, "CreateIReadOnlyDictionaryInfo", DictionaryOf(args));
            default:
                return null;
        }
    }

    private static string DictionaryOf(ImmutableArray<ITypeSymbol> args) {
        return "new global::System.Collections.Generic.Dictionary<"
               + args[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ", "
               + args[1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ">()";
    }

    private TypeShape DictionaryShape(INamedTypeSymbol type, string factory, string? creator) {
        var key = type.TypeArguments[0];
        var keyShape = ShapeOf(key);
        if (keyShape.Kind is not (ShapeKind.Value or ShapeKind.Enum) && !IsEnumWithKeyConverter(keyShape))
            return TypeShape.Unsupported(
                type,
                $"'{type.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)}' has a key that is not a primitive or an enum");
        return TypeShape.Collection(type, factory, creator, type.TypeArguments[1], key);
    }

    // An enum written by name or number through System.Text.Json's own enum converter, which also reads and writes it as a
    // property name; any other converter may not, so it stays refused as a key.
    private static bool IsEnumWithKeyConverter(TypeShape shape) {
        return shape is { Kind: ShapeKind.Converter, Type.TypeKind: TypeKind.Enum, ConverterType: { } converter }
               && converter.OriginalDefinition.ToDisplayString() is
                   "System.Text.Json.Serialization.JsonStringEnumConverter"
                   or "System.Text.Json.Serialization.JsonStringEnumConverter<TEnum>"
                   or "System.Text.Json.Serialization.JsonNumberEnumConverter<TEnum>";
    }

    private static string? PrimitiveConverter(INamedTypeSymbol type) {
        switch (type.SpecialType) {
            case SpecialType.System_Boolean: return "BooleanConverter";
            case SpecialType.System_Byte: return "ByteConverter";
            case SpecialType.System_SByte: return "SByteConverter";
            case SpecialType.System_Char: return "CharConverter";
            case SpecialType.System_Int16: return "Int16Converter";
            case SpecialType.System_UInt16: return "UInt16Converter";
            case SpecialType.System_Int32: return "Int32Converter";
            case SpecialType.System_UInt32: return "UInt32Converter";
            case SpecialType.System_Int64: return "Int64Converter";
            case SpecialType.System_UInt64: return "UInt64Converter";
            case SpecialType.System_Single: return "SingleConverter";
            case SpecialType.System_Double: return "DoubleConverter";
            case SpecialType.System_Decimal: return "DecimalConverter";
            case SpecialType.System_String: return "StringConverter";
            case SpecialType.System_Object: return "ObjectConverter";
            case SpecialType.System_DateTime: return "DateTimeConverter";
        }

        return type.ToDisplayString() switch {
            "System.Guid" => "GuidConverter",
            "System.DateTimeOffset" => "DateTimeOffsetConverter",
            "System.DateOnly" => "DateOnlyConverter",
            "System.TimeOnly" => "TimeOnlyConverter",
            "System.TimeSpan" => "TimeSpanConverter",
            "System.Uri" => "UriConverter",
            "System.Version" => "VersionConverter",
            "System.Half" => "HalfConverter",
            "System.Int128" => "Int128Converter",
            "System.UInt128" => "UInt128Converter",
            "System.Memory<byte>" => "MemoryByteConverter",
            "System.ReadOnlyMemory<byte>" => "ReadOnlyMemoryByteConverter",
            "System.Text.Json.JsonElement" => "JsonElementConverter",
            "System.Text.Json.JsonDocument" => "JsonDocumentConverter",
            "System.Text.Json.Nodes.JsonNode" => "JsonNodeConverter",
            "System.Text.Json.Nodes.JsonObject" => "JsonObjectConverter",
            "System.Text.Json.Nodes.JsonArray" => "JsonArrayConverter",
            "System.Text.Json.Nodes.JsonValue" => "JsonValueConverter",
            _ => null,
        };
    }

    private static INamedTypeSymbol? ConverterAttribute(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes())
            if (StjAttributeName(attribute) == "JsonConverterAttribute"
                && attribute.ConstructorArguments.Length > 0
                && attribute.ConstructorArguments[0].Value is INamedTypeSymbol converter)
                return converter;
        return null;
    }

    private bool IsCreatableConverter(INamedTypeSymbol converter) {
        if (converter.IsAbstract || converter.IsUnboundGenericType || ContainsTypeParameter(converter)
            || !IsAccessible(converter))
            return false;

        var derives = false;
        for (var current = converter.BaseType; current is not null; current = current.BaseType)
            if (Is(current, _converter))
                derives = true;

        return derives && converter.InstanceConstructors.Any(static c =>
            c.Parameters.Length == 0 && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal);
    }

    // Generated code lives in the compilation's assembly: it names a type of this assembly that is internal or
    // public, and a type of another assembly that is public, along with every type containing it.
    private bool IsAccessible(INamedTypeSymbol type) {
        var own = SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, _compilation.Assembly);
        for (var current = type; current is not null; current = current.ContainingType) {
            if (current.DeclaredAccessibility == Accessibility.Public)
                continue;
            if (own && current.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal)
                continue;
            return false;
        }

        foreach (var argument in type.TypeArguments)
            if (argument is INamedTypeSymbol named && !IsAccessible(named))
                return false;

        return true;
    }

    private static bool IsSystemType(INamedTypeSymbol type) {
        return TopNamespace(type) is "System" or "Microsoft";
    }

    private static bool IsMicrosoftType(INamedTypeSymbol type) {
        return TopNamespace(type) == "Microsoft";
    }

    private static string? TopNamespace(INamedTypeSymbol type) {
        var ns = type.ContainingNamespace;
        while (ns is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
            ns = ns.ContainingNamespace;
        return ns is { IsGlobalNamespace: false } ? ns.Name : null;
    }

    /// <summary>The simple name of a System.Text.Json serialization attribute, or <see langword="null"/> for any
    /// other attribute.</summary>
    public static string? StjAttributeName(AttributeData attribute) {
        return attribute.AttributeClass is { } cls && cls.ContainingNamespace?.ToDisplayString() == StjNamespace
            ? cls.Name
            : null;
    }

    private static bool HasStjAttribute(ISymbol symbol, string name) {
        foreach (var attribute in symbol.GetAttributes())
            if (StjAttributeName(attribute) == name)
                return true;
        return false;
    }

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol attributeType) {
        foreach (var attribute in symbol.GetAttributes())
            if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeType))
                return true;
        return false;
    }

    private static string? EnumValue(AttributeData attribute, int index, string enumName) {
        return attribute.ConstructorArguments.Length > index
            ? EnumLiteral(enumName, attribute.ConstructorArguments[index])
            : null;
    }

    private static string EnumLiteral(string enumName, TypedConstant value) {
        return $"(global::System.Text.Json.Serialization.{enumName}){Convert.ToInt64(value.Value, System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private static string Literal(TypedConstant value) {
        return Literal(value.Value);
    }

    private static string Literal(object? value) {
        return value switch {
            null => "null",
            string s => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(s, true),
            bool b => b ? "true" : "false",
            int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatPrimitive(value, true, false) ?? "null",
        };
    }

    private static bool Is(ISymbol? symbol, ISymbol? other) {
        return other is not null && SymbolEqualityComparer.Default.Equals(symbol, other);
    }

    private static bool ContainsTypeParameter(ITypeSymbol type) {
        switch (type) {
            case ITypeParameterSymbol:
                return true;
            case IArrayTypeSymbol array:
                return ContainsTypeParameter(array.ElementType);
            case INamedTypeSymbol named:
                for (var current = named; current is not null; current = current.ContainingType)
                    foreach (var argument in current.TypeArguments)
                        if (ContainsTypeParameter(argument))
                            return true;
                return false;
            default:
                return false;
        }
    }

    public enum ShapeKind { Unsupported, Value, Enum, Nullable, Converter, Collection, Object }

    public enum SetterKind { None, Direct, Accessor }

    /// <summary>How one type is described, and the types its description reaches.</summary>
    public sealed class TypeShape {
        private TypeShape(ShapeKind kind, ITypeSymbol type) {
            Kind = kind;
            Type = type;
        }

        public ShapeKind Kind { get; }

        public ITypeSymbol Type { get; }

        public string? Reason { get; private set; }

        /// <summary>Value: the <c>JsonMetadataServices</c> converter property.</summary>
        public string? ConverterProperty { get; private set; }

        /// <summary>Converter: the converter type a type-level <c>[JsonConverter]</c> names.</summary>
        public INamedTypeSymbol? ConverterType { get; private set; }

        /// <summary>Collection: the <c>JsonMetadataServices</c> factory method.</summary>
        public string? Factory { get; private set; }

        /// <summary>Collection: the expression that creates an empty collection, or null.</summary>
        public string? Creator { get; private set; }

        public ITypeSymbol? Element { get; private set; }

        public ITypeSymbol? Key { get; private set; }

        public ObjectShapeData? Object { get; private set; }

        public IReadOnlyList<ITypeSymbol> Dependencies { get; private set; } = [];

        public static TypeShape Unsupported(ITypeSymbol type, string reason) =>
            new(ShapeKind.Unsupported, type) { Reason = reason };

        public static TypeShape Value(ITypeSymbol type, string converter) =>
            new(ShapeKind.Value, type) { ConverterProperty = converter };

        public static TypeShape Enum(ITypeSymbol type) => new(ShapeKind.Enum, type);

        public static TypeShape Nullable(ITypeSymbol type, ITypeSymbol underlying) =>
            new(ShapeKind.Nullable, type) { Element = underlying, Dependencies = [underlying] };

        public static TypeShape ForConverter(ITypeSymbol type, INamedTypeSymbol converter) =>
            new(ShapeKind.Converter, type) { ConverterType = converter };

        public static TypeShape Collection(
            ITypeSymbol type, string factory, string? creator, ITypeSymbol element, ITypeSymbol? key) =>
            new(ShapeKind.Collection, type) {
                Factory = factory,
                Creator = creator,
                Element = element,
                Key = key,
                Dependencies = key is null ? [element] : [key, element],
            };

        public static TypeShape ForObject(ITypeSymbol type, ObjectShapeData data, IReadOnlyList<ITypeSymbol> dependencies) =>
            new(ShapeKind.Object, type) { Object = data, Dependencies = dependencies };
    }

    /// <summary>A class or record described property by property.</summary>
    public sealed class ObjectShapeData(
        INamedTypeSymbol type, List<PropertyShape> properties, string? numberHandling, Polymorphism? polymorphism) {
        public INamedTypeSymbol Type { get; } = type;

        public List<PropertyShape> Properties { get; } = properties;

        public string? NumberHandling { get; } = numberHandling;

        public Polymorphism? Polymorphism { get; } = polymorphism;

        /// <summary>The constructor deserialization calls; null for an abstract type.</summary>
        public IMethodSymbol? Constructor { get; set; }

        /// <summary>Required properties the constructor does not set, assigned in an object initializer.</summary>
        public List<PropertyShape> MemberInitializers { get; } = [];
    }

    /// <summary>One property of an described object.</summary>
    public sealed record PropertyShape(
        IPropertySymbol Property,
        INamedTypeSymbol DeclaringType,
        string? JsonName,
        string? IgnoreCondition,
        bool Ignored,
        string? NumberHandling,
        int? Order,
        bool Required,
        bool HasJsonInclude,
        bool HasGetter,
        SetterKind Setter,
        INamedTypeSymbol? ConverterFqn,
        bool GetNullable,
        bool SetNullable) {
        public string Name => Property.Name;

        public bool NeedsAccessor => Setter == SetterKind.Accessor;
    }

    /// <summary>What <c>[JsonPolymorphic]</c> and <c>[JsonDerivedType]</c> declare on a type.</summary>
    public sealed class Polymorphism {
        public List<(string Key, string Value)> Settings { get; } = [];

        public List<(ITypeSymbol Type, string? Discriminator)> Derived { get; } = [];
    }
}
