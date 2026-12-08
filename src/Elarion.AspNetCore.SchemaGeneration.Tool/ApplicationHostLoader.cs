using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.AspNetCore.SchemaGeneration.Tool;

/// <summary>
/// Runs the application's entry point until its host has started (inert: see <see cref="HostingListener"/>), hands the
/// started host to the export, and stops it again. Code the application runs between <c>Build()</c> and <c>Run()</c>
/// runs here too, as under ASP.NET Core's build-time OpenAPI generation: work that needs infrastructure belongs in a
/// hosted service or behind <c>OperationSchemaGeneration.IsRunning</c>.
/// </summary>
internal sealed class ApplicationHostLoader(string assemblyPath) : IAsyncDisposable, IDisposable {
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);

    private readonly DependencyResolverScope _dependencyResolver = new(assemblyPath);

    public async Task RunAsync(string[] applicationArguments, Func<IHost, Task> export) {
        using var listener = new HostingListener();

        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
        var entryPoint = assembly.EntryPoint
                         ?? throw new InvalidOperationException($"Assembly '{assemblyPath}' does not have an entry point.");

        // On its own thread: a synchronous Main blocks in app.Run() until the export stops the host.
        var entry = Task.Run(() => InvokeEntryPointAsync(entryPoint, applicationArguments));
        if (await Task.WhenAny(listener.Started, entry).ConfigureAwait(false) == entry) {
            await entry.ConfigureAwait(false);
            throw new InvalidOperationException(listener.Built
                ? "The application built its host and returned without starting it. The schema export reads the "
                  + "operations once app.Run() starts the host."
                : "The application entry point exited without building a Microsoft.Extensions.Hosting host.");
        }

        var host = await listener.Started.ConfigureAwait(false);
        try {
            await export(host).ConfigureAwait(false);
        }
        finally {
            host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            if (await Task.WhenAny(entry, Task.Delay(StopTimeout)).ConfigureAwait(false) == entry && entry.IsFaulted)
                await Console.Error.WriteLineAsync(
                        $"warning ELARIONRPCGEN: the application failed after the export stopped it: {entry.Exception?.GetBaseException().Message}")
                    .ConfigureAwait(false);
        }
    }

    private static async Task InvokeEntryPointAsync(MethodInfo entryPoint, string[] applicationArguments) {
        var parameters = entryPoint.GetParameters();
        object? result;
        try {
            result = parameters.Length switch {
                0 => entryPoint.Invoke(null, null),
                1 when parameters[0].ParameterType == typeof(string[]) => entryPoint.Invoke(null,
                    [applicationArguments]),
                _ => throw new InvalidOperationException(
                    $"Application entry point '{entryPoint.DeclaringType?.FullName}.{entryPoint.Name}' has an unsupported signature.")
            };
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) {
            // Surface the application's real startup failure instead of reflection's opaque
            // "Exception has been thrown by the target of an invocation."
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw; // unreachable
        }

        switch (result) {
            case Task<int> intTask:
                _ = await intTask.ConfigureAwait(false);
                break;
            case Task task:
                await task.ConfigureAwait(false);
                break;
        }
    }

    public ValueTask DisposeAsync() {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose() {
        _dependencyResolver.Dispose();
    }
}
