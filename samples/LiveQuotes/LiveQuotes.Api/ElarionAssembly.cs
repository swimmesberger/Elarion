using Elarion.Abstractions.Modules;

// Generation is on, and the host gets its bootstrapper, because it is an application that references Elarion
// (ADR-0152). Market is the one module a node may run without: Modules:Market:Enabled=false switches it off on web
// nodes.
[assembly: SwitchableModules("Market")]
