using System.Collections.Immutable;
using System.Globalization;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// <c>[DurableObject]</c> (spec 0074, FR-001 to FR-006, FR-013, FR-015, FR-027): a class with the attribute gets an
/// interface, a handle and a descriptor, registered with its module behind the module's switch, and its state's JSON
/// metadata in the module's; a class the runtime cannot make an object of is <c>ELDUR001</c>, a method the interface cannot
/// carry <c>ELDUR002</c>, a member that can change <c>ELDUR003</c>; a <c>[ReadsOnly]</c> method that changes the object is
/// <c>ELDUR004</c>, an alarm without <c>IDurableAlarm</c> <c>ELDUR005</c>.
/// </summary>
public sealed class DurableObjectGeneratorTests {
    private const string Preamble =
        """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.DurableObjects;
        using Elarion.Abstractions.Modules;

        #nullable enable
        namespace Sample.Devices {
            [AppModule("Devices")]
            public static class DevicesModule { }

            public sealed record Pending(string Code, DateTimeOffset ExpiresAt, int WrongAttempts);

            public enum Outcome { Paired, WrongCode, Expired }

            public interface IClock { DateTimeOffset Now { get; } }

        """;

    private const string Pairing =
        """
            [DurableObject("devices.pairing")]
            public sealed class Pairing(IDurableObjectContext<Guid, Pending> self, IClock clock, IServiceProvider services)
                : IDurableAlarm {
                public ValueTask<Result> StartAsync(string code, TimeSpan validFor, CancellationToken ct) {
                    var expiresAt = clock.Now + validFor;
                    self.State = new Pending(code, expiresAt, 0);
                    self.SetAlarm(expiresAt);
                    return new(Result.Success());
                }

                public ValueTask<Result<Outcome>> RedeemAsync(string code, CancellationToken ct) {
                    if (self.State is not { } pending) return new(Outcome.Expired);
                    if (code != pending.Code) return new(Outcome.WrongCode);
                    self.Clear();
                    return new(Outcome.Paired);
                }

                [ReadsOnly]
                public ValueTask<Result<DateTimeOffset?>> ExpiresAtAsync(CancellationToken ct) => new(self.State?.ExpiresAt);

                public ValueTask<Result> OnAlarmAsync(CancellationToken ct) {
                    self.Clear();
                    return new(Result.Success());
                }
            }
        }
        """;

    [Fact]
    public void Spec0074_FR003_AnObject_GetsAnInterfaceWithItsPublicMethods_ButNotOnAlarmAsync() {
        var source = File(Run(Preamble + Pairing), "Sample_Devices_Pairing.DurableObject.g.cs");

        source.Should().Contain("public interface IPairing")
            .And.Contain(
                "global::System.Threading.Tasks.ValueTask<global::Elarion.Abstractions.Result> StartAsync(string code, global::System.TimeSpan validFor, global::System.Threading.CancellationToken ct);")
            .And.Contain(
                "global::System.Threading.Tasks.ValueTask<global::Elarion.Abstractions.Result<global::Sample.Devices.Outcome>> RedeemAsync(string code, global::System.Threading.CancellationToken ct);")
            .And.Contain(
                "global::System.Threading.Tasks.ValueTask<global::Elarion.Abstractions.Result<global::System.DateTimeOffset?>> ExpiresAtAsync(global::System.Threading.CancellationToken ct);")
            .And.NotContain("OnAlarmAsync")
            .And.NotContain("System.Reflection");
    }

    [Fact]
    public void Spec0074_FR003_FR015_TheHandle_PassesEachCallToTheRuntime_WithAStaticLambda_AndArgumentsAsOneValue() {
        var source = File(Run(Preamble + Pairing), "Sample_Devices_Pairing.DurableObject.g.cs");

        source.Should().Contain("internal sealed class PairingDurableObjectHandle : IPairing")
            .And.Contain(
                "return _calls.CallAsync(Descriptor, StartAsyncMethod, _key, (code, validFor), static (instance, args, token) => ((global::Sample.Devices.Pairing)instance).StartAsync(args.Item1, args.Item2, token), ct);")
            .And.Contain(
                "return _calls.CallAsync(Descriptor, RedeemAsyncMethod, _key, code, static (instance, args, token) => ((global::Sample.Devices.Pairing)instance).RedeemAsync(args, token), ct);")
            .And.Contain(
                "return _calls.CallAsync(Descriptor, ExpiresAtAsyncMethod, _key, default(global::System.ValueTuple), static (instance, args, token) => ((global::Sample.Devices.Pairing)instance).ExpiresAtAsync(token), ct);");
    }

