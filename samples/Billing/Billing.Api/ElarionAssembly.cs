using Elarion.Abstractions.Modules;

// The modules configuration may switch off with Modules:{Name}:Enabled; Core is always on. The host refuses to start
// when a module that is on depends on one that is off (ADR-0140). TimeTracking is the packaged module this application
// adopts: switched off, its operations and pages disappear and its tables stay. The host gets its bootstrapper because it
// is an application that references Elarion (ADR-0152); Program.cs composes it with builder.AddElarion(…).
[assembly: SwitchableModules("Clients", "Invoicing", "TimeTracking")]

// The packages' own modules an operator of this application gets: the page on jobs and queues, the operations on workflow
// runs, the page of the audit trail and the page of the settings. Without the line jobs and workflows run, the trail is kept,
// the settings have their values, and nobody can look at them (ADR-0317).
[assembly: OptInModules("Jobs", "Workflows", "AuditTrail", "Settings")]
