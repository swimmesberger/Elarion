using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Hosting.Defaults;

/// <summary>
/// What a host registered itself before the defaults run stays (spec 0155, FR-013), for a battery that registers several
/// contracts of which the host brought one. The battery's own registration method replaces what it finds, because a call the
/// host writes is meant to win; a default the host never called is not.
/// </summary>
internal static class HostRegistrations {
    /// <summary>
    /// Runs <paramref name="register"/>, and puts back what was registered for each of <paramref name="contracts"/> before,
    /// in place of what it registered for them.
    /// </summary>
    public static void Keep(IServiceCollection services, Action<IServiceCollection> register, params ReadOnlySpan<Type> contracts) {
        List<ServiceDescriptor>? own = null;
        foreach (var descriptor in services)
            if (!descriptor.IsKeyedService && contracts.Contains(descriptor.ServiceType))
                (own ??= []).Add(descriptor);

        register(services);
        if (own is null) return;

        for (var i = services.Count - 1; i >= 0; i--) {
            var descriptor = services[i];
            if (!descriptor.IsKeyedService && own.Exists(kept => kept.ServiceType == descriptor.ServiceType)) services.RemoveAt(i);
        }

        foreach (var descriptor in own) services.Add(descriptor);
    }
}