    [Fact]
    public void Spec0074_FR013_FR015_TheDescriptor_CreatesTheInstanceFromTheCallersScope_AndListsTheReadsOnlyMethods() {
        var source = File(Run(Preamble + Pairing), "Sample_Devices_Pairing.DurableObject.g.cs");

        source.Should().Contain(
                "public static readonly global::Elarion.Abstractions.DurableObjects.DurableObjectDescriptor<global::System.Guid, global::Sample.Devices.Pending> Descriptor = new()")
            .And.Contain("Name = \"devices.pairing\",")
            .And.Contain("Module = \"Devices\",")
            .And.Contain("ObjectType = typeof(global::Sample.Devices.Pairing),")
            .And.Contain("InterfaceType = typeof(global::Sample.Devices.IPairing),")
            .And.Contain("HasAlarm = true,")
            .And.Contain("Methods = new global::Elarion.Abstractions.DurableObjects.DurableObjectMethod[] { StartAsyncMethod, RedeemAsyncMethod, ExpiresAtAsyncMethod },")
            .And.Contain("ExpiresAtAsyncMethod = new(\"ExpiresAtAsync\") { ReadsOnly = true };")
            .And.Contain("StartAsyncMethod = new(\"StartAsync\");")
            .And.Contain(
                "Create = static (services, context) => new global::Sample.Devices.Pairing(context, global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Sample.Devices.IClock>(services), services),")
            .And.Contain(
                "StateJson = static options => (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<global::Sample.Devices.Pending>)options.GetTypeInfo(typeof(global::Sample.Devices.Pending)),")
            .And.Contain("CreateHandle = static (calls, key) => new global::Sample.Devices.PairingDurableObjectHandle(calls, key)");
    }

    [Fact]
    public void ADR0323_TheConstructor_GetsAServiceByItsKey_AndAnOptionalOneOnlyWhenItIsThere() {
        var source = File(Run(Preamble +
                              """
                                  [DurableObject("devices.counter")]
                                  public sealed class Counter(
                                      IDurableObjectContext<int, Pending> self,
                                      [Microsoft.Extensions.DependencyInjection.FromKeyedServices("line")] IClock line,
                                      IClock? spare = null) {
                                      public ValueTask<Result> TickAsync(CancellationToken ct) => new(Result.Success());
                                  }
                              }
                              """), "Sample_Devices_Counter.DurableObject.g.cs");

        source.Should().Contain(
            "new global::Sample.Devices.Counter(context, "
            + "global::Microsoft.Extensions.DependencyInjection.ServiceProviderKeyedServiceExtensions.GetRequiredKeyedService<global::Sample.Devices.IClock>(services, \"line\"), "
            + "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<global::Sample.Devices.IClock>(services))");
    }

    [Fact]
    public void Spec0074_FR028_TheDescriptor_IsRegisteredWithItsModule_WithTheUseOfTheCapability() {
        var result = Run(Preamble + Pairing);

        File(result, "DevicesDurableObjectExtensions.g.cs").Should()
            .Contain("public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection AddDevicesDurableObjects(")
            .And.Contain(
                "services.AddSingleton<global::Elarion.Abstractions.DurableObjects.DurableObjectDescriptor>(global::Sample.Devices.PairingDurableObjectHandle.Descriptor);");
        File(result, "Sample_Devices_DevicesModuleElarionModuleServices.DurableObjectUses.g.cs").Should().Contain(
            "Capability = global::Elarion.Abstractions.Hosting.ElarionCapability.DurableObjects, Module = \"Devices\", Handler = \"Pairing\"");
        Generated(result).Should()
            .Contain("static partial void AddDurableObjects(global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)")
            .And.Contain("global::Sample.Devices.DevicesDurableObjectExtensions.AddDevicesDurableObjects(services);")
            .And.Contain("        AddDurableObjects(services);");
    }

