using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Settings;

namespace Elarion.Settings;

/// <summary>The values of the declared settings.</summary>
internal sealed class SettingStoredContracts(ISettingDefinitionCatalog catalog, IEnumerable<ModuleSettingDefinitions> modules)
    : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts { get; } = [
        .. catalog.All.Select(setting => new StoredContract {
            Kind = StoredContractKinds.Settings, Name = setting.Key, PayloadType = setting.ValueType,
            Module = modules.FirstOrDefault(module => module.Definitions.Contains(setting))?.Module
        })
    ];
}
