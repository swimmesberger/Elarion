using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.AspNetCore;

// Opt the assembly into Elarion generation (handlers, actors, client-event topics) and emit the host's
// module bootstrapper (AddElarion, MapElarionEndpoints, …).
[assembly: UseElarion]
[assembly: GenerateModuleBootstrapper]

// Market is the one module a node may run without: Modules:Market:Enabled=false switches it off on web nodes.
[assembly: SwitchableModules("Market")]
