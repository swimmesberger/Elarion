using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Elarion.Abstractions;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// The contracts of <c>Elarion.Abstractions</c> are its public types (ADR-0034): a transport that references the
/// contracts only resolves the way in, <see cref="IOperation{TRequest,TResponse}"/>, without a friend grant, and the
/// package grants its internals to the reference implementation alone.
/// </summary>
public sealed class AbstractionsFriendsTests {
    [Fact]
    public void Adr0034_TheAbstractions_GrantTheirInternalsToTheReferenceImplementationOnly() {
        var friends = typeof(IOperation<,>).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(static attribute => attribute.AssemblyName)
            .ToArray();

        friends.Should().BeEquivalentTo("Elarion", "Elarion.Connections");
    }
}
