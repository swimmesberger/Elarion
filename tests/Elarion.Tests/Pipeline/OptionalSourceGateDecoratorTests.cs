using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Hosting;
using Elarion.Pipeline;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// The optional-source gate (ADR-0171): a handler that reads a module the application may not compose is off, answering
/// the generic not-found of a closed feature, while that module is not in the build's composition; it fails closed
/// without a description.
/// </summary>
public sealed class OptionalSourceGateDecoratorTests {
    [Fact]
    public async Task EveryNamedSourceComposed_RunsTheHandler() {
        var inner = new RecordingHandler();
        var gate = Gate(typeof(ReadsPayroll), inner, Composition("Payroll", "Statistics"));

        var result = await gate.HandleAsync(new Query(), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        inner.Invoked.Should().BeTrue();
    }

    [Fact]
    public async Task ASourceTheApplicationDoesNotCompose_AnswersNotFound_WithoutRunningTheHandler() {
        var inner = new RecordingHandler();
        var gate = Gate(typeof(ReadsPayrollAndBilling), inner, Composition("Payroll", "Statistics"));

        var result = await gate.HandleAsync(new Query(), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeFalse();
        result.Error.Kind.Should().Be(ErrorKind.NotFound);
        result.Error.Message.Should().Be("The requested resource was not found.", "the same text as a closed feature")
            .And.NotContain("Billing");
        inner.Invoked.Should().BeFalse();
    }

    [Fact]
    public async Task WithoutACompositionDescription_TheGateFailsClosed() {
        var inner = new RecordingHandler();
        var gate = Gate(typeof(ReadsPayroll), inner, null);

        var result = await gate.HandleAsync(new Query(), TestContext.Current.CancellationToken);

        result.Error.Kind.Should().Be(ErrorKind.NotFound);
        inner.Invoked.Should().BeFalse();
    }

    [Fact]
    public async Task AHandlerThatNamesNoSource_RunsWhateverTheComposition() {
        var inner = new RecordingHandler();
        var gate = Gate(typeof(RecordingHandler), inner, null);

        (await gate.HandleAsync(new Query(), TestContext.Current.CancellationToken)).IsSuccess.Should().BeTrue();
    }

    private static OptionalSourceGateDecorator<Query, Result<string>> Gate(
        Type handlerType, RecordingHandler inner, ElarionCompositionDescription? composition) {
        return new OptionalSourceGateDecorator<Query, Result<string>>(
            inner, new HandlerMetadata(handlerType, typeof(Query), typeof(Result<string>)), composition);
    }

    private static ElarionCompositionDescription Composition(params string[] modules) {
        var assembly = new ElarionComposedAssembly { Name = "Acme", Version = "1.0.0" };
        return new ElarionCompositionDescription {
            Application = assembly,
            Modules = modules.Select(name => new ElarionComposedModule { Name = name, Assembly = assembly }).ToList()
        };
    }

    public sealed record Query;

    [OptionalSource("Payroll")]
    private sealed class ReadsPayroll;

    [OptionalSource("Payroll")]
    [OptionalSource("Billing")]
    private sealed class ReadsPayrollAndBilling;

    private sealed class RecordingHandler : IHandler<Query, Result<string>> {
        public bool Invoked { get; private set; }

        public ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) {
            Invoked = true;
            return ValueTask.FromResult(Result<string>.Success("ok"));
        }
    }
}
