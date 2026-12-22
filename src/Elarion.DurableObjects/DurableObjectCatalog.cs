using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.DurableObjects;

/// <summary>
/// The durable objects of the composed modules (spec 0074): their descriptors by interface, for a handle, and the job of
/// each class with an alarm (plan, "The alarm"), which the job store's catalog takes in as any job.
/// </summary>
internal sealed class DurableObjectCatalog : IJobDescriptorSource {
    private readonly Dictionary<Type, DurableObjectDescriptor> _byInterface = [];
    private readonly Dictionary<DurableObjectDescriptor, JobDescriptor> _alarms = new(ReferenceEqualityComparer.Instance);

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
            if (descriptor.HasAlarm) _alarms.Add(descriptor, AlarmJobOf(descriptor));
        }

        All = all;
        Descriptors = [.. _alarms.Values];
    }

    /// <summary>Every composed durable object class, in registration order.</summary>
    public IReadOnlyList<DurableObjectDescriptor> All { get; }

    /// <summary>The jobs of the alarms, one per class that implements <see cref="IDurableAlarm"/>.</summary>
    public IReadOnlyList<JobDescriptor> Descriptors { get; }

    /// <summary>The class whose build-written interface is <paramref name="interfaceType"/>.</summary>
    /// <exception cref="InvalidOperationException">No composed durable object has the interface.</exception>
    public DurableObjectDescriptor ForInterface(Type interfaceType) {
        return _byInterface.TryGetValue(interfaceType, out var descriptor)
            ? descriptor
            : throw new InvalidOperationException(
                $"The interface '{interfaceType.FullName}' belongs to no composed durable object: mark its class "
                + "[DurableObject(\"name\")], and compose its module and switch it on.");
    }

    /// <summary>The job of the alarms of <paramref name="descriptor"/>'s class.</summary>
    /// <exception cref="InvalidOperationException">The class does not implement <see cref="IDurableAlarm"/>.</exception>
    public JobDescriptor AlarmJob(DurableObjectDescriptor descriptor) {
        return _alarms.TryGetValue(descriptor, out var job)
            ? job
            : throw new InvalidOperationException(NoAlarm(descriptor.Name, descriptor.ObjectType));
    }

    /// <summary>The name of the job of the alarms of the class stored as <paramref name="name"/>.</summary>
    public static string AlarmJobName(string name) {
        return name + ".alarm";
    }

    /// <summary>The refusal of an alarm in a class that cannot receive it (FR-027's runtime half).</summary>
    public static string NoAlarm(string name, Type objectType) {
        return $"The durable object '{name}' ({objectType.FullName}) cannot set an alarm: the class does not implement "
               + "IDurableAlarm, so nothing would run when the alarm is due. Implement IDurableAlarm.OnAlarmAsync.";
    }

    // One job per class (plan, "The alarm"): the class stands in for the command type, which no enqueue can name, and
    // the command holds the object's tenant and key. Keep: a set alarm lowers the due time of the job that waits. Its
    // key is unique across names and tenants, because the job store's index of running keys is global.
    private static JobDescriptor AlarmJobOf(DurableObjectDescriptor descriptor) {
        var dispatch = descriptor.Accept(AlarmDispatch.Instance);
        return new JobDescriptor {
            Name = AlarmJobName(descriptor.Name),
            Module = descriptor.Module,
            HandlerType = descriptor.ObjectType,
            CommandType = descriptor.ObjectType,
            WhenWaiting = WhenWaiting.Keep,
            RunsInTransaction = true,
            Key = command => new DurableObjectId(((DurableAlarmCommand)command).Tenant, descriptor.Name,
                ((DurableAlarmCommand)command).Key).AlarmJobKey,
            Serialize = static (command, _) =>
                JsonSerializer.Serialize((DurableAlarmCommand)command, DurableObjectsJson.Default.DurableAlarmCommand),
            Deserialize = static (text, _) =>
                JsonSerializer.Deserialize(text, DurableObjectsJson.Default.DurableAlarmCommand)
                ?? throw new JsonException("The command of a durable object's alarm is the JSON null."),
            DispatchAsync = dispatch
        };
    }

    // Runs a due alarm with the descriptor's key and state types, in the scope the job worker created for the run.
    private sealed class AlarmDispatch
        : IDurableObjectDescriptorVisitor<Func<IServiceProvider, object, CancellationToken, ValueTask<AppError?>>> {
        public static readonly AlarmDispatch Instance = new();

        public Func<IServiceProvider, object, CancellationToken, ValueTask<AppError?>> Visit<TKey, TState>(
            DurableObjectDescriptor<TKey, TState> descriptor) where TKey : notnull where TState : class {
            return (services, command, ct) => services.GetRequiredService<DurableObjectRuntime>()
                .RunAlarmAsync(descriptor, (DurableAlarmCommand)command, ct);
        }
    }
}

/// <summary>The command of an object's alarm job: the object's tenant (empty outside one) and the text of its key.</summary>
internal sealed record DurableAlarmCommand(string Tenant, string Key);

/// <summary>The JSON metadata of the package's own stored values.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DurableAlarmCommand))]
internal sealed partial class DurableObjectsJson : JsonSerializerContext;
