using AwesomeAssertions;
using Billing.Application.Domain;
using Billing.Application.Modules.Clients.Handlers;
using Elarion.Abstractions.Paging;
using Elarion.Sql;
using Elarion.Testing.Sql;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// <c>clients.search</c>, which the clients page and the invoice form's client field ask as the person types (spec 0166,
/// FR-036). Against the migrated database of the host, because the searched column and its function are PostgreSQL's; the
/// tests skip without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SearchClientsTests(BillingHost host) : IClassFixture<BillingHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<ElarionTestScope> ClientsAsync() {
        host.SkipWhenUnavailable();
        var scope = await host.BeginScopeAsync(BillingHost.Admin, Ct);
        var db = scope.GetRequiredService<ISqlSession>();
        await db.InsertManyAsync([
            Client(TestData.Owner, "C-000117", "Müller Straßenbau GmbH", "office@mueller-bau.example"),
            Client(TestData.Owner, "C-000118", "Huber Bäckerei", "huber@example.com"),
            Client(TestData.Owner, "C-000119", "<b>Gruber</b> Druckerei", "print@example.com"),
            Client("other-admin", "C-000117", "Müller Tiefbau", "office@tiefbau.example")
        ], cancellationToken: Ct);
        return scope;
    }

    private static Client Client(string owner, string number, string name, string email) {
        return new Client {
            Id = Guid.CreateVersion7(), OwnerId = owner, Number = number, Name = name, Email = email,
            CreatedAt = DateTimeOffset.UnixEpoch
        };
    }

    private static async Task<SearchPage<ClientHit>> SearchAsync(ElarionTestScope scope, string? search) {
        var result = await scope.SendAsync<SearchClients.Query, SearchPage<ClientHit>>(
            new SearchClients.Query { Search = search }, Ct);
        result.IsSuccess.Should().BeTrue();
        return result.Value;
    }

    [Theory]
    [InlineData("mueller")]
    [InlineData("muller strassen")]
    [InlineData("GMBH")]
    [InlineData("000117")]
    [InlineData("mueller-bau.example")]
    public async Task APartOfWhatThePersonRemembers_FindsTheClientOfTheAccount(string search) {
        await using var scope = await ClientsAsync();

        var page = await SearchAsync(scope, search);

        page.Items.Should().ContainSingle().Which.Name.Should().Be("Müller Straßenbau GmbH");
        page.Similar.Should().BeFalse();
        page.Total.Should().Be(1);
    }

    [Fact]
    public async Task ATypingError_FindsTheClientsThatResembleIt_AndSaysSo() {
        await using var scope = await ClientsAsync();

        var page = await SearchAsync(scope, "Strassenbua");

        page.Items.Should().ContainSingle().Which.Name.Should().Be("Müller Straßenbau GmbH");
        page.Similar.Should().BeTrue();
    }

    [Fact]
    public async Task WithoutASearch_ItIsThePagedListOfTheAccount() {
        await using var scope = await ClientsAsync();

        var page = await SearchAsync(scope, "  ");

        page.Items.Select(static hit => hit.Name).Should()
            .BeEquivalentTo("Müller Straßenbau GmbH", "Huber Bäckerei", "<b>Gruber</b> Druckerei");
        page.Similar.Should().BeFalse();
    }

    [Fact]
    public async Task AnUnknownSortKeyAndATextThatIsTooLong_AreRefused() {
        await using var scope = await ClientsAsync();

        var sorted = await scope.SendAsync<SearchClients.Query, SearchPage<ClientHit>>(
            new SearchClients.Query { Sort = "ownerId" }, Ct);
        var tooLong = await scope.SendAsync<SearchClients.Query, SearchPage<ClientHit>>(
            new SearchClients.Query { Search = new string('a', 101) }, Ct);

        sorted.IsSuccess.Should().BeFalse();
        tooLong.IsSuccess.Should().BeFalse();
    }
}
