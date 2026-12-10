using System.Collections.Concurrent;
using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions.Modules;
using Elarion.Generators;
using Elarion.Modules;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Services;

/// <summary>
/// A module's hosted services, compiled by the real generators and run by a real host (ADR-0181): while the host tracks
/// module code, a module's <c>BackgroundService</c> starts, loops and stops as its module's code, and so does what it
/// starts (an awaited continuation, a <c>Task.Run</c>, a timer); a lifecycle service's lifecycle calls too. A kernel
/// hosted service runs as no module's code, a host that does not track module code gets the service itself, and a
/// failing module loop still stops the host.
/// </summary>
public sealed class ModuleHostedServiceTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Source =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;
        using Elarion.Tests.Services;
        using Microsoft.Extensions.Hosting;

        namespace Sample.Sweeping {
            [AppModule("Sweeping")]
            public static partial class SweepingModule;

            [Service(Scope = ServiceScope.Singleton)]
            internal sealed class Sweeper(HostedModuleCodeLog log) : BackgroundService {
                private Timer? _timer;

                public override Task StartAsync(CancellationToken cancellationToken) {
                    log.Add("start", ModuleCode.Current);
                    return base.StartAsync(cancellationToken);
                }

                protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
                    log.Add("execute", ModuleCode.Current);
                    await Task.Yield();
                    log.Add("after await", ModuleCode.Current);
                    await Task.Run(() => log.Add("task", ModuleCode.Current), stoppingToken);
                    _timer = new Timer(_ => log.Add("timer", ModuleCode.Current), null, 0, Timeout.Infinite);
                }

                public override Task StopAsync(CancellationToken cancellationToken) {
                    log.Add("stop", ModuleCode.Current);
                    return base.StopAsync(cancellationToken);
                }

                public override void Dispose() {
                    _timer?.Dispose();
                    base.Dispose();
                }
            }

            [Service(Scope = ServiceScope.Singleton)]
            internal sealed class Lifecycle(HostedModuleCodeLog log) : IHostedLifecycleService {
                public Task StartingAsync(CancellationToken cancellationToken) => Log("starting");
                public Task StartAsync(CancellationToken cancellationToken) => Log("lifecycle start");
                public Task StartedAsync(CancellationToken cancellationToken) => Log("started");
                public Task StoppingAsync(CancellationToken cancellationToken) => Log("stopping");
                public Task StopAsync(CancellationToken cancellationToken) => Log("lifecycle stop");
                public Task StoppedAsync(CancellationToken cancellationToken) => Log("stopped");

                private Task Log(string step) {
                    log.Add(step, ModuleCode.Current);
                    return Task.CompletedTask;
                }
            }
        }

        namespace Sample.Faulty {
            [AppModule("Faulty")]
            public static partial class FaultyModule;

            [Service(Scope = ServiceScope.Singleton)]
            internal sealed class FailingLoop : BackgroundService {
                protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
                    await Task.Yield();
                    throw new InvalidOperationException("The module's loop failed.");
                }
            }
        }

        namespace Sample.Kernel {
            [Service(Scope = ServiceScope.Singleton)]
            internal sealed class KernelLoop(HostedModuleCodeLog log) : BackgroundService {
                protected override Task ExecuteAsync(CancellationToken stoppingToken) {
                    log.Add("kernel", ModuleCode.Current);
                    return Task.CompletedTask;
                }
            }
        }
        """;

    [Fact]
    public async Task AModulesBackgroundService_AndWhatItStarts_RunAsItsModuleCode_WhenTheHostTracksIt() {
        var assembly = CompileAndLoad();
        var log = new HostedModuleCodeLog();
        using var host = Build(assembly, log, tracked: true, "Sweeping");

        await host.StartAsync(Ct);
        ModuleCode.Current.Should().BeNull("the host's own code is outside the module once the start returns");
        await log.WaitForAsync("timer", Ct);
        await host.StopAsync(Ct);

        var sweeper = assembly.GetType("Sample.Sweeping.Sweeper")!;
        var lifecycle = assembly.GetType("Sample.Sweeping.Lifecycle")!;
        log.CodeOf("start").Should().Be(sweeper);
        log.CodeOf("execute").Should().Be(sweeper);
        log.CodeOf("after await").Should().Be(sweeper);
        log.CodeOf("task").Should().Be(sweeper);
        log.CodeOf("timer").Should().Be(sweeper);
        log.CodeOf("stop").Should().Be(sweeper);
        foreach (var step in new[] { "starting", "lifecycle start", "started", "stopping", "lifecycle stop", "stopped" })
            log.CodeOf(step).Should().Be(lifecycle, step);
    }

    [Fact]
    public async Task AKernelHostedService_RunsAsNoModulesCode() {
        var assembly = CompileAndLoad();
        var log = new HostedModuleCodeLog();
        using var host = Build(assembly, log, tracked: true, module: null);

        await host.StartAsync(Ct);
        await log.WaitForAsync("kernel", Ct);
        await host.StopAsync(Ct);

        log.CodeOf("kernel").Should().BeNull();
    }

    [Fact]
    public async Task AHostThatDoesNotTrackModuleCode_GetsTheHostedServiceItself() {
        var assembly = CompileAndLoad();
        var log = new HostedModuleCodeLog();
        using var host = Build(assembly, log, tracked: false, "Sweeping");

        host.Services.GetServices<IHostedService>().Select(static s => s.GetType().FullName)
            .Should().Equal("Sample.Sweeping.Lifecycle", "Sample.Sweeping.Sweeper");
        await host.StartAsync(Ct);
        await log.WaitForAsync("timer", Ct);
        await host.StopAsync(Ct);

        log.CodeOf("execute").Should().BeNull();
        log.CodeOf("timer").Should().BeNull();
    }

    [Fact]
    public async Task AFailingModuleLoop_StillStopsTheHost() {
        var assembly = CompileAndLoad();
        using var host = Build(assembly, new HostedModuleCodeLog(), tracked: true, "Faulty");
        var hosted = host.Services.GetServices<IHostedService>().Single();
        hosted.Should().BeAssignableTo<BackgroundService>("the host observes a BackgroundService's loop");

        await host.StartAsync(Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var shutdown = () => host.WaitForShutdownAsync(timeout.Token);

        // The host stops on the loop's failure and reports it when it has stopped.
        await shutdown.Should().ThrowAsync<InvalidOperationException>().WithMessage("The module's loop failed.");
        ((BackgroundService)hosted).ExecuteTask!.IsFaulted.Should().BeTrue();
    }

    [Fact]
    public void For_ReturnsTheServiceItself_WithoutTracking() {
        var service = new NoopHostedService();
        using var provider = new ServiceCollection().BuildServiceProvider();

        ModuleHostedService.For(provider, typeof(NoopHostedService), service).Should().BeSameAs(service);
    }

    private static IHost Build(Assembly assembly, HostedModuleCodeLog log, bool tracked, string? module) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton(log);
        if (tracked) builder.Services.AddSingleton(ModuleCodeTracking.Instance);
        if (module is null)
            Invoke(assembly, "Sample.Kernel.KernelLoopServiceRegistration", "AddKernelLoopService", builder.Services);
        else
            Invoke(assembly, $"Sample.{module}.{module}ServiceExtensions", $"Add{module}Services", builder.Services);
        return builder.Build();
    }

    private static void Invoke(Assembly assembly, string type, string method, IServiceCollection services) {
        assembly.GetType(type)!.GetMethod(method, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [services]);
    }

    private static Assembly? _compiled;

    private static Assembly CompileAndLoad() {
        if (_compiled is not null) return _compiled;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(HostedModuleCodeLog).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path));
        var compilation = CSharpCompilation.Create(
            "Elarion.Tests.ModuleHostedService.Sample",
            [CSharpSyntaxTree.ParseText(Source, parseOptions, cancellationToken: Ct)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
        var driver = CSharpGeneratorDriver.Create(
                new ModuleServiceRegistrationGenerator(),
                new ModuleDefaultServicesGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, Ct);
        diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();

        using var stream = new MemoryStream();
        var emit = output.Emit(stream, cancellationToken: Ct);
        emit.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();
        emit.Success.Should().BeTrue();
        return _compiled = Assembly.Load(stream.ToArray());
    }

    private sealed class NoopHostedService : IHostedService {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

/// <summary>What the sample's hosted services saw: each step with the module code it ran as.</summary>
public sealed class HostedModuleCodeLog {
    private readonly ConcurrentDictionary<string, Type?> _steps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _waiting = new(StringComparer.Ordinal);

    /// <summary>Records that <paramref name="step"/> ran as <paramref name="code"/>.</summary>
    public void Add(string step, Type? code) {
        _steps[step] = code;
        Waiting(step).TrySetResult();
    }

    /// <summary>The module code <paramref name="step"/> ran as.</summary>
    public Type? CodeOf(string step) {
        _steps.ContainsKey(step).Should().BeTrue($"the step '{step}' ran");
        return _steps[step];
    }

    /// <summary>Waits until <paramref name="step"/> ran.</summary>
    public Task WaitForAsync(string step, CancellationToken cancellationToken) {
        return Waiting(step).Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
    }

    private TaskCompletionSource Waiting(string step) {
        return _waiting.GetOrAdd(step, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
