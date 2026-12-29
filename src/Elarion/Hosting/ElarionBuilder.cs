using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Hosting;

/// <summary>
/// The composition entry's builder (ADR-0152). Created once per host by <see cref="ElarionComposition.Compose"/>.
/// </summary>
internal sealed class ElarionBuilder(
    IServiceCollection services,
    IConfiguration configuration,
    IHostEnvironment environment) : IElarionBuilder {
    private readonly Dictionary<Type, object> _options = [];

    /// <summary>The checks the start check runs, in the order they were added.</summary>
    internal List<Func<IServiceProvider, string?>> StartChecks { get; } = [];

    /// <inheritdoc />
    public IServiceCollection Services { get; } = services;

    /// <inheritdoc />
    public IConfiguration Configuration { get; } = configuration;

    /// <inheritdoc />
    public IHostEnvironment Environment { get; } = environment;

    /// <inheritdoc />
    public ElarionDatabase? Database { get; private set; }

    /// <inheritdoc />
    public void UseDatabase(ElarionDatabase database) {
        ArgumentNullException.ThrowIfNull(database);
        if (Database is not null && Database != database)
            throw new InvalidOperationException(
                $"The host names its database twice ({Database.Kind}, then {database.Kind}); name it once in AddElarion.");

        Database = database;
    }

    /// <inheritdoc />
    public bool Uses(ElarionCapability capability) {
        return ElarionCapabilityUses.Of(Services).Any(use => use.Capability == capability);
    }

    /// <inheritdoc />
    public void DeclareUse(ElarionCapability capability) {
        if (!Enum.IsDefined(capability))
            throw new ArgumentOutOfRangeException(nameof(capability), capability, "This is no capability.");

        // A service like the uses the build records, so that one list says what the application uses.
        Services.AddSingleton(new ElarionCapabilityUse {
            Capability = capability, Module = ElarionCapabilityUse.Host, Handler = nameof(DeclareUse)
        });
    }

    /// <inheritdoc />
    public TOptions Options<TOptions>() where TOptions : class, new() {
        if (_options.TryGetValue(typeof(TOptions), out var existing))
            return (TOptions)existing;

        var created = new TOptions();
        _options[typeof(TOptions)] = created;
        return created;
    }

    /// <inheritdoc />
    public void CheckAtStart(Func<IServiceProvider, string?> check) {
        ArgumentNullException.ThrowIfNull(check);
        StartChecks.Add(check);
    }
}
