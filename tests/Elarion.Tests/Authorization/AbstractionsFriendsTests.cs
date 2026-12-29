using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Elarion.Abstractions;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// The contracts of <c>Elarion.Abstractions</c> are its public types (ADR-0034): a transport that references the
/// contracts only resolves the way in, <see cref="IOperation{TRequest,TResponse}"/>, and no package needs more than what is
/// public (ADR-0305).
/// </summary>
public sealed class AbstractionsFriendsTests {
    [Fact]
    public void Adr0305_TheAbstractions_OpenTheirInternalsToNobody() {
        typeof(IOperation<,>).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>().Should().BeEmpty();
    }
}
