using Elarion.Abstractions.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Modules;

/// <summary>
/// Runs a module's hosted service as its module's code (<see cref="ModuleCode"/>, ADR-0181): the generated registration
/// of a module's <c>[Service]</c> that is an <see cref="IHostedService"/> or a <see cref="BackgroundService"/> hands the
/// host the service through <see cref="For"/>. While the host tracks module code (it enforces module boundaries), the
/// host gets a wrapper that enters the service's module code around <c>StartAsync</c> and <c>StopAsync</c> (and the
/// <see cref="IHostedLifecycleService"/> calls), so what they start, the <c>ExecuteAsync</c> loop of a
/// <see cref="BackgroundService"/>, a timer, a <c>Task.Run</c>, carries the module through the execution context and its
/// statements run under the module's database role. A host that does not track module code gets the service itself.
/// </summary>
/// <remarks>
/// A <see cref="BackgroundService"/> is wrapped by a <see cref="BackgroundService"/> that hands the host the inner
/// service's <see cref="BackgroundService.ExecuteTask"/>, so the host still observes a failing loop and applies its
/// <c>BackgroundServiceExceptionBehavior</c>. Like the contract forwarders, the wrapper enters the module code without an
/// async state machine: the inner call starts inside the scope, so every continuation it schedules carries the module,
/// and the host's own code is outside it again when the call returns.
/// </remarks>
public static class ModuleHostedService {
    /// <summary>
    /// The hosted service the host runs for <paramref name="service"/>: a wrapper that runs it as the module code of
    /// <paramref name="code"/> while <paramref name="services"/> holds <see cref="ModuleCodeTracking"/>, otherwise
    /// <paramref name="service"/> itself.
    /// </summary>
    /// <param name="services">The root provider.</param>
    /// <param name="code">The hosted service's type, whose module it runs as.</param>
    /// <param name="service">The hosted service instance.</param>
    /// <returns>The hosted service to register with the host.</returns>
    public static IHostedService For(IServiceProvider services, Type code, IHostedService service) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(service);
        if (services.GetService<ModuleCodeTracking>() is null) return service;

        return service is BackgroundService background
            ? new Background(code, background)
            : new Hosted(code, service);
    }

    private static Task Run(Type code, Func<Task> call) {
        using var scope = ModuleCode.Enter(code);
        return call();
    }

    private static Task Lifecycle(Type code, IHostedService service,
        Func<IHostedLifecycleService, Task> call) {
        return service is IHostedLifecycleService lifecycle ? Run(code, () => call(lifecycle)) : Task.CompletedTask;
    }

    private sealed class Hosted(Type code, IHostedService inner) : IHostedLifecycleService {
        public Task StartAsync(CancellationToken cancellationToken) {
            return Run(code, () => inner.StartAsync(cancellationToken));
        }

        public Task StopAsync(CancellationToken cancellationToken) {
            return Run(code, () => inner.StopAsync(cancellationToken));
        }

        public Task StartingAsync(CancellationToken cancellationToken) {
            return Lifecycle(code, inner, s => s.StartingAsync(cancellationToken));
        }

        public Task StartedAsync(CancellationToken cancellationToken) {
            return Lifecycle(code, inner, s => s.StartedAsync(cancellationToken));
        }

        public Task StoppingAsync(CancellationToken cancellationToken) {
            return Lifecycle(code, inner, s => s.StoppingAsync(cancellationToken));
        }

        public Task StoppedAsync(CancellationToken cancellationToken) {
            return Lifecycle(code, inner, s => s.StoppedAsync(cancellationToken));
        }
    }

    // A BackgroundService, so the host awaits the inner loop's ExecuteTask and applies its exception behavior. The
    // container disposes the inner service, which it created; the wrapper's own Dispose has nothing to cancel.
    private sealed class Background(Type code, BackgroundService inner) : BackgroundService, IHostedLifecycleService {
        public override Task? ExecuteTask => inner.ExecuteTask;

        public override Task StartAsync(CancellationToken cancellationToken) {
            return Run(code, () => inner.StartAsync(cancellationToken));
        }

        public override Task StopAsync(CancellationToken cancellationToken) {
            return Run(code, () => inner.StopAsync(cancellationToken));
        }

        public Task StartingAsync(CancellationToken cancellationToken) {
            return Lifecycle(code, inner, s => s.StartingAsync(cancellationToken));
        }

        public Task StartedAsync(CancellationToken cancellationToken) {
            return Lifecycle(code, inner, s => s.StartedAsync(cancellationToken));
        }

        public Task StoppingAsync(CancellationToken cancellationToken) {
            return Lifecycle(code, inner, s => s.StoppingAsync(cancellationToken));
        }

        public Task StoppedAsync(CancellationToken cancellationToken) {
            return Lifecycle(code, inner, s => s.StoppedAsync(cancellationToken));
        }

        // Never runs: StartAsync is the inner service's.
        protected override Task ExecuteAsync(CancellationToken stoppingToken) {
            return Task.CompletedTask;
        }
    }
}
