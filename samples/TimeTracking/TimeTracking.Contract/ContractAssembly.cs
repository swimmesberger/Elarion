using Elarion.Abstractions.Modules;

// This assembly is the export of the TimeTracking module: every public type here is its contract. A module that
// injects one of them depends on TimeTracking without saying so (ADR-0140).
[assembly: ModuleContracts("TimeTracking")]
