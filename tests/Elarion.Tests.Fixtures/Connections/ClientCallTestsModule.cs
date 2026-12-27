using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Results;

namespace Elarion.Tests.Connections.Calls;

// The client calls the tests of spec 0133 make, with the registration and the JSON metadata the build writes for them.

/// <summary>The module that declares the calls.</summary>
[AppModule("ClientCallTests")]
public static partial class ClientCallTestsModule;

/// <summary>A call with arguments and an answer.</summary>
[ClientCall("mower.scan", Timeout = "2s")]
public sealed record ScanForMowers(int Seconds, string? Note = null) : IClientCall<FoundMowers>;

/// <summary>What the client found.</summary>
public sealed record FoundMowers(IReadOnlyList<string> Names);

/// <summary>A call without an answer, which takes the default time.</summary>
[ClientCall("lamp.blink")]
public sealed record BlinkLamp : IClientCall<Unit>;

/// <summary>A call whose answer is a value and no object.</summary>
[ClientCall("battery.level", Timeout = "1s")]
public sealed record ReadBattery : IClientCall<int>;

/// <summary>The call of the device protocol's test vectors.</summary>
[ClientCall("valve.read", Timeout = "2s")]
public sealed record ReadValve(int Samples) : IClientCall<ValveReading>;

/// <summary>What a valve measures now.</summary>
public sealed record ValveReading(int Percent);
