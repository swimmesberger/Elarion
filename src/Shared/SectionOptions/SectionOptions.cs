using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Elarion.ConfigurationSections;

/// <summary>
/// The options of a store that reads its section of the host's configuration itself (spec 0155, FR-009): whoever registers
/// the store, and in whatever order, it runs with the same options. What the section says wins over code, so an operator
/// changes a limit without a release, and a changed section reaches the options monitor.
/// </summary>
internal static class SectionOptions {
    /// <summary>Applies <paramref name="configure"/> and has the options read <paramref name="section"/>, once however often it is called.</summary>
    public static void Add<TOptions>(IServiceCollection services, string section, Action<TOptions, IConfiguration> read,
        Action<TOptions>? configure) where TOptions : class {
        var options = services.AddOptions<TOptions>();
        if (configure is not null) options.Configure(configure);
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(Reader<TOptions>))) return;

        services.AddSingleton(provider => new Reader<TOptions>(provider.GetService<IConfiguration>()?.GetSection(section), read));
        services.AddSingleton<IPostConfigureOptions<TOptions>>(static provider => provider.GetRequiredService<Reader<TOptions>>());
        services.AddSingleton<IOptionsChangeTokenSource<TOptions>>(static provider => provider.GetRequiredService<Reader<TOptions>>());
    }

    // After every Configure, so the order of the calls does not decide what wins.
    private sealed class Reader<TOptions>(IConfigurationSection? section, Action<TOptions, IConfiguration> read)
        : IPostConfigureOptions<TOptions>, IOptionsChangeTokenSource<TOptions> where TOptions : class {
        public string Name => Microsoft.Extensions.Options.Options.DefaultName;

        public void PostConfigure(string? name, TOptions options) {
            if (section is not null && name == Name) read(options, section);
        }

        public IChangeToken GetChangeToken() {
            return section?.GetReloadToken() ?? new CancellationChangeToken(CancellationToken.None);
        }
    }
}