    [Fact]
    public void Spec0074_FR028_TheState_GetsItsJsonMetadataInTheModules() {
        Generated(Run(Preamble + Pairing)).Should()
            .Contain("if (type == typeof(global::Sample.Devices.Pending))");
    }

    [Fact]
    public void Spec0074_FR003_AMethodWithoutAToken_GetsOne_ATaskIsWrapped_AndManyArgumentsGoAsATuple() {
        var source = File(Run(Preamble +
                              """
                                  [DurableObject("devices.counter")]
                                  public sealed class Counter(IDurableObjectContext<int, Pending> self) {
                                      public Task<Result<int>> AddAsync(int by) => Task.FromResult(Result<int>.Success(by));

                                      public ValueTask<Result> WideAsync(int a, int b, int c, int d, int e, int f, int g, int h,
                                          string? note = null, Outcome outcome = Outcome.Expired, CancellationToken ct = default) =>
                                          new(Result.Success());

                                      public ValueTask<Result<IReadOnlyList<Pending>>> AllAsync(List<int>[] ids, CancellationToken ct) =>
                                          new(Result<IReadOnlyList<Pending>>.Success(Array.Empty<Pending>()));
                                  }
                              }
                              """), "Sample_Devices_Counter.DurableObject.g.cs");

        source.Should()
            .Contain(
                "global::System.Threading.Tasks.Task<global::Elarion.Abstractions.Result<int>> AddAsync(int by, global::System.Threading.CancellationToken cancellationToken = default);")
            .And.Contain(
                "return _calls.CallAsync(Descriptor, AddAsyncMethod, _key, by, static (instance, args, token) => new global::System.Threading.Tasks.ValueTask<global::Elarion.Abstractions.Result<int>>(((global::Sample.Devices.Counter)instance).AddAsync(args)), cancellationToken).AsTask();")
            .And.Contain("string? note = null, global::Sample.Devices.Outcome outcome = (global::Sample.Devices.Outcome)2, global::System.Threading.CancellationToken ct = default")
            .And.Contain("args.Item8, args.Item9, args.Item10, token)")
            .And.Contain("HasAlarm = false,")
            .And.Contain("DurableObjectDescriptor<int, global::Sample.Devices.Pending>");
    }

