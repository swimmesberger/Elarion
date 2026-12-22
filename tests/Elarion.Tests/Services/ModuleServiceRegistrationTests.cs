using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions.Modules;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Services;

/// <summary>
/// A module's services, compiled by the real generators and resolved from a real host (spec 0089, FR-005, FR-006): a
/// module contract is the implementation the module registered, with nothing in front of it, and a module's
/// <c>BackgroundService</c> is the instance the host starts and stops.
/// </summary>
public sealed class ModuleServiceRegistrationTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Source =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;
        using Elarion.Tests.Services;
        using Microsoft.Extensions.Hosting;

        namespace Sample.Billing {
            [AppModule("Billing")]
            public static partial class BillingModule;

            [Service(typeof(IInvoiceTotals))]
            internal sealed class InvoiceTotals : IInvoiceTotals {
                public decimal Total(int invoice) => invoice * 10m;
            }

            [Service(Scope = ServiceScope.Singleton)]
            internal sealed class Sweeper : BackgroundService {
                public TaskCompletionSource Ran { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                protected override Task ExecuteAsync(CancellationToken stoppingToken) {
                    Ran.TrySetResult();
                    return Task.CompletedTask;
                }
            }
        }
        """;

    [Fact]
    public void AModuleContract_ResolvesToItsImplementation() {
        var assembly = CompileAndLoad();
        var services = Services(assembly);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var totals = scope.ServiceProvider.GetRequiredService<IInvoiceTotals>();

        totals.GetType().Should().Be(assembly.GetType("Sample.Billing.InvoiceTotals"));
        totals.Total(2).Should().Be(20m);
        // A plain registration: the composition document and the start check read the implementation from it.
        services.Should().ContainSingle(static descriptor => descriptor.ServiceType == typeof(IInvoiceTotals))
            .Which.ImplementationType.Should().Be(assembly.GetType("Sample.Billing.InvoiceTotals"));
    }

    [Fact]
    public async Task AModulesBackgroundService_IsStartedByTheHostAsItself() {
        var assembly = CompileAndLoad();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        foreach (var descriptor in Services(assembly)) builder.Services.Add(descriptor);
        using var host = builder.Build();
        var sweeperType = assembly.GetType("Sample.Billing.Sweeper")!;
        var sweeper = (BackgroundService)host.Services.GetRequiredService(sweeperType);

        await host.StartAsync(Ct);
        try {
            await ((TaskCompletionSource)sweeperType.GetProperty("Ran")!.GetValue(sweeper)!).Task.WaitAsync(Ct);
            host.Services.GetServices<IHostedService>().Should().ContainSingle()
                .Which.Should().BeSameAs(sweeper);
            sweeper.ExecuteTask.Should().NotBeNull("the host ran the BackgroundService's own loop");
        }
        finally {
            await host.StopAsync(Ct);
        }
    }

    private static ServiceCollection Services(Assembly assembly) {
        var services = new ServiceCollection();
        assembly.GetType("Sample.Billing.BillingServiceExtensions")!
            .GetMethod("AddBillingServices", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);
        return services;
    }

    private static Assembly? _compiled;

    private static Assembly CompileAndLoad() {
        if (_compiled is not null) return _compiled;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(IInvoiceTotals).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path));
        var compilation = CSharpCompilation.Create(
            "Elarion.Tests.ModuleServiceRegistration.Sample",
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
}

/// <summary>The module contract the sample module implements.</summary>
[ModuleContract]
public interface IInvoiceTotals {
    /// <summary>The total of an invoice.</summary>
    decimal Total(int invoice);
}
