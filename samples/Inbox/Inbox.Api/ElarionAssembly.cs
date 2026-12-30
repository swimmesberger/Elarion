using Elarion.Abstractions.Modules;

// The packages' own modules an administrator of this application gets, with their pages: the service accounts, the independent
// agents that act as them, and the audit trail. Without the line the agents would run and only code could set one up (ADR-0317).
[assembly: OptInModules("AppPasswords", "IndependentAgents", "AuditTrail")]
