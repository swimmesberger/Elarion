using System.Diagnostics;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Elarion.AspNetCore.SchemaGeneration.Tool;

/// <summary>
/// Watches the application build its host and reports the host once it has started. The host it starts is inert: no
/// server binds a port, no hosted service but the web host's own runs (the migration plan, the outbox, the job worker and
/// the start checks are all hosted services), and the lifetime waits for nothing. The application's code between <c>Build()</c> and
/// <c>Run()</c> runs, so the routes it maps — the prefix of the operations among them (ADR-0161) — are there to read.
/// </summary>
internal sealed class HostingListener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>,
    IDisposable {
    private const string HostingDiagnosticListenerName = "Microsoft.Extensions.Hosting";
    private const string HostBuildingEventName = "HostBuilding";
    private const string HostBuiltEventName = "HostBuilt";
    private const string WebHostServiceTypeName = "Microsoft.AspNetCore.Hosting.GenericWebHostService";

    private readonly IDisposable _allListenersSubscription;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly TaskCompletionSource<IHost> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _built;

    public HostingListener() {
        _allListenersSubscription = DiagnosticListener.AllListeners.Subscribe(this);
    }

    /// <summary>Completes with the application's host once it has started.</summary>
    public Task<IHost> Started => _started.Task;

    /// <summary>Whether the application built a host at all.</summary>
    public bool Built => _built;

    public void OnNext(DiagnosticListener value) {
        if (value.Name == HostingDiagnosticListenerName) _subscriptions.Add(value.Subscribe(this));
    }

    public void OnNext(KeyValuePair<string, object?> value) {
        switch (value.Key) {
            case HostBuildingEventName when value.Value is IHostBuilder builder:
                builder.ConfigureServices((_, services) => {
                    // Every hosted service but the web host's own, which builds the request pipeline (and with it the
                    // routes) and starts the no-op server.
                    for (var i = services.Count - 1; i >= 0; i--)
                        if (services[i].ServiceType == typeof(IHostedService)
                            && services[i].ImplementationType?.FullName != WebHostServiceTypeName)
                            services.RemoveAt(i);

                    services.RemoveAll<IHostLifetime>();
                    services.AddSingleton<IHostLifetime, NoopHostLifetime>();

                    services.RemoveAll<IServer>();
                    services.AddSingleton<IServer, NoopServer>();
                });
                break;
            case HostBuiltEventName when value.Value is IHost host:
                _built = true;
                host.Services.GetRequiredService<IHostApplicationLifetime>()
                    .ApplicationStarted.Register(() => _started.TrySetResult(host));
                break;
        }
    }

    public void OnCompleted() {
    }

    public void OnError(Exception error) {
    }

    public void Dispose() {
        foreach (var subscription in _subscriptions) subscription.Dispose();

        _allListenersSubscription.Dispose();
    }
}
