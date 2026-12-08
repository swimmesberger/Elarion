using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The contract call (ADR-0172): a module's <c>[Service]</c> registered under a module contract gets a generated
/// forwarder that runs each call as the implementation's module code, registered in front of the implementation only
/// while the host tracks module code.
/// </summary>
public sealed class ModuleContractCallGeneratorTests {
    private const string Billing =
        """
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;

        namespace Sample.Billing {
            [AppModule("Billing")]
            public static partial class BillingModule;
        }
        """;

    [Fact]
    public void AModuleContract_GetsAForwarder_ThatEntersTheImplementation_AroundEveryKindOfMember() {
        var result = Generate(Billing +
                              """

                              namespace Sample.Billing {
                                  [ModuleContract]
                                  public interface IInvoices {
                                      Task<decimal> TotalAsync(string id, CancellationToken ct);
                                      ValueTask CloseAsync(string id, CancellationToken ct);
                                      int Count();
                                      void Touch(string id);
                                      IAsyncEnumerable<string> OpenAsync(CancellationToken ct);
                                  }

                                  [Service(typeof(IInvoices))]
                                  internal sealed class Invoices : IInvoices {
                                      public Task<decimal> TotalAsync(string id, CancellationToken ct) => Task.FromResult(1m);
                                      public ValueTask CloseAsync(string id, CancellationToken ct) => default;
                                      public int Count() => 0;
                                      public void Touch(string id) { }
                                      public async IAsyncEnumerable<string> OpenAsync(CancellationToken ct) {
                                          await Task.Yield();
                                          yield return "a";
                                      }
                                  }
                              }
                              """);

        var registration = Source(result, "Sample_Billing_Invoices.g.cs");
        const string enter =
            "using var __moduleCode = global::Elarion.Abstractions.Modules.ModuleCode.Enter(typeof(global::Sample.Billing.Invoices));";

        registration.Should().Contain("""
                                                  typeof(global::Sample.Billing.Invoices),
                                                  typeof(global::Sample.Billing.Invoices),
                                      """.Replace("\r\n", "\n"), "the class is the anchor the forwarder wraps");
        registration.Should().Contain("""
                                              services.Add(new global::Elarion.Modules.ModuleContractServiceDescriptor(
                                                  typeof(global::Sample.Billing.IInvoices),
                                                  typeof(global::Sample.Billing.Invoices),
                                                  static sp => sp.GetService<global::Elarion.Abstractions.Modules.ModuleCodeTracking>() is null
                                                      ? (object)sp.GetRequiredService<global::Sample.Billing.Invoices>()
                                                      : new ContractCall_Sample_Billing_IInvoices(sp.GetRequiredService<global::Sample.Billing.Invoices>()),
                                                  ServiceLifetime.Scoped));
                                      """.Replace("\r\n", "\n"));
        registration.Should().Contain(
            "private sealed class ContractCall_Sample_Billing_IInvoices : global::Sample.Billing.IInvoices");
        registration.Should().Contain($$"""
                                                global::System.Threading.Tasks.Task<decimal> global::Sample.Billing.IInvoices.TotalAsync(string id, global::System.Threading.CancellationToken ct)
                                                {
                                                    {{enter}}
                                                    return this.__inner.TotalAsync(id, ct);
                                                }
                                        """.Replace("\r\n", "\n"), "a task needs no async forwarder: it starts inside the scope");
        registration.Should().Contain($$"""
                                                global::System.Threading.Tasks.ValueTask global::Sample.Billing.IInvoices.CloseAsync(string id, global::System.Threading.CancellationToken ct)
                                                {
                                                    {{enter}}
                                                    return this.__inner.CloseAsync(id, ct);
                                                }
                                        """.Replace("\r\n", "\n"));
        registration.Should().Contain($$"""
                                                int global::Sample.Billing.IInvoices.Count()
                                                {
                                                    {{enter}}
                                                    return this.__inner.Count();
                                                }
                                        """.Replace("\r\n", "\n"));
        registration.Should().Contain($$"""
                                                void global::Sample.Billing.IInvoices.Touch(string id)
                                                {
                                                    {{enter}}
                                                    this.__inner.Touch(id);
                                                }
                                        """.Replace("\r\n", "\n"));
        registration.Should().Contain($$"""
                                                global::System.Collections.Generic.IAsyncEnumerable<string> global::Sample.Billing.IInvoices.OpenAsync(global::System.Threading.CancellationToken ct)
                                                {
                                                    {{enter}}
                                                    return new global::Elarion.Modules.ModuleCodeAsyncEnumerable<string>(this.__inner.OpenAsync(ct), typeof(global::Sample.Billing.Invoices));
                                                }
                                        """.Replace("\r\n", "\n"), "an async iterator runs after the call returns, step by step");
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ContractsOfAContractAssembly_AndExtensionPoints_AreForwarded_PlainInterfacesAreNot() {
        var contracts = Reference(
            """
            using Elarion.Abstractions.Modules;

            [assembly: ModuleContracts("Billing")]

            namespace Sample.Billing.Contract {
                public interface ITotals {
                    decimal Total(string id);
                }

                [ExtensionPoint]
                public interface IInvoiceRule {
                    string? Refuse(string id);
                }
            }
            """);

        var result = Generate(Billing +
                              """

                              namespace Sample.Billing {
                                  public interface IPlain {
                                      void Run();
                                  }

                                  [Service]
                                  internal sealed class Totals : Sample.Billing.Contract.ITotals, IPlain {
                                      public decimal Total(string id) => 0m;
                                      public void Run() { }
                                  }

                                  [Service]
                                  internal sealed class Plain : IPlain {
                                      public void Run() { }
                                  }
                              }

                              namespace Sample.Shipping {
                                  [AppModule("Shipping")]
                                  public static partial class ShippingModule;

                                  [Service]
                                  internal sealed class NoWeekendInvoices : Sample.Billing.Contract.IInvoiceRule {
                                      public string? Refuse(string id) => null;
                                  }
                              }
                              """, contracts);

        var totals = Source(result, "Sample_Billing_Totals.g.cs");
        var plain = Source(result, "Sample_Billing_Plain.g.cs");
        var rule = Source(result, "Sample_Shipping_NoWeekendInvoices.g.cs");

        totals.Should().Contain("new ContractCall_Sample_Billing_Contract_ITotals(");
        totals.Should().Contain("""
                                            typeof(global::Sample.Billing.IPlain),
                                            sp => sp.GetRequiredService<global::Sample.Billing.Totals>(),
                                """.Replace("\r\n", "\n"), "a plain interface resolves the one instance, unwrapped");
        totals.Should().NotContain("ContractCall_Sample_Billing_IPlain");
        rule.Should().Contain("ModuleCode.Enter(typeof(global::Sample.Shipping.NoWeekendInvoices))",
            "a contribution to another module's extension point is the contributor's code");
        rule.Should().Contain("string? global::Sample.Billing.Contract.IInvoiceRule.Refuse(string id)");
        plain.Should().NotContain("ContractCall");
        plain.Should().Contain("""
                                           typeof(global::Sample.Billing.IPlain),
                                           typeof(global::Sample.Billing.Plain),
                               """.Replace("\r\n", "\n"), "a service without a contract registers exactly as before");
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AServiceOutsideEveryModule_ImplementingAContract_RunsAsItsCaller_AndGetsNoForwarder() {
        var result = Generate(Billing +
                              """

                              namespace Sample.Billing {
                                  [ModuleContract]
                                  public interface IClock {
                                      System.DateTimeOffset Now();
                                  }
                              }

                              namespace Sample.Shared {
                                  [Service]
                                  internal sealed class SystemClock : Sample.Billing.IClock {
                                      public System.DateTimeOffset Now() => System.DateTimeOffset.UnixEpoch;
                                  }
                              }
                              """);

        var registration = Source(result, "Sample_Shared_SystemClock.g.cs");

        registration.Should().NotContain("ContractCall");
        registration.Should().Contain("""
                                                  typeof(global::Sample.Billing.IClock),
                                                  typeof(global::Sample.Shared.SystemClock),
                                      """.Replace("\r\n", "\n"));
    }

    [Fact]
    public void EveryMemberShape_CompilesWithoutAWarning() {
        var result = Generate(Billing +
                              """

                              namespace Sample.Billing {
                                  using System;
                                  using System.Diagnostics.CodeAnalysis;

                                  public interface IBase {
                                      string Describe();
                                      void Overload(int value);
                                  }

                                  public interface IShadow {
                                      int Count { get; }
                                  }

                                  public class Entity { }

                                  [ModuleContract]
                                  public interface IShapes : IBase, IShadow {
                                      new int Count { get; }
                                      void Overload(string value);
                                      void Overload(int value, params string[] rest);
                                      bool TryFind(string key, [MaybeNullWhen(false)] out string value);
                                      void Swap(ref int left, in int right, ref readonly int third);
                                      ref int Slot(int index);
                                      [return: NotNullIfNotNull(nameof(fallback))]
                                      string? OrDefault(string? fallback);
                                      T? First<T>(T? value);
                                      T Keep<T>(T value) where T : class?;
                                      T? Maybe<T>(T value) where T : class;
                                      T? Value<T>(T value) where T : struct;
                                      TEntity? Load<TEntity>(TEntity? entity) where TEntity : Entity;
                                      T NotNull<T>(T value) where T : notnull;
                                      void @event(int @class);
                                      int Span(ReadOnlySpan<int> values);
                                      string Name { get; set; }
                                      int this[int index] { get; }
                                      event EventHandler? Changed;
                                      string Greeting() => "hello " + Describe();
                                      (int Count, string Label) Tuple();
                                  }

                                  [Service]
                                  internal sealed class Shapes : IShapes {
                                      private int _slot;
                                      public int Count => 0;
                                      int IShadow.Count => 1;
                                      public string Describe() => "shapes";
                                      public void Overload(int value) { }
                                      public void Overload(string value) { }
                                      public void Overload(int value, params string[] rest) { }
                                      public bool TryFind(string key, [MaybeNullWhen(false)] out string value) { value = null; return false; }
                                      public void Swap(ref int left, in int right, ref readonly int third) { }
                                      public ref int Slot(int index) => ref _slot;
                                      [return: NotNullIfNotNull(nameof(fallback))]
                                      public string? OrDefault(string? fallback) => fallback;
                                      public T? First<T>(T? value) => value;
                                      public T Keep<T>(T value) where T : class? => value;
                                      public T? Maybe<T>(T value) where T : class => value;
                                      public T? Value<T>(T value) where T : struct => value;
                                      public TEntity? Load<TEntity>(TEntity? entity) where TEntity : Entity => entity;
                                      public T NotNull<T>(T value) where T : notnull => value;
                                      public void @event(int @class) { }
                                      public int Span(ReadOnlySpan<int> values) => values.Length;
                                      public string Name { get; set; } = "";
                                      public int this[int index] => index;
                                      public event EventHandler? Changed { add { } remove { } }
                                      public (int Count, string Label) Tuple() => (0, "");
                                  }
                              }
                              """, warningsInGeneratedCode: false);

        var registration = Source(result, "Sample_Billing_Shapes.g.cs");

        registration.Should().Contain("int global::Sample.Billing.IShadow.Count");
        registration.Should().Contain("return ((global::Sample.Billing.IShadow)this.__inner).Count;",
            "a hidden base member is reached through its own interface");
        registration.Should().Contain("string global::Sample.Billing.IShapes.Greeting()",
            "a default member is forwarded, so an implementation that overrides it is called");
        registration.Should().Contain("void global::Sample.Billing.IShapes.@event(int @class)");
        registration.Should().Contain(
            "bool global::Sample.Billing.IShapes.TryFind(string key, [global::System.Diagnostics.CodeAnalysis.MaybeNullWhenAttribute(false)] out string value)");
        registration.Should().Contain("return ref this.__inner.Slot(index);");
        registration.Should().Contain("T? global::Sample.Billing.IShapes.First<T>(T? value) where T : default");
        registration.Should().Contain("T? global::Sample.Billing.IShapes.Maybe<T>(T value) where T : class\n");
        registration.Should().Contain("T global::Sample.Billing.IShapes.Keep<T>(T value)\n",
            "a clause only says how T? reads, and no other constraint may be repeated");
        registration.Should().Contain("event global::System.EventHandler? global::Sample.Billing.IShapes.Changed");
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AContractTheForwarderCannotImplement_IsReported_AndRegisteredAsBefore() {
        var result = Generate(Billing +
                              """

                              namespace Sample.Billing {
                                  [ModuleContract]
                                  public interface IParser {
                                      static abstract IParser Create();
                                      int Parse(string text);
                                  }

                                  [Service]
                                  internal sealed class Parser : IParser {
                                      public static IParser Create() => new Parser();
                                      public int Parse(string text) => 0;
                                  }
                              }
                              """, failOnGeneratorDiagnostics: false);

        var registration = Source(result, "Sample_Billing_Parser.g.cs");

        registration.Should().NotContain("ContractCall");
        result.Diagnostics.Should().ContainSingle().Which.Should().Match<Diagnostic>(d =>
            d.Id == "ELSG021" && d.Severity == DiagnosticSeverity.Warning &&
            d.GetMessage().Contains("'Create' is a static abstract or virtual member"));
    }

    [Fact]
    public void ContractCalls_IrrelevantEdit_ReusesPipeline() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new ModuleServiceRegistrationGenerator(),
            Billing +
            """

            namespace Sample.Billing {
                [ModuleContract]
                public interface IInvoices {
                    Task<decimal> TotalAsync(string id, CancellationToken ct);
                }

                [Service]
                internal sealed class Invoices : IInvoices {
                    public Task<decimal> TotalAsync(string id, CancellationToken ct) => Task.FromResult(1m);
                }
            }
            """,
            "Services",
            "ServicesCombined");
    }

    private static GeneratorDriverRunResult Generate(
        string source,
        MetadataReference? reference = null,
        bool warningsInGeneratedCode = true,
        bool failOnGeneratorDiagnostics = true) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ModuleContractCallGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            reference is null ? CreateMetadataReferences() : [.. CreateMetadataReferences(), reference],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
        compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ModuleServiceRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            optionsProvider: new RootNamespaceOptions("Sample"));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        var result = driver.GetRunResult();

        if (failOnGeneratorDiagnostics)
            result.Diagnostics.Should().BeEmpty();

        var generatedTrees = result.GeneratedTrees.ToHashSet();
        output.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error ||
                        (!warningsInGeneratedCode && d.Severity == DiagnosticSeverity.Warning &&
                         d.Location.SourceTree is { } tree && generatedTrees.Contains(tree)))
            .Should().BeEmpty();
        return result;
    }

    private static MetadataReference Reference(string source) {
        var compilation = CSharpCompilation.Create(
            "Sample.Billing.Contract",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
        compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return compilation.ToMetadataReference();
    }

    private static string Source(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static MetadataReference[] CreateMetadataReferences() {
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
