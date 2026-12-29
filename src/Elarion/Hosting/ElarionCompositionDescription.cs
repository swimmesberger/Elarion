using Elarion.Abstractions.Hosting;

namespace Elarion.Hosting;

/// <summary>
/// What the host composes, as its build saw it (ADR-0163): the application's assembly and every composed module with
/// its assemblies, dependencies, switch, schema and ports. The generated composition registers one instance, whatever
/// configuration switches off; the <c>composition</c> command writes it, with what the registrations add, as the
/// composition document (<see cref="ElarionCompositionDocument"/>).
/// </summary>
/// <remarks>Registered by generated code; an application reads the document instead.</remarks>
public sealed record ElarionCompositionDescription {
    /// <summary>The host's own assembly.</summary>
    public required ElarionComposedAssembly Application { get; init; }

    /// <summary>The composed modules, in the order the host initializes them (their dependency order).</summary>
    public required IReadOnlyList<ElarionComposedModule> Modules { get; init; }

    /// <summary>
    /// The opt-in modules (ADR-0317) of the referenced assemblies that the host does not name in
    /// <c>[assembly: OptInModules]</c>, by name: what it could compose and does not.
    /// </summary>
    public IReadOnlyList<ElarionAvailableModule> AvailableModules { get; init; } = [];

    /// <summary>The kind of database the host named, set by the composition; never its connection string.</summary>
    public ElarionDatabaseKind? Database { get; init; }
}

/// <summary>An assembly of the composition: its name and the version it was built as.</summary>
public sealed record ElarionComposedAssembly {
    /// <summary>The assembly's simple name, which is its package's id when it ships as a package.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The assembly's informational version (<c>AssemblyInformationalVersionAttribute</c>, the package version with
    /// the commit it was built from when the build adds one), or its assembly version when it has none.
    /// </summary>
    public required string Version { get; init; }

    /// <summary>
    /// For a module part, the database its module declares it for (<c>[ModuleDatabasePart]</c>, ADR-0209), matched by
    /// the part's name; otherwise <see langword="null"/>.
    /// </summary>
    public ElarionDatabaseKind? Database { get; init; }
}

/// <summary>An opt-in module a referenced assembly has and the host does not compose (ADR-0317).</summary>
public sealed record ElarionAvailableModule {
    /// <summary>The module's name, as <c>[assembly: OptInModules]</c> takes it.</summary>
    public required string Name { get; init; }

    /// <summary>The assembly that declares the module.</summary>
    public required ElarionComposedAssembly Assembly { get; init; }
}

/// <summary>A module's part for one database (<c>[ModuleDatabasePart]</c>, ADR-0209).</summary>
public sealed record ElarionModuleDatabasePart {
    /// <summary>The database the part's store and migration scripts are written for.</summary>
    public required ElarionDatabaseKind Database { get; init; }

    /// <summary>The part's assembly name, which is its package's id when it ships as one.</summary>
    public required string Assembly { get; init; }
}

/// <summary>A module the host composes (ADR-0140), as the build saw it.</summary>
public sealed record ElarionComposedModule {
    /// <summary>The module's name (<c>[AppModule("Name")]</c>).</summary>
    public required string Name { get; init; }

    /// <summary>The assembly that declares the module.</summary>
    public required ElarionComposedAssembly Assembly { get; init; }

    /// <summary>The module's contract assembly (<c>[assembly: ModuleContracts]</c>), when the host references one.</summary>
    public ElarionComposedAssembly? Contracts { get; init; }

    /// <summary>The module's parts (<c>[assembly: ModulePart]</c>) the host composes, by name.</summary>
    public IReadOnlyList<ElarionComposedAssembly> Parts { get; init; } = [];

    /// <summary>The modules it depends on, derived from the types it injects, sorted.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary>Whether the host names it in <c>[assembly: SwitchableModules]</c>, so configuration can switch it off.</summary>
    public bool IsSwitchable { get; init; }

    /// <summary>
    /// Whether the host composes it because it names it in <c>[assembly: OptInModules]</c> (ADR-0317), so taking the name out
    /// is a way out when the host cannot provide what the module needs.
    /// </summary>
    public bool IsOptIn { get; init; }

    /// <summary>The schema it declares, which gives it a migration stream of its own (ADR-0143); otherwise <see langword="null"/>.</summary>
    public string? Schema { get; init; }

    /// <summary>
    /// The database its stores and migration stream are written for (<c>[AppModule(…, Database = …)]</c>, ADR-0209), so
    /// a host on another SQL database refuses to start; <see langword="null"/> when it names none.
    /// </summary>
    public ElarionDatabaseKind? Database { get; init; }

    /// <summary>
    /// The part it declares for each database it supports (<c>[ModuleDatabasePart]</c>, ADR-0209), composed or not; a
    /// host on a SQL database composes the one for its database.
    /// </summary>
    public IReadOnlyList<ElarionModuleDatabasePart> DatabaseParts { get; init; } = [];

    /// <summary>
    /// The modules whose read surfaces it reads as required sources (ADR-0171), derived at build time from the
    /// schema-qualified names its SQL text and its records name, sorted. They order its migration stream after theirs;
    /// unlike <see cref="DependsOn"/>, switching one off does not stop it, since a switched-off module keeps its tables.
    /// </summary>
    public IReadOnlyList<string> Reads { get; init; } = [];

    /// <summary>
    /// The modules it reads as optional sources (<c>[OptionalSource]</c>, ADR-0171), composed or not, sorted. A handler
    /// that reads one answers not-found while the application does not compose it.
    /// </summary>
    public IReadOnlyList<string> OptionalReads { get; init; } = [];

    /// <summary>The relations of its schema it publishes as its read surface (<c>[ReadSurface]</c>, ADR-0171), sorted.</summary>
    public IReadOnlyList<string> ReadSurface { get; init; } = [];

    /// <summary>
    /// Its required ports (<c>[RequiredPort]</c>), sorted by name. A module-internal port (ADR-0209), which only the
    /// module's parts implement, is not among them: the host cannot name it, and the module's own registrations declare it.
    /// </summary>
    public IReadOnlyList<Type> RequiredPorts { get; init; } = [];

    /// <summary>Its extension points (<c>[ExtensionPoint]</c>), sorted by name.</summary>
    public IReadOnlyList<Type> ExtensionPoints { get; init; } = [];

    /// <summary>
    /// The names of its operations on the operation wire (ADR-0161, ADR-0162), each served at
    /// <c>{prefix}/{operation}</c>, sorted.
    /// </summary>
    public IReadOnlyList<string> Operations { get; init; } = [];
}
