using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Queues;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.DurableObjects;

/// <summary>
/// The durable objects of the composed modules (spec 0074): their descriptors by interface, for a handle, and the
/// consumer of the alarms of each class that has one (plan, "The alarm"), which the queue's catalog takes in as any other.
/// </summary>
internal sealed class DurableObjectCatalog : IQueueHandlerSource {
    /// <summary>The queue the alarms of every class wait in.</summary>
    public const string AlarmQueue = "durable-objects.alarms";

    private readonly Dictionary<Type, DurableObjectDescriptor> _byInterface = [];

    /// <summary>Indexes <paramref name="descriptors"/>.</summary>
    /// <exception cref="InvalidOperationException">Two classes share a stored name or an interface.</exception>
    public DurableObjectCatalog(IEnumerable<DurableObjectDescriptor> descriptors) {
        ArgumentNullException.ThrowIfNull(descriptors);
        var names = new Dictionary<string, DurableObjectDescriptor>(StringComparer.Ordinal);
        var all = new List<DurableObjectDescriptor>();
        foreach (var descriptor in descriptors.Distinct()) {
            if (names.TryGetValue(descriptor.Name, out var other))
                throw new InvalidOperationException(
                    $"The durable objects '{other.ObjectType.FullName}' and '{descriptor.ObjectType.FullName}' share the "
                    + $"name '{descriptor.Name}'. The name is what the store keeps with each object: give each class its own.");

            if (!_byInterface.TryAdd(descriptor.InterfaceType, descriptor))
                throw new InvalidOperationException(
                    $"The durable objects '{_byInterface[descriptor.InterfaceType].ObjectType.FullName}' and "
                    + $"'{descriptor.ObjectType.FullName}' share the interface '{descriptor.InterfaceType.FullName}'.");

            names.Add(descriptor.Name, descriptor);
            all.Add(descriptor);
        }

        All = all;
        Handlers = [.. all.Where(static descriptor => descriptor.HasAlarm).Select(AlarmConsumer)];
    }

    /// <summary>Every composed durable object class, in registration order.</summary>
    public IReadOnlyList<DurableObjectDescriptor> All { get; }

    /// <summary>The consumers of the alarms, one per class that implements <see cref="IDurableAlarm"/>.</summary>
    public IReadOnlyList<QueueHandlerDescriptor> Handlers { get; }

    /// <summary>The class whose build-written interface is <paramref name="interfaceType"/>.</summary>
    /// <exception cref="InvalidOperationException">No composed durable object has the interface.</exception>
    public DurableObjectDescriptor ForInterface(Type interfaceType) {
        return _byInterface.TryGetValue(interfaceType, out var descriptor)
            ? descriptor
            : throw new InvalidOperationException(
                $"The interface '{interfaceType.FullName}' belongs to no composed durable object: mark its class "
                + "[DurableObject(\"name\")], and compose its module and switch it on.");
    }

    /// <summary>The name of the messages of the alarms of <paramref name="descriptor"/>'s class.</summary>
    /// <exception cref="InvalidOperationException">The class does not implement <see cref="IDurableAlarm"/>.</exception>
    public static string AlarmOf(DurableObjectDescriptor descriptor) {
        return descriptor.HasAlarm
            ? AlarmName(descriptor.Name)
            : throw new InvalidOperationException(NoAlarm(descriptor.Name, descriptor.ObjectType));
    }

    /// <summary>The name of the messages of the alarms of the class stored as <paramref name="name"/>.</summary>
    public static string AlarmName(string name) {
        return name + ".alarm";
    }

    /// <summary>The refusal of an alarm in a class that cannot receive it (FR-027's runtime half).</summary>
    public static string NoAlarm(string name, Type objectType) {
        return $"The durable object '{name}' ({objectType.FullName}) cannot set an alarm: the class does not implement "
               + "IDurableAlarm, so nothing would run when the alarm is due. Implement IDurableAlarm.OnAlarmAsync.";
    }

    /// <summary>
    /// The consumer of the alarms of <paramref name="descriptor"/>'s class: the alarms of every class wait in one queue, so
    /// one pause and one limit are for all of them. Two messages of one object never run at the same time: the second would
    /// only wait for the object.
    /// </summary>
    public static QueueHandlerDescriptor AlarmConsumer(DurableObjectDescriptor descriptor) {
        return new QueueHandlerDescriptor {
            Name = AlarmName(descriptor.Name),
            Queues = [AlarmQueue],
            ExclusiveKeys = true,
            OpenAsync = static (_, messages, _) => new ValueTask<object>(DurableAlarm.Read(messages[0].Body)),
            DispatchAsync = descriptor.Accept(AlarmDispatch.Instance)
        };
    }

    // Runs a due alarm with the descriptor's key and state types, in the scope the queue's worker created for the run.
    private sealed class AlarmDispatch
        : IDurableObjectDescriptorVisitor<Func<IServiceProvider, object, CancellationToken, ValueTask<AppError?>>> {
        public static readonly AlarmDispatch Instance = new();

        public Func<IServiceProvider, object, CancellationToken, ValueTask<AppError?>> Visit<TKey, TState>(
            DurableObjectDescriptor<TKey, TState> descriptor) where TKey : notnull where TState : class {
            return (services, alarm, ct) => services.GetRequiredService<DurableObjectRuntime>()
                .RunAlarmAsync(descriptor, (DurableAlarm)alarm, ct);
        }
    }
}

/// <summary>The body of an alarm's message: the object's tenant (empty outside one) and the text of its key.</summary>
internal sealed record DurableAlarm(string Tenant, string Key) {
    public string Write() {
        return JsonSerializer.Serialize(this, DurableObjectsJson.Default.DurableAlarm);
    }

    public static DurableAlarm Read(string body) {
        return JsonSerializer.Deserialize(body, DurableObjectsJson.Default.DurableAlarm)
               ?? throw new JsonException("The body of a durable object's alarm is the JSON null.");
    }
}

/// <summary>The JSON metadata of the package's own stored values.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DurableAlarm))]
internal sealed partial class DurableObjectsJson : JsonSerializerContext;
