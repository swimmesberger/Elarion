using AwesomeAssertions;
using Elarion.Abstractions.DurableObjects;
using Elarion.Abstractions.Hosting;
using Elarion.DurableObjects;
using Elarion.Hosting;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.DurableObjects;

/// <summary>
/// The parts of the durable object runtime that need no database (spec 0074): keys, the wait in memory, the context of a
/// call, the catalog with the alarms' consumers, and the refusal of a host that is not on PostgreSQL (FR-028).
/// </summary>
public sealed class DurableObjectUnitTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Spec0074_FR005_AKey_IsStoredAsInvariantText_AndReadBack() {
        var guid = Guid.NewGuid();

        DurableObjectKeys.Format("a:b").Should().Be("a:b");
        DurableObjectKeys.Format(guid).Should().Be(guid.ToString("D"));
        DurableObjectKeys.Format(-42L).Should().Be("-42");
        DurableObjectKeys.Format(7).Should().Be("7");
        DurableObjectKeys.Parse<Guid>(guid.ToString("D")).Should().Be(guid);
        DurableObjectKeys.Parse<int>("7").Should().Be(7);
        DurableObjectKeys.Parse<string>("x").Should().Be("x");
    }

    [Fact]
    public void Spec0074_FR005_AnIntegralKey_IsPassedAsALong_AndMustFitTheDeclaredType() {
        DurableObjectKeys.TryConvert(5L, out int five).Should().BeTrue();
        five.Should().Be(5);
        DurableObjectKeys.TryConvert(Guid.NewGuid(), out int _).Should().BeFalse();
        var tooLarge = () => DurableObjectKeys.TryConvert(long.MaxValue, out int _);
        tooLarge.Should().Throw<OverflowException>();
    }

    [Fact]
    public void Spec0074_FR005_AHandleOfTheWrongKeyType_IsRefused_NamingTheKeyType() {
        var catalog = new DurableObjectCatalog([CounterDurableObjectHandle.Descriptor, PairingDurableObjectHandle.Descriptor]);

        catalog.ForInterface(typeof(IPairing)).Should().BeSameAs(PairingDurableObjectHandle.Descriptor);
        var unknown = () => catalog.ForInterface(typeof(IDisposable));
        unknown.Should().Throw<InvalidOperationException>().WithMessage("*'System.IDisposable'*[DurableObject*");
    }

    [Fact]
    public async Task Spec0074_FR012_TheWaitInMemory_LetsOneCallIn_AndTimesOutTheNext() {
        var gate = new DurableObjectGate();

        var first = await gate.EnterAsync("o", TimeSpan.FromSeconds(1), Ct);
        var second = await gate.EnterAsync("o", TimeSpan.FromMilliseconds(50), Ct);
        var other = await gate.EnterAsync("p", TimeSpan.FromMilliseconds(50), Ct);

        first.Should().NotBeNull();
        second.Should().BeNull("the object is held by a call of this process");
        other.Should().NotBeNull("another object does not wait");
        var waiting = gate.EnterAsync("o", TimeSpan.FromSeconds(10), Ct).AsTask();
        first!.Dispose();
        using (var third = await waiting) third.Should().NotBeNull();
        other!.Dispose();
        gate.Count.Should().Be(0, "an object nobody waits for or holds costs nothing");
    }

    [Fact]
    public void Spec0074_FR013_AReadsOnlyCallsContext_RefusesEveryChange_NamingTheMethod() {
        var context = new DurableObjectContext<Guid, Pending>(PairingDurableObjectHandle.Descriptor, Guid.NewGuid(), null, null,
            "AlarmAtAsync");

        Action[] changes = [
            () => context.State = new Pending("1", DateTimeOffset.UtcNow, 0),
            context.Clear,
            () => context.SetAlarm(DateTimeOffset.UtcNow),
            context.ClearAlarm
        ];

        foreach (var change in changes)
            change.Should().Throw<InvalidOperationException>().WithMessage("*'AlarmAtAsync'*'tests.pairing'*[ReadsOnly]*");
    }

    [Fact]
    public void Spec0074_FR027_AnAlarmInAClassWithoutIDurableAlarm_Throws() {
        var context = new DurableObjectContext<string, CounterState>(CounterDurableObjectHandle.Descriptor, "k", null, null, null);

        var act = () => context.SetAlarm(DateTimeOffset.UtcNow);

        act.Should().Throw<InvalidOperationException>().WithMessage("*'tests.counter'*IDurableAlarm*");
    }

    [Fact]
    public void Spec0074_FR022_SetAndClear_AreRecorded_AndTheContextEndsWithItsCall() {
        var context = new DurableObjectContext<Guid, Pending>(PairingDurableObjectHandle.Descriptor, Guid.NewGuid(), null,
            DateTimeOffset.UnixEpoch, null);
        var at = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.FromHours(2));

        context.AlarmAt.Should().Be(DateTimeOffset.UnixEpoch);
        context.SetAlarm(at);
        context.AlarmAt.Should().Be(at).And.Subject!.Value.Offset.Should().Be(TimeSpan.Zero);
        context.AlarmSet.Should().BeTrue();
        context.Clear();
        context.AlarmSet.Should().BeFalse();
        context.AlarmChanged.Should().BeTrue();
        context.FinalAlarm.Should().BeNull();
        context.End();

        var late = () => context.State;
        late.Should().Throw<InvalidOperationException>().WithMessage("*after its call ended*");
    }

    [Fact]
    public void Spec0074_FR026_AClassWithAnAlarm_HasOneConsumer_InTheQueueOfAllAlarms() {
        var catalog = new DurableObjectCatalog([CounterDurableObjectHandle.Descriptor, PairingDurableObjectHandle.Descriptor]);

        var consumer = catalog.Handlers.Should().ContainSingle().Subject;
        consumer.Name.Should().Be("tests.pairing.alarm");
        consumer.Queues.Should().Equal(DurableObjectCatalog.AlarmQueue);
        consumer.ExclusiveKeys.Should().BeTrue();
        DurableObjectCatalog.AlarmOf(PairingDurableObjectHandle.Descriptor).Should().Be(consumer.Name);
        new DurableObjectId("acme", "tests.pairing", "k:1").AlarmKey.Should().Be("tests.pairing:4:acme:k:1", "the key names the class and the tenant");
        new DurableObjectId("", "tests.pairing", "4:acme:k:1").AlarmKey.Should().NotBe(new DurableObjectId("acme", "tests.pairing", "k:1").AlarmKey);
        var alarm = new DurableAlarm("acme", "k:1");
        DurableAlarm.Read(alarm.Write()).Should().Be(alarm);
    }

    [Fact]
    public void Spec0074_FR001_TwoClassesWithOneName_AreRefused() {
        var twin = new DurableObjectDescriptor<string, CounterState> {
            Name = Counter.Name,
            Module = "Other",
            ObjectType = typeof(DurableObjectUnitTests),
            InterfaceType = typeof(IDisposable),
            Methods = [],
            Create = static (_, _) => new object(),
            StateJson = static options => (System.Text.Json.Serialization.Metadata.JsonTypeInfo<CounterState>)
                options.GetTypeInfo(typeof(CounterState)),
            CreateHandle = static (_, _) => new object()
        };

        var act = () => new DurableObjectCatalog([CounterDurableObjectHandle.Descriptor, twin]);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*share the name '{Counter.Name}'*");
    }

    [Fact]
    public async Task Spec0074_FR028_AHostOnSqliteWithADurableObject_RefusesToStart_NamingTheObjectAndTheDatabase() {
        var path = Path.Combine(Path.GetTempPath(), $"elarion-durable-{Guid.NewGuid():N}.db");
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, elarion => elarion.UseSqlite($"Data Source={path}"),
            static elarion => {
                elarion.Services.AddSingleton<DurableObjectDescriptor>(CounterDurableObjectHandle.Descriptor);
                DurableObjectsPackageDefaults.Register(elarion);
            },
            static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*durable object '{Counter.Name}'*needs PostgreSQL*runs on SQLite*");
        File.Delete(path);
    }

    [Fact]
    public void Spec0074_FR028_AHostWithAModulesObjects_ButWithoutTheRuntime_RefusesToBuild_NamingTheClassAndThePackage() {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
        ElarionComposition.Compose(builder,
            static elarion => elarion.UseDatabase(new ElarionDatabase {
                Kind = ElarionDatabaseKind.PostgreSql, ConnectionString = "Host=unused"
            }),
            // The module's generated registration, which records the use of the capability for each of its objects.
            static elarion => DurableObjectTestsModuleElarionModuleServices.RecordUses(elarion.Services, false),
            static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "The host cannot start:*Class Counter of module DurableObjectTests (and 2 more) is a durable object, and no "
            + "IDurableObjects is registered: reference Elarion.DurableObjects, and run the host on PostgreSQL (UsePostgreSql).*");
    }

    [Theory]
    [InlineData(ElarionDatabaseKind.Sqlite, "SQLite")]
    [InlineData(ElarionDatabaseKind.InMemory, "no SQL database (UseInMemory)")]
    public void Spec0074_FR028_AHostWithAModulesObjects_NotOnPostgreSql_RefusesToBuild_NamingTheClassAndTheDatabase(
        ElarionDatabaseKind kind, string database) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
        ElarionComposition.Compose(builder,
            elarion => elarion.UseDatabase(new ElarionDatabase { Kind = kind, ConnectionString = "Data Source=unused" }),
            static elarion => DurableObjectTestsModuleElarionModuleServices.RecordUses(elarion.Services, false),
            static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage(
            $"*Class Counter of module DurableObjectTests (and 2 more) is a durable object, which needs PostgreSQL, but the "
            + $"host runs on {database}:*Run the host on PostgreSQL (UsePostgreSql)*");
    }

    [Fact]
    public void Spec0074_FR028_AHostWithoutADurableObject_IsNotRefused() {
        DurableObjectsPackageDefaults.Refusal([], "SQLite").Should().BeNull();
        DurableObjectsPackageDefaults.Refusal([CounterDurableObjectHandle.Descriptor, PairingDurableObjectHandle.Descriptor], "no database")
            .Should().Contain("(and 1 more)").And.Contain("runs on no database");
    }
}

/// <summary>
/// Without a listener (FR-030) a call starts no span. Runs alone, after the tests that run in parallel: some of them listen to
/// every source of the process.
/// </summary>
[Collection(nameof(JobTelemetryWithoutListeners))]
public sealed class DurableObjectTelemetryListenerTests {
    [Fact]
    public void Spec0074_FR030_WithoutAListener_NoSpanIsStarted() {
        DurableObjectTelemetry.StartCall(Counter.Name, "AddAsync").Should().BeNull();
        DurableObjectTelemetry.StartWait().Should().Be(0);
    }
}
