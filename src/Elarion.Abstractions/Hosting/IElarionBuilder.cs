using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Abstractions.Hosting;

/// <summary>
/// The composition entry's builder (ADR-0152): what a host says inside <c>builder.AddElarion(elarion =&gt; …)</c>, and
/// what a package's default registration reads. The host names its database here once; a package adds a
/// <c>Use…</c> extension method for a choice only the host can make, and publishes an
/// <see cref="IElarionPackageDefaults"/> that the entry calls when the package is referenced.
/// </summary>
public interface IElarionBuilder {
    /// <summary>The host's service collection.</summary>
    IServiceCollection Services { get; }

    /// <summary>The host's configuration.</summary>
    IConfiguration Configuration { get; }

    /// <summary>The host's environment.</summary>
    IHostEnvironment Environment { get; }

    /// <summary>
    /// The database the host named (<c>UsePostgreSql</c>, <c>UseSqlite</c>, <c>UseInMemory</c>, or the tenant catalog of a
    /// store per tenant with <c>UsePostgreSqlTenantStores</c>, <c>UseSqliteTenantStores</c>), or
    /// <see langword="null"/> while it named none. A host that names none does not start.
    /// </summary>
    ElarionDatabase? Database { get; }

    /// <summary>
    /// Names the host's database. A host names one: a second call with another database throws, because two
    /// <c>Use…</c> calls for the database are two answers to one question.
    /// </summary>
    void UseDatabase(ElarionDatabase database);

    /// <summary>
    /// Whether something in the application uses <paramref name="capability"/> (ADR-0306): a type of a composed module,
    /// switched on or off, a kernel service or a class of the host declares it or injects a contract of it, or the host
    /// stated it with <see cref="DeclareUse"/>. Read by a package's default registration after the modules are composed.
    /// </summary>
    bool Uses(ElarionCapability capability);

    /// <summary>
    /// States a use the build cannot see: a parameter of a minimal API or of a middleware, a class of a library the host
    /// registers by hand, a service asked for by name. The package that provides <paramref name="capability"/> registers its
    /// default as for any other use, and the host is refused when nothing provides it.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.AddElarion(elarion => {
    ///     elarion.UsePostgreSql(connectionString);
    ///     elarion.DeclareUse(ElarionCapability.Jobs);   // app.MapPost("/import", (IJobs jobs) => …)
    /// });
    /// </code>
    /// </example>
    void DeclareUse(ElarionCapability capability);

    /// <summary>
    /// The one instance of <typeparamref name="TOptions"/> for this composition, created on first use. A
    /// <c>Use…</c> method writes the host's choices into it; the package's default registration reads them.
    /// </summary>
    TOptions Options<TOptions>() where TOptions : class, new();

    /// <summary>
    /// Adds a check the host runs when it starts, before any other hosted service: it returns one sentence that says
    /// what is missing, or <see langword="null"/>. The host refuses to start with every sentence the checks return.
    /// A check reads the built service provider and touches no infrastructure.
    /// </summary>
    void CheckAtStart(Func<IServiceProvider, string?> check);
}
