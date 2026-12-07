using Elarion.Abstractions.Modules;

namespace Billing.Application.Modules.Clients;

/// <summary>A feature module. The class is only the marker: the generator emits
/// <c>ClientsModuleElarionModuleServices.ConfigureDefaultServices</c>, which the host bootstrapper calls to register
/// this module's handlers/services/validators and the JSON metadata of its contract types
/// (<c>ClientsModuleElarionJsonMetadata</c>).
/// There are no hand-written <c>AddClientsHandlers()</c> calls. The module's feature flags ("client-portal-v2",
/// "bulk-import") are declared once on their resolver classes under <c>Features/</c>; they are exposed to the
/// frontend by the session snapshot and need no server-side <c>[FeatureGate]</c> behind them.</summary>
[AppModule("Clients")]
public static partial class ClientsModule;
