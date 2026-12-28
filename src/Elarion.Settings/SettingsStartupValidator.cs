using Elarion.Abstractions.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Settings;

/// <summary>
/// Fails host startup when the settings registration is inconsistent: resolving the catalog validates unique keys
/// and that an <see cref="ISettingValueProtector"/> exists whenever a secret definition is registered, so a
/// misconfiguration surfaces at start instead of at the first secret write. It fails it too when a module's setting has a
/// record whose members have limits that nothing in the host checks.
/// </summary>
internal sealed class SettingsStartupValidator(ISettingDefinitionCatalog catalog, IServiceScopeFactory scopes) : IHostedService {
    public Task StartAsync(CancellationToken cancellationToken) {
        // A host that adds the settings of a module it switched off has no metadata for them; a write says so.
        var limited = catalog.All.Where(definition => definition.LimitedRecord is not null && catalog.ModuleOf(definition) is not null)
            .ToArray();
        if (limited.Length == 0) return Task.CompletedTask;

        using var scope = scopes.CreateScope();
        var validator = scope.ServiceProvider.GetService<IRequestValidator>();
        return limited.FirstOrDefault(definition => validator?.HasMetadata(definition.LimitedRecord!) is not true) is { } without
            ? throw new InvalidOperationException(SettingLimits.MissingValidator(without))
            : Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
