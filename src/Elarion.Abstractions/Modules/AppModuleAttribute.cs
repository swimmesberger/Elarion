using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Modules;

/// <summary>
/// Marks a class as an application module boundary and application-level entry point.
/// Source generators use this attribute to group handlers and validators, resolve module
/// pipeline defaults, and emit host bootstrapping calls.
/// <para>
/// A type belongs to the module whose namespace contains it, inside the module's own assembly; a type of another
/// assembly belongs to the module its assembly names with <see cref="ModulePartAttribute"/> or
/// <see cref="ModuleContractsAttribute"/>. A module depends on every module whose types one of its types injects:
/// the generators derive the dependencies, the bootstrapper orders the modules by them, and the host refuses to
/// start when an enabled module depends on a disabled or missing one.
/// </para>
/// <para>
/// A generated <c>{ModuleType}ElarionModuleServices.ConfigureDefaultServices(IServiceCollection)</c>
/// sibling registers the module's discovered handlers, services, validators, jobs, node timers, and
/// event consumers automatically. <c>ConfigureServices</c> below is therefore reserved for registrations no attribute
/// expresses (one instance under several service types, several implementations of one interface, a keyed
/// service, a registration computed from configuration) and runs after the generated defaults. The same class
/// contributes the module's JSON metadata: every <c>JsonSerializerContext</c> that belongs to the module is found and
/// registered, so the module class declares none.
/// </para>
/// <para>
/// The annotated class may implement either of these static methods. Both are optional
/// and convention-based:
/// <list type="bullet">
///   <item>
///     <c>static void ConfigureServices(IServiceCollection services, IConfiguration configuration)</c>
///     — register <em>additional</em> application services for this module beyond the generated defaults.
///   </item>
///   <item>
///     <c>static void MapEndpoints(IEndpointRouteBuilder endpoints)</c>
///     — declare Minimal API endpoint mappings for this module.
///   </item>
/// </list>
/// </para>
/// <para>
/// A module is always on unless the host names it in <see cref="SwitchableModulesAttribute"/>; only then does
/// <c>Modules:{Name}:Enabled</c> switch it off. A module declared <see cref="OptIn"/> is in the application only when the host
/// names it in <see cref="OptInModulesAttribute"/>.
/// </para>
/// </summary>
/// <example>
/// <code>
/// [AppModule("Chat")]
/// public static class ChatModule {
///     public static void MapEndpoints(IEndpointRouteBuilder endpoints) {
///         endpoints.MapPost("/chat/stream", HandleStreamAsync).RequireAuthorization();
///     }
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class)]
public sealed class AppModuleAttribute(string name) : Attribute {
    /// <summary>
    /// The unique module name. Used for the switch key (<c>Modules:{Name}:Enabled</c>) of a switchable module, by
    /// <see cref="ModulePartAttribute"/> and <see cref="ModuleContractsAttribute"/>, and for logging.
    /// </summary>
    public string Name { get; } = name;

    /// <summary>
    /// The database schema the module's tables live in (<c>time_tracking</c>), a plain identifier. Declaring it gives
    /// the module its own migration stream (ADR-0143): the module's migrations — the embedded <c>.sql</c> scripts under
    /// its namespace and in its parts, its code migrations, the EF Core migrations of its <c>DbContext</c> — have their
    /// own versions and their own history in this schema, and the host runs them in module dependency order on the
    /// application's one connection, whether or not configuration switches the module off. The schema is part of the
    /// module's model: the module's scripts and its <c>DbContext</c> name it, the connection's search path does not.
    /// <see langword="null"/> (the default) keeps the module's migrations in the application's stream.
    /// </summary>
    public string? Schema { get; init; }

    /// <summary>
    /// The database the module's stores and migration stream are written for (ADR-0209): a host on another SQL database
    /// refuses to start, before it migrates, with a sentence that names the module. Leaving it out makes no claim, which
    /// suits a module without a schema and one whose migrations are EF Core operations the host's provider translates. A
    /// module written for several databases names none here and declares a module part per database instead
    /// (<see cref="ModuleDatabasePartAttribute"/>). A host without a SQL database (<c>UseInMemory()</c>) runs no
    /// migrations and is not refused.
    /// </summary>
    /// <remarks>The generators read the property where the attribute sets it; its value is meaningless where it does not.</remarks>
    public ElarionDatabaseKind Database { get; init; }

    /// <summary>
    /// Whether a host has to name the module in <see cref="OptInModulesAttribute"/> to have it (ADR-0317). Set it on the
    /// module of a package that does its work without the module: jobs run without the operations that show them, so a
    /// host that references the package for them is not given operations, permissions and client events it did not ask
    /// for. A package that exists for its module's operations leaves it out, and a reference composes the module.
    /// </summary>
    /// <remarks>
    /// An opt-in module declares no <see cref="Schema"/> (<c>ELMOD037</c>): its package's tables exist whether or not a host
    /// composes the module, and belong to the package's own migration stream.
    /// </remarks>
    public bool OptIn { get; init; }
}
