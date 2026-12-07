using Elarion.Abstractions.Modules;

// This assembly is the export of the TemplateModule module: every public type here is its contract. A module that injects
// one of them depends on TemplateModule, and its host must compose TemplateModule too.
[assembly: ModuleContracts("TemplateModule")]