    [Theory]
    [InlineData("\"\"", "it is empty")]
    [InlineData("\"devices pairing\"", "' ' is not allowed")]
    [InlineData("\"9devices\"", "starts with a letter")]
    public void Spec0074_FR001_AnInvalidName_IsELDUR001_SayingWhy(string name, string reason) {
        var result = Run(Object($"[DurableObject({name})]"), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELDUR001");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Devices.Subject").And.Contain(reason);
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("DevicesDurableObjectExtensions.g.cs"));
    }

    [Fact]
    public void Spec0074_FR001_ANameOf122Characters_LeavesRoomForTheAlarmsJob_AndOneMoreIsELDUR001() {
        var name = "devices." + new string('a', 114);

        Run(Object($"[DurableObject(\"{name}\")]")).Diagnostics.Should().BeEmpty();
        var diagnostic = Run(Object($"[DurableObject(\"{name}a\")]"), expectErrors: true).Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELDUR001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("longer than 122 characters")
            .And.Contain(name + "a.alarm");
    }

    [Theory]
    [InlineData("public abstract class Subject(IDurableObjectContext<string, Pending> self) { }", "it is abstract")]
    [InlineData("public sealed class Subject<T>(IDurableObjectContext<string, Pending> self) { }", "it is generic")]
    [InlineData("public sealed class Subject(IClock clock) { }", "takes no IDurableObjectContext")]
    [InlineData("public sealed class Subject(IDurableObjectContext<string, Pending> a, IDurableObjectContext<string, Pending> b) { }",
        "more than one IDurableObjectContext")]
    [InlineData("""
                public sealed class Subject {
                    public Subject(IDurableObjectContext<string, Pending> self) { }
                    public Subject(IDurableObjectContext<string, Pending> self, IClock clock) { }
                }
                """, "it has 2 public constructors")]
    [InlineData("public sealed class Subject { private Subject() { } }", "it has 0 public constructors")]
    public void Spec0074_FR001_AClassTheRuntimeCannotMake_IsELDUR001_SayingWhy(string declaration, string reason) {
        var result = Run(Preamble + "[DurableObject(\"devices.subject\")]\n" + declaration + "\n}\n", expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELDUR001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
    }

    [Fact]
    public void Spec0074_FR001_ANestedClass_IsELDUR001() {
        var result = Run(Preamble +
                         """
                             public static class Outer {
                                 [DurableObject("devices.subject")]
                                 public sealed class Subject(IDurableObjectContext<string, Pending> self) { }
                             }
                         }
                         """, expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture)
            .Should().Contain("it is nested in 'Outer'");
    }

    [Fact]
    public void Spec0074_FR001_TwoObjectsOfOneName_AreBothReported_AndNeitherIsRegistered() {
        var result = Run(Preamble +
                         """
                             [DurableObject("devices.subject")]
                             public sealed class One(IDurableObjectContext<string, Pending> self) { }

                             [DurableObject("devices.subject")]
                             public sealed class Two(IDurableObjectContext<string, Pending> self) { }
                         }
                         """, expectErrors: true);

        result.Diagnostics.Should().HaveCount(2).And.OnlyContain(static d => d.Id == "ELDUR001");
        result.Diagnostics.Select(static d => d.GetMessage(CultureInfo.InvariantCulture)).Should()
            .Contain(static m => m.Contains("'Sample.Devices.One'") && m.Contains("also the name of 'Sample.Devices.Two'"))
            .And.Contain(static m => m.Contains("'Sample.Devices.Two'") && m.Contains("also the name of 'Sample.Devices.One'"));
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("DevicesDurableObjectExtensions.g.cs"));
    }

    [Fact]
    public void Spec0074_FR001_AnObjectUnderNoModule_IsELDUR001() {
        var result = Run(Preamble.Replace("[AppModule(\"Devices\")]", string.Empty) + Pairing, expectErrors: true);

        result.Diagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture)
            .Should().Contain("under no [AppModule]");
    }

    [Theory]
    [InlineData("string")]
    [InlineData("Guid")]
    [InlineData("long")]
    [InlineData("int")]
    [InlineData("short")]
    [InlineData("ulong")]
    public void Spec0074_FR005_AStringAGuidOrAnIntegralKey_IsAccepted(string key) {
        Run(Object("[DurableObject(\"devices.subject\")]", key)).Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("DateTime")]
    [InlineData("decimal")]
    [InlineData("Pending")]
    [InlineData("Outcome")]
    public void Spec0074_FR005_AnotherKey_IsELDUR001(string key) {
        var result = Run(Object("[DurableObject(\"devices.subject\")]", key), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELDUR001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("is not a string, a Guid or an integral type");
    }

    [Theory]
    [InlineData("public Task<Result> Do(CancellationToken ct) => Task.FromResult(Result.Success());")]
    [InlineData("public Task<Result<Pending>> Do(CancellationToken ct) => Task.FromResult(Result<Pending>.Success(new Pending(\"c\", default, 0)));")]
    [InlineData("public ValueTask<Result<int[]>> Do(IReadOnlyList<Pending> all, Outcome? outcome, Dictionary<string, int> counts) => new(Result<int[]>.Success(new int[0]));")]
    [InlineData("internal ValueTask Hidden() => default;")]
    [InlineData("public static ValueTask Helper() => default;")]
    public void Spec0074_FR004_AMethodThatAnswersAResultAndTakesValues_IsAccepted(string method) {
        Run(Object("[DurableObject(\"devices.subject\")]", members: method)).Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("public ValueTask Do() => default;", "does not return ValueTask<Result>")]
    [InlineData("public Task Do() => Task.CompletedTask;", "does not return ValueTask<Result>")]
    [InlineData("public ValueTask<int> Do() => new(1);", "does not return ValueTask<Result>")]
    [InlineData("public Result Do() => Result.Success();", "does not return ValueTask<Result>")]
    [InlineData("public ValueTask<Result> Do(Func<int> code) => new(Result.Success());", "is the delegate 'Func<int>'")]
    [InlineData("public ValueTask<Result> Do(List<Action> code) => new(Result.Success());", "has a type argument that is the delegate")]
    [InlineData("public ValueTask<Result> Do(ref int count) => new(Result.Success());", "is passed by reference")]
    [InlineData("public ValueTask<Result> Do(object value) => new(Result.Success());", "is an object")]
    [InlineData("public ValueTask<Result> Do(System.IO.Stream body) => new(Result.Success());", "is the stream")]
    [InlineData("public ValueTask<Result> Do(IAsyncEnumerable<int> items) => new(Result.Success());", "is the stream")]
    [InlineData("public ValueTask<Result> Do(IServiceProvider services) => new(Result.Success());", "is a service provider")]
    [InlineData("public ValueTask<Result> Do(Task<int> pending) => new(Result.Success());", "is the task")]
    [InlineData("public ValueTask<Result<Func<int>>> Do() => new(Result<Func<int>>.Success(() => 1));", "its answer is the delegate")]
    [InlineData("public ValueTask<Result> Do<T>(T value) => new(Result.Success());", "it is generic")]
    [InlineData("public ValueTask<Result> Do(CancellationToken a, CancellationToken b) => new(Result.Success());",
        "more than one CancellationToken")]
    [InlineData("public ValueTask<Result> Do(int a) => new(Result.Success());\n public ValueTask<Result> Do(string b) => new(Result.Success());",
        "it overloads another public method 'Do'")]
    public void Spec0074_FR004_AMethodTheInterfaceCannotCarry_IsELDUR002_SayingWhy(string method, string reason) {
        var result = Run(Object("[DurableObject(\"devices.subject\")]", members: method), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELDUR002");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Do'").And.Contain("Sample.Devices.Subject")
            .And.Contain(reason);
        result.GeneratedTrees.Should().NotContain(static tree => tree.FilePath.EndsWith("DevicesDurableObjectExtensions.g.cs"));
    }

    [Theory]
    [InlineData("private int _count;", "Field '_count'")]
    [InlineData("private static int _calls;", "Field '_calls'")]
    [InlineData("public int Count { get; set; }", "Property 'Count'")]
    [InlineData("public string Name { get; private set; } = \"\";", "Property 'Name'")]
    public void Spec0074_FR006_AMemberThatCanChangeAfterConstruction_IsTheWarningELDUR003(string member, string named) {
        var result = Run(Object("[DurableObject(\"devices.subject\")]", members: member), expectErrors: true);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELDUR003");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(named).And.Contain("each call creates the instance anew");
        result.GeneratedTrees.Should().Contain(static tree => tree.FilePath.EndsWith("DevicesDurableObjectExtensions.g.cs"),
            "a warning does not keep the object out of its module");
    }

    [Theory]
    [InlineData("private readonly int _limit = 5;")]
    [InlineData("private const int Limit = 5;")]
    [InlineData("public int Limit { get; init; }")]
    [InlineData("public int Limit { get; } = 5;")]
    [InlineData("public int Twice => 2;")]
    public void Spec0074_FR006_AMemberThatCannotChange_IsNotReported(string member) {
        Run(Object("[DurableObject(\"devices.subject\")]", members: member)).Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("self.State = new Pending(\"c\", default, 0);", "assigns the state")]
    [InlineData("self.State ??= new Pending(\"c\", default, 0);", "assigns the state")]
    [InlineData("self.Clear();", "calls Clear")]
    [InlineData("self.SetAlarm(default);", "calls SetAlarm")]
    [InlineData("self.ClearAlarm();", "calls ClearAlarm")]
    [InlineData("Action change = () => self.Clear(); change();", "calls Clear")]
    [InlineData("Forget();", "calls Clear in 'Forget'")]
    public async Task Spec0074_FR013_AReadsOnlyMethodThatChangesTheObject_IsELDUR004(string statement, string what) {
        var diagnostics = await AnalyzeAsync(ReadsOnly(statement));

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELDUR004");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'PeekAsync'").And.Contain("Sample.Devices.Subject")
            .And.Contain(what);
    }

    [Fact]
    public async Task Spec0074_FR013_AReadsOnlyMethodThatReads_AndAMethodWithoutItThatChanges_AreNotReported() {
        var diagnostics = await AnalyzeAsync(ReadsOnly("var seen = self.State?.Code ?? self.AlarmAt?.ToString();"));

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0074_FR027_SettingAnAlarmInAClassWithoutIDurableAlarm_IsELDUR005() {
        var diagnostics = await AnalyzeAsync(ReadsOnly("var seen = self.State;", alarm: false, change: "self.SetAlarm(default);"));

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELDUR005");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Sample.Devices.Subject").And.Contain("IDurableAlarm");
    }

    [Fact]
    public async Task Spec0074_FR027_SettingAnAlarmInAClassWithIDurableAlarm_OrClearingOneWithout_IsNotReported() {
        (await AnalyzeAsync(ReadsOnly("var seen = self.State;", alarm: true, change: "self.SetAlarm(default);")))
            .Should().BeEmpty();
        (await AnalyzeAsync(ReadsOnly("var seen = self.State;", alarm: false, change: "self.ClearAlarm();")))
            .Should().BeEmpty();
    }

    [Fact]
    public void IrrelevantEdit_ReusesDurableObjectOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new DurableObjectRegistrationGenerator(), Preamble + Pairing, "DurableObjects", "DurableObjectsCombined");
    }

    // A class with a [ReadsOnly] method whose body runs statement; change runs in a method without it.
    private static string ReadsOnly(string statement, bool alarm = true, string change = "self.State = null;") {
        return Preamble +
               $$"""
                     [DurableObject("devices.subject")]
                     public sealed class Subject(IDurableObjectContext<string, Pending> self){{(alarm ? " : IDurableAlarm" : "")}} {
                         public ValueTask<Result> ChangeAsync(CancellationToken ct) {
                             {{change}}
                             return new(Result.Success());
                         }

                         [ReadsOnly]
                         public ValueTask<Result> PeekAsync(CancellationToken ct) {
                             {{statement}}
                             return new(Result.Success());
                         }

                         private void Forget() => self.Clear();
                 {{(alarm ? "        public ValueTask<Result> OnAlarmAsync(CancellationToken ct) => new(Result.Success());" : "")}}
                     }
                 }
                 """;
    }

    private static string Object(string attribute, string key = "string", string members = "") {
        return Preamble +
               $$"""
                     {{attribute}}
                     public sealed class Subject(IDurableObjectContext<{{key}}, Pending> self) {
                         {{members}}

                         public ValueTask<Result> TouchAsync(CancellationToken ct) => new(Result.Success());
                     }
                 }
                 """;
    }

    private static CSharpCompilation Compile(string source) {
        var ct = TestContext.Current.CancellationToken;
        return CSharpCompilation.Create(
            "DurableObjectGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: ct)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    // Runs the generator with the module services generator, as a real build does, and asserts that the source and
    // everything generated compile, unless the test expects a diagnostic.
    private static GeneratorDriverRunResult Run(string source, bool expectErrors = false) {
        var ct = TestContext.Current.CancellationToken;
        var compilation = Compile(source);
        if (!expectErrors)
            compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new DurableObjectRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator()],
            parseOptions: new CSharpParseOptions(LanguageVersion.Preview));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        var result = driver.GetRunResult();
        if (!expectErrors) {
            result.Diagnostics.Should().BeEmpty();
            output.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        }

        return result;
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source) {
        var ct = TestContext.Current.CancellationToken;
        var compilation = Compile(source);
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var diagnostics = await compilation.WithAnalyzers([new DurableObjectMethodAnalyzer()]).GetAnalyzerDiagnosticsAsync(ct);
        return [.. diagnostics.OrderBy(static d => d.Location.SourceSpan.Start)];
    }

    private static string Generated(GeneratorDriverRunResult result) {
        return string.Concat(result.GeneratedTrees.Select(static tree => tree.GetText().ToString()));
    }

    private static string File(GeneratorDriverRunResult result, string name) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), name, StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();
    }
}
