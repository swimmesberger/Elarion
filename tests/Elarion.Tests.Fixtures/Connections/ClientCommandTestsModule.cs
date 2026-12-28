using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Modules;

namespace Elarion.Tests.Connections.Commands;

// The client commands the tests of spec 0144 send, with the registration and the JSON metadata the build writes for them.

/// <summary>The module that declares the commands.</summary>
[AppModule("ClientCommandTests")]
public static partial class ClientCommandTestsModule;

/// <summary>A command with arguments and a result, which takes the default times.</summary>
[ClientCommand("kiosk.update")]
public sealed record UpdateKiosk(string Version, string? Note = null) : IClientCommand<KioskUpdated>;

/// <summary>What the kiosk has now.</summary>
public sealed record KioskUpdated(string From, string To);

/// <summary>A command without a result, which replaces the ones that wait.</summary>
[ClientCommand("kiosk.message", Expires = "30s", RunsFor = "1m", Replace = true)]
public sealed record ShowMessage(string Text) : IClientCommand;
