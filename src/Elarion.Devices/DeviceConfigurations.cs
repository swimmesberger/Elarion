using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices;

/// <summary>
/// Says that the devices of a kind have a configuration, and which class answers it. A class marked
/// <see cref="DeviceKindAttribute"/> implements it at most once.
/// </summary>
/// <typeparam name="TSource">
/// The class that answers the content: it implements <see cref="IDeviceConfigurationSource{TConfiguration}"/> once and is
/// registered with the kind's module.
/// </typeparam>
/// <example>
/// <code>
/// [DeviceKind("greenhouse.valve", OfflineAfter = "3m")]
/// public sealed class Valve : IDeviceKind&lt;ValveStatus&gt;, IConfiguredBy&lt;ValveConfigurationSource&gt;;
/// </code>
/// </example>
public interface IConfiguredBy<TSource> where TSource : class;

/// <summary>
/// Answers how a device is to be configured, from the application's own tables. Elarion asks when a device needs the content
/// and keeps only versions, so a configuration may hold a secret (ADR-0280).
/// </summary>
/// <remarks>
/// It runs in a scope of the device's tenant, without a user. When it fails, or answers more than
/// <see cref="DeviceConfigurationLimits.MaxBytes"/> or no JSON object, the failure is logged, the device keeps what it has and
/// is asked for again within a minute.
/// </remarks>
/// <typeparam name="TConfiguration">The type of the content, one JSON object.</typeparam>
public interface IDeviceConfigurationSource<TConfiguration> where TConfiguration : class {
    /// <summary>The content for one device, as the application's data is now.</summary>
    ValueTask<Result<TConfiguration>> GetAsync(DeviceIdentity device, CancellationToken ct);
}

/// <summary>The limits of a device configuration.</summary>
public static class DeviceConfigurationLimits {
    /// <summary>The largest content as JSON, in bytes.</summary>
    public const int MaxBytes = 48 * 1024;

    /// <summary>The longest <see cref="DeviceConfigurationReport.Error"/>.</summary>
    public const int MaxErrorLength = 500;

    /// <summary>
    /// The highest version a device can say it has, the largest whole number every JSON reader keeps exactly. The version wanted
    /// follows what a device says, so without a limit one device could leave no higher number.
    /// </summary>
    public const long MaxVersion = (1L << 53) - 1;
}

/// <summary>
/// Tells devices that their configuration changed (spec 0121). Every write is part of the caller's unit of work, so a device
/// hears of a change exactly when the change is committed.
/// </summary>
/// <example>
/// <code>
/// // In a handler, after it changed the valve's own row.
/// var changed = await configurations.ChangedAsync(valve.Id, ct);
/// if (!changed.IsSuccess) return changed.Error;
/// </code>
/// </example>
[UsesCapability(ElarionCapability.Devices)]
public interface IDeviceConfigurations {
    /// <summary>
    /// Says that the configuration of a device changed. A connected device gets the new content at once, any other when it
    /// says hello.
    /// </summary>
    /// <remarks>
    /// In one unit of work, call this after what else you do with the device (<see cref="IDevices"/>). A report of the device
    /// takes the locks in this order, and the other order can end one of the two in a deadlock.
    /// </remarks>
    /// <returns><c>device.not_found</c>, or <c>device.not_configured</c> for a kind without <see cref="IConfiguredBy{TSource}"/>.</returns>
    ValueTask<Result> ChangedAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Says that the configuration of several devices changed, as after a change to something they share. When one of them is
    /// not there or has no configuration, nothing changes.
    /// </summary>
    ValueTask<Result> ChangedAsync(IReadOnlyCollection<string> deviceIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Which version a device is to have and which it has; null when the caller does not see the device or its kind has no
    /// configuration.
    /// </summary>
    ValueTask<DeviceConfigurationState?> FindAsync(string deviceId, CancellationToken cancellationToken = default);
}

/// <summary>Which version of its configuration a device is to have, and which it has.</summary>
public sealed record DeviceConfigurationState {
    /// <summary>The version it is to have: 1 before the first change.</summary>
    public required long Wanted { get; init; }

    /// <summary>The version it last said it applied; null when it has none.</summary>
    public long? Applied { get; init; }

    /// <summary>When it said so.</summary>
    public DateTimeOffset? AppliedAt { get; init; }

    /// <summary>The version it last could not apply; null once it applied that one or a later one.</summary>
    public long? Failed { get; init; }

    /// <summary>When it said so.</summary>
    public DateTimeOffset? FailedAt { get; init; }

    /// <summary>Why, in the device's words.</summary>
    public string? Error { get; init; }
}

/// <summary>What a device says about its configuration (<see cref="DeviceReport.Configuration"/>).</summary>
public sealed record DeviceConfigurationReport {
    /// <summary>The version it uses now; 0 when it has none, as after its memory was erased. Null says nothing.</summary>
    public long? Applied { get; init; }

    /// <summary>The version it got and could not apply.</summary>
    public long? Failed { get; init; }

    /// <summary>Why <see cref="Failed"/> failed, at most <see cref="DeviceConfigurationLimits.MaxErrorLength"/> characters.</summary>
    public string? Error { get; init; }
}

/// <summary>The configuration of a declared kind, as the generated registration of its module hands it over.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class DeviceConfigurationDescriptor {
    private protected DeviceConfigurationDescriptor() {
    }

    /// <summary>The type of the content.</summary>
    public abstract Type Type { get; }

    /// <summary>The content for a device as JSON, answered by the kind's source out of <paramref name="services"/>.</summary>
    internal abstract ValueTask<Result<byte[]>> ReadAsync(IServiceProvider services, DeviceIdentity device,
        IElarionJsonSerialization json, CancellationToken cancellationToken);

    /// <summary>Describes a source; generated code calls it.</summary>
    public static DeviceConfigurationDescriptor For<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TSource, TConfiguration>()
        where TSource : class, IDeviceConfigurationSource<TConfiguration> where TConfiguration : class {
        return new Typed<TSource, TConfiguration>();
    }

    private sealed class Typed<TSource, TConfiguration> : DeviceConfigurationDescriptor
        where TSource : class, IDeviceConfigurationSource<TConfiguration> where TConfiguration : class {
        public override Type Type => typeof(TConfiguration);

        internal override async ValueTask<Result<byte[]>> ReadAsync(IServiceProvider services, DeviceIdentity device,
            IElarionJsonSerialization json, CancellationToken cancellationToken) {
            var content = await services.GetRequiredService<TSource>().GetAsync(device, cancellationToken)
                .ConfigureAwait(false);
            return content.IsSuccess
                ? JsonSerializer.SerializeToUtf8Bytes(content.Value, json.GetTypeInfo<TConfiguration>())
                : content.Error;
        }
    }
}
