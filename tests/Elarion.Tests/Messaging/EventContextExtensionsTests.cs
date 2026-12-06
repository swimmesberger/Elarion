using AwesomeAssertions;
using Elarion.Abstractions.Messaging;
using Xunit;

namespace Elarion.Tests.Messaging;

public sealed class EventContextExtensionsTests {
    private sealed record Tick(int Value);

    private sealed class UntypedContext(object message) : IEventContext {
        public Guid CorrelationId { get; } = Guid.NewGuid();
        public Guid? MessageId { get; } = Guid.NewGuid();
        public EventPlane Plane => EventPlane.Integration;
        public object Message { get; } = message;
    }

    private sealed class TypedContext(Tick message) : IEventContext<Tick> {
        public Tick Message { get; } = message;
        public Guid CorrelationId { get; } = Guid.NewGuid();
        public Guid? MessageId => null;
        public EventPlane Plane => EventPlane.Domain;
        object IEventContext.Message => Message;
    }

    [Fact]
    public void AsTyped_OfATypedContext_IsTheContextItself() {
        var context = new TypedContext(new Tick(1));

        context.AsTyped<Tick>().Should().BeSameAs(context);
    }

    [Fact]
    public void AsTyped_OfAnUntypedContext_IsATypedViewOverIt() {
        var context = new UntypedContext(new Tick(2));

        var typed = context.AsTyped<Tick>();

        typed.Message.Should().Be(new Tick(2));
        typed.CorrelationId.Should().Be(context.CorrelationId);
        typed.MessageId.Should().Be(context.MessageId);
        typed.Plane.Should().Be(EventPlane.Integration);
        ((IEventContext)typed).Message.Should().BeSameAs(context.Message);
    }

    [Fact]
    public void AsTyped_OfAContextCarryingAnotherEvent_Throws() {
        var context = new UntypedContext("not a tick");

        var act = () => context.AsTyped<Tick>();

        act.Should().Throw<InvalidCastException>();
    }
}
