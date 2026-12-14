using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Serialization;
using Xunit;

namespace Elarion.Tests.Idempotency;

/// <summary>
/// The payload of a stored failure (ADR-0210): the envelope is written with the framework's JSON context, which knows
/// no module's types, so an error's data is written with the metadata of its own type and a declared error is read
/// back as its type. Before this, storing a failure whose data was a module's type threw.
/// </summary>
public sealed partial class StoredErrorsTests {
    [DeclaredError("seats.taken", ErrorKind.Conflict, Message = "The seat is taken.")]
    public sealed partial record SeatTaken(string Seat, int Row);

    [DeclaredError("seats.unknown", ErrorKind.NotFound)]
    public sealed partial record SeatUnknown(string Seat);

    [JsonSerializable(typeof(SeatTaken))]
    [JsonSerializable(typeof(SeatUnknown))]
    private sealed partial class ModuleContext : JsonSerializerContext;

    // A host's canonical options: the framework's context and the module's, source-generated, with reflection off.
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) {
        TypeInfoResolver = JsonTypeInfoResolver.Combine(ElarionFrameworkJsonContext.Default, ModuleContext.Default)
    };

    [Fact]
    public void AStoredFailure_WithADeclaredErrorAsData_IsWrittenAndReadBackAsTheCase() {
        Result<string, SeatTaken, SeatUnknown> failed = new SeatTaken("12A", 12);

        var stored = new StoredResult { Ok = false, Error = StoredErrors.ForStorage(failed.Error, Options) };
        var payload = JsonSerializer.Serialize(stored, ElarionFrameworkJsonContext.Default.StoredResult);
        var read = JsonSerializer.Deserialize(payload, ElarionFrameworkJsonContext.Default.StoredResult)!.Error!;
        read = StoredErrors.ReadDeclared<SeatTaken>(read, Options);
        read = StoredErrors.ReadDeclared<SeatUnknown>(read, Options);
        var replayed = Result<string, SeatTaken, SeatUnknown>.Failure(read);

        (replayed is SeatTaken { Seat: "12A", Row: 12 }).Should().BeTrue();
        replayed.Error.Message.Should().Be("The seat is taken.");
    }

    [Fact]
    public void TheEnvelope_WithoutThePayloadWrittenFirst_CannotBeStored() {
        // What the generated policy did before: the framework's context has no metadata for a module's type.
        Result<string, SeatTaken> failed = new SeatTaken("12A", 12);
        var stored = new StoredResult { Ok = false, Error = failed.Error };

        var store = () => JsonSerializer.Serialize(stored, ElarionFrameworkJsonContext.Default.StoredResult);

        store.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void AnErrorWithoutData_AndOneAlreadyStored_AreLeftAsTheyAre() {
        var plain = AppError.Forbidden("No.");
        StoredErrors.ForStorage(plain, Options).Should().BeSameAs(plain);

        var stored = StoredErrors.ForStorage(AppError.Conflict("Taken.", "seats.taken", new SeatTaken("1A", 1)), Options);
        StoredErrors.ForStorage(stored, Options).Should().BeSameAs(stored);
        stored.Data.Should().BeOfType<JsonElement>();
    }

    [Fact]
    public void AnErrorOfAnotherCode_IsNotReadAsTheDeclaredError() {
        var stored = StoredErrors.ForStorage(
            AppError.Conflict("Taken.", "warehouse.seat_taken", new SeatTaken("1A", 1)), Options);

        StoredErrors.ReadDeclared<SeatTaken>(stored, Options).Should().BeSameAs(stored);
    }

    [Fact]
    public void AnErrorWhoseDataHasNoMetadata_IsRefused() {
        var store = () => StoredErrors.ForStorage(AppError.Conflict("No.", data: new Unregistered(1)), Options);

        store.Should().Throw<NotSupportedException>();
    }

    private sealed record Unregistered(int Value);
}
