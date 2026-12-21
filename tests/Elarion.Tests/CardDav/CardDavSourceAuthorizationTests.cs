using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Authorization;
using Elarion.CardDav;
using Elarion.Generators;
using Elarion.Pipeline;
using Elarion.Tests.Authorization;
using Elarion.Tests.WebDav;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.CardDav;

/// <summary>
/// A source handler is an operation on no transport that routes by name (<c>[Operation(Transports =
/// OperationTransports.None)]</c>, ADR-0245), and its <c>[RequirePermission]</c> is enforced by the handler pipeline
/// (spec 0007 FR-012): the module registration wraps every handler of the module in its decorators, and the CardDAV
/// protocol resolves that registration, so the authorization a source declares is the one that runs.
/// </summary>
public sealed class CardDavSourceAuthorizationTests {
    private const string ModuleSource =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;
        using Elarion.CardDav;


        namespace Sample.Customers {
            [AppModule("Customers")]
            public static class CustomersModule { }

            public sealed record CustomerAddressBooks : ICardDavSource<CustomerAddressBooks> {
                public static string SourceName => "customers";
            }

            [Operation(Transports = OperationTransports.None)]
            [RequirePermission("customers", "read")]
            public sealed class ListCustomerAddressBooks : IHandler<CustomerAddressBooks, Result<CardDavSourceListing>> {
                public ValueTask<Result<CardDavSourceListing>> HandleAsync(CustomerAddressBooks query, CancellationToken ct) =>
                    ValueTask.FromResult(Result<CardDavSourceListing>.Success(new CardDavSourceListing([new PublishedAddressBookInfo("all", "Customers")])));
            }
        }
        """;

    [Fact]
    public void Spec0086_ASourceHandler_IsAnOperationOnNoTransport_RegisteredInItsModuleBehindItsAuthorization() {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "CardDavSourceModule",
            [CSharpSyntaxTree.ParseText(ModuleSource, parseOptions, cancellationToken: TestContext.Current.CancellationToken)],
            TrustedPlatformReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new HandlerRegistrationGenerator().AsSourceGenerator(), new ModuleDefaultServicesGenerator().AsSourceGenerator(),
                new ElarionManifestGenerator().AsSourceGenerator(),
            ],
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, TestContext.Current.CancellationToken);

        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        // Transport exposure is decided by [Operation]'s transports and [HttpEndpoint] (covered by the generator's own
        // tests); a source handler is on no transport and is reached only through this registration.
        var trees = driver.GetRunResult().GeneratedTrees.ToDictionary(t => Path.GetFileName(t.FilePath), t => t.GetText().ToString());

        var registration = trees["Sample_Customers_ListCustomerAddressBooks.g.cs"];
        registration.Should().Contain("global::Elarion.Pipeline.AuthorizationDecorator<global::Sample.Customers.CustomerAddressBooks");
        // The module's registration includes the source handler, so enabling the module enables the source.
        trees["CustomersHandlerExtensions.g.cs"].Should().Contain("ListCustomerAddressBooksRegistration.AddListCustomerAddressBooks(services)");
    }

    [Fact]
    public async Task SourceGuardedByThePipelinesAuthorization_ShowsItsAddressBookOnlyToAUserWithThePermission() {
        await using var harness = GuardedHarness();
        harness.Directory.Teams.Clear();
        harness.Directory.GateOpen = false;
        var depthOne = new Dictionary<string, string> { ["Depth"] = "1" };
        var depthZero = new Dictionary<string, string> { ["Depth"] = "0" };
        var query = CardDavTestHarness.PropFind("D:displayname");

        var allowed = await harness.SendAsync("PROPFIND", "/addressbooks/alice/", query, user: "alice", headers: depthOne);
        var denied = await harness.SendAsync("PROPFIND", "/addressbooks/bob/", query, user: "bob", headers: depthOne);
        var deniedDirect = await harness.SendAsync("PROPFIND", "/addressbooks/bob/customers.u-bob/", query, user: "bob", headers: depthZero);

        allowed.Responses.Keys.Should().Contain("/dav/addressbooks/alice/customers.u-alice/");
        denied.Responses.Keys.Should().NotContain(href => href.Contains("customers.", StringComparison.Ordinal));
        deniedDirect.Status.Should().Be(404);
    }

    // Spec 0086, FR-024: a DAV client is a caller wherever the host serves its request from, also inside an application
    // call, so the source's operation still checks the user of the request.
    [Fact]
    public async Task Spec0086_FR024_ASourceReachedInsideAnApplicationCall_ShowsItsAddressBookOnlyToAUserWithThePermission() {
        await using var harness = GuardedHarness();
        harness.Directory.Teams.Clear();
        harness.Directory.GateOpen = false;
        var depthOne = new Dictionary<string, string> { ["Depth"] = "1" };
        var query = CardDavTestHarness.PropFind("D:displayname");

        var (allowed, denied) = await AsTheApplication.RunAsync(async () => (
            await harness.SendAsync("PROPFIND", "/addressbooks/alice/", query, user: "alice", headers: depthOne),
            await harness.SendAsync("PROPFIND", "/addressbooks/bob/", query, user: "bob", headers: depthOne)));

        allowed.Responses.Keys.Should().Contain("/dav/addressbooks/alice/customers.u-alice/");
        denied.Responses.Keys.Should().NotContain(href => href.Contains("customers.", StringComparison.Ordinal));
    }

    private static CardDavTestHarness GuardedHarness() {
        var harness = CardDavTestHarness.Create(services => {
            // As the generated module registration does: the handler behind the authorization decorator, with the
            // requirements read from the handler's own attributes.
            services.AddScoped<ICurrentUser>(provider => {
                var user = provider.GetRequiredService<TestUserAccessor>().User;
                return new FakeCurrentUser {
                    UserId = user.UserId,
                    IsAuthenticated = true,
                    Claims = user.UserId == "alice" ? [("permission", "customers.read")] : [],
                };
            });
            services.AddScoped<IHandler<CustomerAddressBooks, Result<CardDavSourceListing>>>(static provider =>
                Pipeline(provider, wayIn: false));
            // And the way in, whose authorization decorator checks who may call (spec 0088).
            services.RemoveAll<IOperation<CustomerAddressBooks, Result<CardDavSourceListing>>>();
            services.AddScoped<IOperation<CustomerAddressBooks, Result<CardDavSourceListing>>>(static provider =>
                new Operation<CustomerAddressBooks, Result<CardDavSourceListing>>(Pipeline(provider, wayIn: true)));
        });
        return harness;
    }

    private static IHandler<CustomerAddressBooks, Result<CardDavSourceListing>> Pipeline(IServiceProvider provider, bool wayIn) {
        return new AuthorizationDecorator<CustomerAddressBooks, Result<CardDavSourceListing>>(
            new UncheckedCustomerSource(provider.GetRequiredService<ICurrentUser>()),
            new HandlerMetadata(typeof(UncheckedCustomerSource), typeof(CustomerAddressBooks), typeof(Result<CardDavSourceListing>)),
            new ClaimsAuthorizer(provider.GetRequiredService<ICurrentUser>(), [], new StubResourceAuthorizer(),
                new AuthorizationOptions(), NullLogger<ClaimsAuthorizer>.Instance),
            checksCaller: wayIn);
    }

    private static MetadataReference[] TrustedPlatformReferences() =>
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(SharedMetadataReferences.FromFile)];

    /// <summary>A source that checks nothing itself: only the pipeline's authorization keeps it from a user.</summary>
    [Operation(Transports = OperationTransports.None)]
    [RequirePermission("customers", "read")]
    private sealed class UncheckedCustomerSource(ICurrentUser user) : IHandler<CustomerAddressBooks, Result<CardDavSourceListing>> {
        public ValueTask<Result<CardDavSourceListing>> HandleAsync(CustomerAddressBooks request, CancellationToken ct) =>
            ValueTask.FromResult(Result<CardDavSourceListing>.Success(new CardDavSourceListing([new PublishedAddressBookInfo("u-" + user.UserId, "Customers")])));
    }
}
