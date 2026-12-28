using Elarion.Abstractions;
using Elarion.Abstractions.Contracts;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Idempotency;

/// <summary>
/// The names under which the keys of the idempotent commands are kept: the one <see cref="IdempotentAttribute.Operation"/>
/// declares, or the full name of the request type. A command whose name changes runs again for a key it has seen.
/// </summary>
internal sealed class IdempotencyStoredContracts(IServiceProvider services) : IStoredContracts {
    public IReadOnlyList<StoredContract> Contracts => [
        .. services.GetKeyedServices<HandlerMetadata>(KeyedService.AnyKey)
            // On anything but a command the attribute does nothing (ELIDEM002).
            .Where(static handler => typeof(ICommand).IsAssignableFrom(handler.RequestType))
            .Select(static handler => handler.GetAttribute<IdempotentAttribute>() is { } idempotent
                ? idempotent.Operation ?? NameOf(handler.RequestType)
                : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Select(static name => new StoredContract { Kind = StoredContractKinds.IdempotencyKeys, Name = name })
    ];

    /// <summary>The name of a command that declares none.</summary>
    public static string NameOf(Type request) {
        return request.FullName ?? request.Name;
    }
}
