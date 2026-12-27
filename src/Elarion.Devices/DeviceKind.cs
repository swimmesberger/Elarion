using System.ComponentModel;

namespace Elarion.Devices;

/// <summary>
/// Declares a device kind of a module: its name, and for how long a device of it may be silent before it is
/// <see cref="DevicePresence.Offline"/>. The class implements <see cref="IDeviceKind{TStatus}"/> once, and
/// <see cref="IConfiguredBy{TSource}"/> when its devices have a configuration.
/// </summary>
/// <remarks>
/// A kind does not have to be declared: <see cref="IDevices.CreateAsync"/> takes any name. Declaring it gives its status a
/// type and lets Elarion judge silence. A host overrides the limit, for any kind, with
/// <c>Elarion:Devices:Kinds:{kind}:OfflineAfter</c>.
/// </remarks>
/// <example>
/// <code>
/// [DeviceKind("greenhouse.valve", OfflineAfter = "3m")]
/// public sealed class Valve : IDeviceKind&lt;ValveStatus&gt;;
/// </code>
/// </example>
/// <param name="name">The kind: 1 to 64 lowercase letters, digits, <c>-</c> and <c>.</c>, starting with a letter.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DeviceKindAttribute(string name) : Attribute {
    /// <summary>The kind.</summary>
    public string Name { get; } = name;

    /// <summary>
    /// How long a device may be silent before it is offline: a number with <c>s</c>, <c>m</c>, <c>h</c> or <c>d</c>, or
    /// invariant <see cref="TimeSpan"/> text, from one minute to 90 days. Without it no device of the kind is ever offline,
    /// because a sensor that wakes twice a day and a valve on a cable have no limit in common (ADR-0270).
    /// </summary>
    public string? OfflineAfter { get; init; }
}

/// <summary>What a class marked <see cref="DeviceKindAttribute"/> implements.</summary>
/// <typeparam name="TStatus">
/// How a device of this kind is, as it reports it (<see cref="DeviceReport.Status"/>): one JSON object that each report
/// replaces.
/// </typeparam>
public interface IDeviceKind<TStatus> where TStatus : class;

/// <summary>A declared device kind, as the generated registration of its module hands it over.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record DeviceKindDescriptor {
    /// <summary>The kind.</summary>
    public required string Name { get; init; }

    /// <summary>The class that declares it.</summary>
    public required Type Type { get; init; }

    /// <summary>The type of its status.</summary>
    public required Type StatusType { get; init; }

    /// <summary>How long a device of it may be silent; null for no limit.</summary>
    public TimeSpan? OfflineAfter { get; init; }

    /// <summary>What answers its configuration; null when it has none.</summary>
    public DeviceConfigurationDescriptor? Configuration { get; init; }
}
