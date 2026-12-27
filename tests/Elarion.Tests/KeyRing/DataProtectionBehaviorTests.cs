using System.Xml.Linq;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.KeyRing;

/// <summary>
/// Three behaviors of Data Protection that ADR-0261 rests on and that its documentation does not promise. A test that fails
/// here after an update of the package says that the key ring in the database has to be looked at again.
/// </summary>
public sealed class DataProtectionBehaviorTests {
    private readonly Repository _repository = new();

    [Fact]
    public void ARepositoryThatThrowsWhenItIsRead_LeadsToNoNewKey() {
        using var provider = Provider();
        _repository.Fails = true;
        var protector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("p");

        FluentActions.Invoking(() => protector.Protect("x")).Should().Throw<Exception>();
        FluentActions.Invoking(() => protector.Unprotect("CfDJ8AAAAAAAAAAAAAAAAAAAAAA")).Should().Throw<Exception>();

        _repository.Elements.Should().BeEmpty();
    }

    [Fact]
    public void TheKeyRingIsReadAgainAfterAStore_AndAnotherKeyFoundThereIsUsed() {
        using var other = Provider();
        var otherKey = other.GetRequiredService<IKeyManager>().CreateNewKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(90));
        var theirs = _repository.Elements.Single();
        _repository.Elements.Clear();
        // As the store does when another node was first: it keeps theirs instead of the one it is handed.
        _repository.InsteadOfStoring = () => _repository.Elements.Add(theirs);
        using var provider = Provider();

        var payload = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("p").Protect("x");

        _repository.InsteadOfStoring = null;
        _repository.Elements.Should().ContainSingle();
        other.GetRequiredService<IDataProtectionProvider>().CreateProtector("p").Unprotect(payload).Should().Be("x");
        provider.GetRequiredService<IKeyManager>().GetAllKeys().Single().KeyId.Should().Be(otherKey.KeyId);
    }

    [Fact]
    public async Task ALoadThatFailedAtStart_IsNotCached() {
        await using var provider = Provider();
        _repository.Fails = true;
        foreach (var service in provider.GetServices<IHostedService>()) await service.StartAsync(TestContext.Current.CancellationToken);

        _repository.Elements.Should().BeEmpty();
        _repository.Fails = false;

        var protector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("p");
        protector.Unprotect(protector.Protect("x")).Should().Be("x");
    }

    private ServiceProvider Provider() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().SetApplicationName("Shop");
        services.Configure<KeyManagementOptions>(options => options.XmlRepository = _repository);
        return services.BuildServiceProvider();
    }

    private sealed class Repository : IXmlRepository {
        public List<XElement> Elements { get; } = [];

        public bool Fails { get; set; }

        public Action? InsteadOfStoring { get; set; }

        public IReadOnlyCollection<XElement> GetAllElements() {
            return Fails ? throw new InvalidOperationException("The store does not answer.") : [.. Elements];
        }

        public void StoreElement(XElement element, string friendlyName) {
            if (InsteadOfStoring is { } instead) instead();
            else Elements.Add(new XElement(element));
        }
    }
}
