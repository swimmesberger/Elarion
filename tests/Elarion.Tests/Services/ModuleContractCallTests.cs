using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions.Modules;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Services;

/// <summary>
/// A module contract implemented by a plain service of another module, compiled by the real generators and called
/// through the container (ADR-0172): while the host tracks module code, the implementation runs as its own module's code,
/// across awaits and the steps of an async sequence, and the caller is its own module again as soon as the call returns;
/// a host that does not track module code gets the implementation itself.
/// </summary>
public sealed class ModuleContractCallTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Source =
        """
        using System;
        using System.Collections.Generic;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;
        using Elarion.Tests.Services;

        namespace Sample.Billing {
            [AppModule("Billing")]
            public static partial class BillingModule;

            [Service(typeof(IModuleCodeProbe))]
            internal sealed class Probe : IModuleCodeProbe {
                public Type? Now() => ModuleCode.Current;

                public async Task<Type?> AfterAwaitAsync() {
                    await Task.Yield();
                    return ModuleCode.Current;
                }

                public async ValueTask<Type?> AfterValueTaskAwaitAsync() {
                    await Task.Yield();
                    return ModuleCode.Current;
                }

                public async IAsyncEnumerable<Type?> StepsAsync() {
                    yield return ModuleCode.Current;
                    await Task.Yield();
                    yield return ModuleCode.Current;
                }
            }
        }
        """;

    [Fact]
    public async Task ACallThroughTheContract_RunsAsTheCallee_AndTheCallerIsItselfAfterwards() {
        var (probe, implementation) = Resolve(tracked: true);

        using (ModuleCode.Enter(typeof(ModuleContractCallTests))) {
            probe.Now().Should().Be(implementation);
            ModuleCode.Current.Should().Be(typeof(ModuleContractCallTests));

            (await probe.AfterAwaitAsync()).Should().Be(implementation);
            ModuleCode.Current.Should().Be(typeof(ModuleContractCallTests));

            (await probe.AfterValueTaskAwaitAsync()).Should().Be(implementation);
            ModuleCode.Current.Should().Be(typeof(ModuleContractCallTests));

            await foreach (var step in probe.StepsAsync().WithCancellation(Ct)) {
                step.Should().Be(implementation);
                ModuleCode.Current.Should().Be(typeof(ModuleContractCallTests),
                    "the caller reads each element as itself");
            }

            ModuleCode.Current.Should().Be(typeof(ModuleContractCallTests));
        }

        ModuleCode.Current.Should().BeNull();
    }

    [Fact]
    public void AHostThatDoesNotTrackModuleCode_GetsTheImplementationItself() {
        var (probe, implementation) = Resolve(tracked: false);

        probe.GetType().Should().Be(implementation);
        using (ModuleCode.Enter(typeof(ModuleContractCallTests)))
            probe.Now().Should().Be(typeof(ModuleContractCallTests));
    }

    private static (IModuleCodeProbe Probe, Type Implementation) Resolve(bool tracked) {
        var assembly = CompileAndLoad();
        var services = new ServiceCollection();
        if (tracked) services.AddSingleton(ModuleCodeTracking.Instance);
        assembly.GetType("Sample.Billing.BillingServiceExtensions")!
            .GetMethod("AddBillingServices", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);

        var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        return (scope.ServiceProvider.GetRequiredService<IModuleCodeProbe>(), assembly.GetType("Sample.Billing.Probe")!);
    }

    private static Assembly? _compiled;

    private static Assembly CompileAndLoad() {
        if (_compiled is not null) return _compiled;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(IModuleCodeProbe).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path));
        var compilation = CSharpCompilation.Create(
            "Elarion.Tests.ModuleContractCall.Sample",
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

/// <summary>The module contract the sample module implements: each member reports the module code it ran as.</summary>
[ModuleContract]
public interface IModuleCodeProbe {
    /// <summary>The module code while the call runs.</summary>
    Type? Now();

    /// <summary>The module code after the implementation awaited.</summary>
    Task<Type?> AfterAwaitAsync();

    /// <summary>The module code after the implementation awaited, through a value task.</summary>
    ValueTask<Type?> AfterValueTaskAwaitAsync();

    /// <summary>The module code at each step of an async sequence, one before and one after an await.</summary>
    IAsyncEnumerable<Type?> StepsAsync();
}
