using Elarion.Abstractions.Modules;

namespace Elarion.Tests.DurableObjects;

/// <summary>
/// The module of the durable objects the tests of spec 0074 call. Its generated registration
/// (<c>ConfigureDefaultServices</c>) adds the objects' descriptors, the use of the capability and the JSON metadata of
/// their states, as a host's bootstrapper does for an application's module.
/// </summary>
[AppModule("DurableObjectTests")]
public static partial class DurableObjectTestsModule;
