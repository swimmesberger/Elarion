using Elarion.Abstractions.Modules;
using Elarion.AspNetCore;

// Opting in here makes the generator emit the host's cross-module wiring as the fixed-name ElarionBootstrapper
// static — AddElarion, MapElarionEndpoints, RegisterHandlers, GetMcpMetadata, GetAllJsonTypeInfoResolvers, … The
// type is framework-named (ADR-0018); you never declare it.
[assembly: GenerateModuleBootstrapper]

// The modules configuration may switch off with Modules:{Name}:Enabled; Core is always on. The host refuses to start
// when a module that is on depends on one that is off (ADR-0140).
[assembly: SwitchableModules("Clients", "Invoicing")]
