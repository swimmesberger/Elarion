using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Serialization;
using Elarion.DurableObjects;
using Elarion.Tests.Jobs;
using Xunit;

namespace Elarion.Tests.DurableObjects;

/// <summary>
/// The stored state of a durable object (spec 0074, FR-019 to FR-021) on PostgreSQL: a discriminator stays first, members a
/// newer version added are kept, a state over 1 MB is refused, and a state this code cannot read fails and stays. Skips
/// when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DurableStateTests(PostgreSqlJobStoreFixture fixture)
    : DurableObjectTestBase(fixture), IClassFixture<PostgreSqlJobStoreFixture> {
    [Fact]
    public async Task Spec0074_FR019_APolymorphicState_KeepsItsDiscriminatorFirst_AndReadsBack() {
        var host = await ObjectHostAsync();
        const long key = 42;

        await OnScopeAsync(host, scope => DrawingOf(scope, key).DrawAsync(new Circle(2), Ct).AsTask());
        var circle = await StateTextAsync(host, Drawing.Name, "42");
        await OnScopeAsync(host, scope => DrawingOf(scope, key).DrawAsync(new Square(3), Ct).AsTask());

        circle.Should().StartWith("{\"kind\":\"circle\"", "json keeps the text as written, so the discriminator stays first");
        (await StateTextAsync(host, Drawing.Name, "42")).Should().StartWith("{\"kind\":\"square\"")
            .And.NotContain("radius", "the members of the former derived type are known, not kept");
        (await OnScopeAsync(host, scope => DrawingOf(scope, key).ShapeAsync(Ct).AsTask())).Value
            .Should().Be(new Square(3));
    }

    [Fact]
    public async Task Spec0074_FR019_AMemberANewerVersionAdded_KeepsItsValue_WhenAnOlderNodeChangesTheObject() {
        var host = await ObjectHostAsync();
        var key = Tag();
        await StoreRowAsync(host, Counter.Name, key, """{"count":1,"note":"n","addedLater":{"x":[1,2]}}""");

        (await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask())).Value.Should().Be(2);

        using var stored = JsonDocument.Parse(await StateTextAsync(host, Counter.Name, key));
        stored.RootElement.GetProperty("count").GetInt32().Should().Be(2);
        stored.RootElement.GetProperty("addedLater").GetRawText().Should().Be("""{"x":[1,2]}""");
    }

    [Fact]
    public async Task Spec0074_FR021_AStateLargerThan1MB_IsRefused_SayingTheDataBelongsInATable() {
        var host = await ObjectHostAsync();
        var key = Tag();
        await OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask());

        var act = () => OnScopeAsync(host, scope => CounterOf(scope, key).RunAsync(static call => {
            call.Self.State = new CounterState(2, new string('x', DurableObjectState.MaxBytes));
            return ValueTask.FromResult(Result.Success());
        }, Ct).AsTask());

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*'{Counter.Name}' with key '{key}'*1 MB*belongs in a table*");
        (await OnScopeAsync(host, scope => CounterOf(scope, key).CountAsync(Ct).AsTask())).Value.Should().Be(1);
    }

    [Fact]
    public async Task Spec0074_FR020_AStateThisCodeCannotRead_FailsNamingObjectAndKey_AndStays() {
        var host = await ObjectHostAsync();
        var key = Tag();
        const string unreadable = """{"count":"many"}""";
        await StoreRowAsync(host, Counter.Name, key, unreadable);

        var act = () => OnScopeAsync(host, scope => CounterOf(scope, key).AddAsync(1, Ct).AsTask());
        var read = () => OnScopeAsync(host, scope => CounterOf(scope, key).CountAsync(Ct).AsTask());

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage($"*'{Counter.Name}' with key '{key}'*");
        (await read.Should().ThrowAsync<InvalidOperationException>()).WithMessage($"*'{Counter.Name}' with key '{key}'*");
        (await StateTextAsync(host, Counter.Name, key)).Should().Be(unreadable);
    }

    private static IDrawing DrawingOf(Elarion.Tests.Infrastructure.StoreTestScope scope, long key) {
        return scope.Get<Elarion.Abstractions.DurableObjects.IDurableObjects>().Get<IDrawing>(key);
    }
}

/// <summary>The state's text without a database (spec 0074, FR-019 to FR-021).</summary>
public sealed class DurableStateTextTests {
    // The JSON metadata the build writes for the states of the test objects' module.
    private static readonly JsonSerializerOptions Options = new() {
        TypeInfoResolver = DurableObjectTestsModuleElarionJsonMetadata.Default
    };

    private static JsonTypeInfo<T> Info<T>() {
        Options.MakeReadOnly();
        return (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));
    }

    [Fact]
    public void Spec0074_FR019_UnknownTopLevelMembers_AreAppended_AndKnownOnesAreNot() {
        var text = DurableObjectState.Write(new CounterState(2), """{"count":1,"note":"old","future":true}""",
            Info<CounterState>(), "tests.counter", "k");

        text.Should().Be("""{"count":2,"note":null,"future":true}""");
    }

    [Fact]
    public void Spec0074_FR019_AStoredStateWithoutUnknownMembers_IsWrittenAsTheCodeWritesIt() {
        var text = DurableObjectState.Write(new CounterState(2, "n"), """{"count":1}""", Info<CounterState>(), "tests.counter",
            "k");

        text.Should().Be("""{"count":2,"note":"n"}""");
    }

    [Fact]
    public void Spec0074_FR019_TheDiscriminatorAndTheMembersOfEveryDerivedType_AreKnown() {
        var text = DurableObjectState.Write<Shape>(new Square(1), """{"kind":"circle","radius":2,"color":"red"}""",
            Info<Shape>(), "tests.drawing", "1");

        text.Should().Be("""{"kind":"square","side":1,"color":"red"}""");
    }

    [Fact]
    public void Spec0074_FR021_AStateOverOneMegabyte_IsRefused() {
        var act = () => DurableObjectState.Write(new CounterState(1, new string('x', DurableObjectState.MaxBytes)), null,
            Info<CounterState>(), "tests.counter", "k");

        act.Should().Throw<InvalidOperationException>().WithMessage("*'tests.counter' with key 'k'*belongs in a table*");
    }

    [Fact]
    public void Spec0074_FR020_AnUnreadableState_FailsNamingTheObjectAndTheKey() {
        var act = () => DurableObjectState.Read("""{"count":"many"}""", Info<CounterState>(), "tests.counter", "k");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*'tests.counter' with key 'k'*Cannot be read as '{typeof(CounterState).FullName}' at '$.count'.*")
            .WithInnerException<UnreadablePayloadException>();
    }

    [Fact]
    public void Spec0074_FR016_NoStoredState_ReadsAsNone() {
        DurableObjectState.Read(null, Info<CounterState>(), "tests.counter", "k").Should().BeNull();
    }
}
