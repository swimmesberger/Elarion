using System.Runtime.CompilerServices;
using System.Text.Json;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Settings;

/// <summary>The settings a host declares, those of its modules under their module.</summary>
internal sealed class SettingStoredContracts(ISettingDefinitionCatalog catalog, IEnumerable<ModuleSettingDefinitions> modules)
    : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. catalog.All.Select(setting => new StoredContract {
            Kind = StoredContractKinds.Settings, Name = setting.Key, PayloadType = setting.ValueType,
            Module = modules.FirstOrDefault(module => module.Definitions.Contains(setting))?.Module
        })
    ];

    /// <inheritdoc />
    public async IAsyncEnumerable<StoredContractRows> CheckAsync(IServiceProvider services,
        [EnumeratorCancellation] CancellationToken cancellationToken) {
        // Where each tenant has a store, its settings are there, and none are outside of one.
        if (services.GetService<IStoreLoop>() is not null
            && services.GetService<ITenantContext>() is not { IsSystemScope: false, TenantId: not null }) yield break;

        var codec = new SettingValueCodec(services.GetService<ISettingValueProtector>());
        var json = services.GetRequiredService<IElarionJsonSerialization>().Options;
        await foreach (var (scope, entry) in services.GetRequiredService<ISettingsStore>().ReadAllAsync(cancellationToken).ConfigureAwait(false)) {
            // A key is found whatever its case, and told as it is declared.
            var setting = catalog.TryGet(entry.Key, out var declared) ? declared : null;
            var rows = new StoredContractRows { Kind = StoredContractKinds.Settings, Name = setting?.Key ?? entry.Key };
            yield return rows with { Open = 1 };
            var row = scope.Owner is null ? scope.Kind : $"{scope.Kind} {scope.Owner}";
            switch (setting is null ? null : ErrorOf(codec, json, scope, entry, setting)) {
                case null:
                    break;
                case SettingProtectionException locked:
                    // It names the scheme or the key that is missing, never the value.
                    yield return rows with { Problem = locked.Message, Row = row };
                    break;
                case { } error:
                    yield return rows with { Error = error, Row = row };
                    break;
            }
        }
    }

    private static Exception? ErrorOf(SettingValueCodec codec, JsonSerializerOptions json, SettingsScope scope, SettingEntry entry,
        SettingDefinition setting) {
        // A stored null is as good as none.
        if (entry.Value is null) return null;

        try {
            var (text, _) = codec.Decode(scope, setting.Key, entry, setting.IsSecret);
            JsonSerializer.Deserialize(text, json.GetTypeInfo(setting.ValueType));
            return null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or SettingProtectionException) {
            return ex;
        }
    }
}
