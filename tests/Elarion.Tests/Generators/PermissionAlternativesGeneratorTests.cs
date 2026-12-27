using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions.Identity;
using Elarion.Authorization;
using Elarion.Generators;
using Elarion.Tests.Authorization;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// A permission with alternatives (<c>[RequirePermission(…, AnyOf = […])]</c>, spec 0134) on a handler as the generators
/// see it, where <c>ElarionPermissions</c> does not exist yet: the enforced requirement, the catalog entry, the build
/// error and the client metadata.
/// </summary>
public sealed class PermissionAlternativesGeneratorTests {
    private const string Usings =
        """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;
        using Microsoft.Extensions.DependencyInjection;

        """;

    private const string Sample = Usings +
                                  """

                                  namespace Sample.App {
                                      [AppModule("App")]
                                      public static class AppModule { }

                                      [Operation("costTypes.list")]
                                      [RequirePermission("costTypes", Verbs.Read, AnyOf = [ElarionPermissions.SupplierInvoices.Read, "settings.read"])]
                                      public sealed class ListCostTypes : IHandler<ListCostTypes.Query, Result<string>> {
                                          public sealed record Query : IQuery;
                                          public ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) =>
                                              ValueTask.FromResult(Result<string>.Success("ran"));
                                      }

                                      [Operation("supplierInvoices.list")]
                                      [RequirePermission("supplierInvoices", Verbs.Read)]
                                      public sealed class ListSupplierInvoices : IHandler<ListSupplierInvoices.Query, Result<string>> {
                                          public sealed record Query : IQuery;
                                          public ValueTask<Result<string>> HandleAsync(Query request, CancellationToken ct) =>
                                              ValueTask.FromResult(Result<string>.Success("ran"));
                                      }

                                      public static class Probe {
                                          public static async Task<string> List(IServiceProvider services) {
                                              using var scope = services.CreateScope();
                                              var operation = scope.ServiceProvider
                                                  .GetRequiredService<IOperation<ListCostTypes.Query, Result<string>>>();
                                              var result = await operation.HandleAsync(new ListCostTypes.Query(), CancellationToken.None);
                                              return result.IsSuccess ? result.Value : result.Error.Kind.ToString();
                                          }
                                      }
                                  }
                                  """;

    private static readonly Lazy<Assembly> CompiledSample = new(() => MemberPermissionGeneratorTests.Compile(Sample));

    [Theory]
    [InlineData("costTypes.read", "ran")]
    [InlineData("supplierInvoices.read", "ran")]
    [InlineData("settings.read", "ran")]
    [InlineData("tenants.read", "Forbidden")]
    public void TheWayInAdmitsACallerHoldingAnyOneOfThePermissions(string held, string expected) {
        Invoke(MemberPermissionGeneratorTests.Holding([held])).Should().Be(expected);
    }

    [Fact]
    public void AnUnauthenticatedCallerIsUnauthorized() {
        Invoke(new FakeCurrentUser { IsAuthenticated = false }).Should().Be("Unauthorized");
    }

    [Fact]
    public void OnlyTheDeclaredPermissionJoinsTheCatalog() {
        var catalog = CompiledSample.Value.GetType("Sample.App.ElarionPermissions")!;

        catalog.GetNestedType("CostTypes")!.GetField("Read")!.GetRawConstantValue().Should().Be("costTypes.read");
        // Declared by its own operation; "settings.read" is only an alternative, so no module lists it.
        catalog.GetNestedType("SupplierInvoices").Should().NotBeNull();
        catalog.GetNestedType("Settings").Should().BeNull();
    }

    [Theory]
    [InlineData("AnyOf = [Generated.Permissions.Any]")]
    [InlineData("AnyOf = [\" \"]")]
    [InlineData("AnyOf = Generated.Permissions.All")]
    public void AnAlternativeTheGeneratorCannotRead_ReportsElauth010(string unreadable) {
        var (_, diagnostics) = MemberPermissionGeneratorTests.Run(Sample.Replace(
            "AnyOf = [ElarionPermissions.SupplierInvoices.Read, \"settings.read\"]", unreadable));

        diagnostics.Should().ContainSingle(d => d.Id == "ELAUTH010" && d.Severity == DiagnosticSeverity.Error)
            .Which.GetMessage().Should().Contain("[RequirePermission]").And.Contain("ListCostTypes");
    }

    [Fact]
    public void AStreamOperationReportsAnAlternativeTheGeneratorCannotRead() {
        const string source = Usings +
                              """
                              namespace Sample.App {
                                  [AppModule("App")]
                                  public static class AppModule { }

                                  [Operation]
                                  [RequirePermission("records", Verbs.Read, AnyOf = [Generated.Permissions.Any])]
                                  public sealed class WatchRecords : IStreamHandler<WatchRecords.Query, int> {
                                      public sealed record Query;
                                      public ValueTask<Result<System.Collections.Generic.IAsyncEnumerable<int>>> HandleAsync(Query request, CancellationToken ct) =>
                                          default;
                                  }
                              }
                              """;

        MemberPermissionGeneratorTests.Run(source, new StreamHandlerRegistrationGenerator()).Diagnostics
            .Should().Contain(d => d.Id == "ELAUTH010" && d.GetMessage().Contains("WatchRecords"));
    }

    [Fact]
    public void AReadableAlternativeReportsNothing() {
        MemberPermissionGeneratorTests.Run(Sample).Diagnostics.Should().BeEmpty();
    }

    private const string HostSource =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;
        using Elarion.AspNetCore;

        namespace Host.App {
            [AppModule("App")]
            public static class AppModule { }

            [Operation("costTypes.list")]
            [RequirePermission("costTypes", Verbs.Read, AnyOf = [ElarionPermissions.Settings.Read, "supplierInvoices.read", "costTypes.read"])]
            [RequirePermission("catalog", Verbs.Read, AnyOf = ["catalog.read"])]
            [DeclarePermission("settings", "read")]
            public sealed class ListCostTypes : IHandler<ListCostTypes.Query, Result<ListCostTypes.Response>> {
                public sealed record Query : IQuery;
                public sealed record Response(int Count);
                public ValueTask<Result<Response>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Response>>(new Response(0));
            }
        }
        """;

    // The declared permission first; one whose only alternative is itself is a plain permission.
    private const string ClientMetadata =
        "client: new global::Elarion.Abstractions.Dispatch.OperationClientMetadata { Module = \"App\", RequiresAuthentication = true, "
        + "Permissions = new string[] { \"catalog.read\" }, "
        + "AnyOfPermissions = new string[][] { new string[] { \"costTypes.read\", "
        + "global::{0}.ElarionPermissions.Settings.Read, \"supplierInvoices.read\" } } });";

    [Fact]
    public void RegistersTheClientMetadataOfAHostCompilationHandler() {
        MemberPermissionGeneratorTests.RunBootstrapper(HostSource, "Host.App", [])
            .Should().Contain(ClientMetadata.Replace("{0}", "Host.App"));
    }

    [Fact]
    public void RegistersTheClientMetadataThroughTheManifest_WithTheModulesCatalog() {
        var module = MemberPermissionGeneratorTests.CompileModuleImage(HostSource
            .Replace("using Elarion.AspNetCore;", "")
            .Replace("namespace Host.App", "namespace Sample.Costs"), "Sample.Costs");

        MemberPermissionGeneratorTests.RunBootstrapper(
                """
                using Elarion.AspNetCore;
                namespace Host.Shell;
                """, "Host.Shell", [module])
            .Should().Contain(ClientMetadata.Replace("{0}", "Sample.Costs"));
    }

    private static string Invoke(ICurrentUser user) {
        var assembly = CompiledSample.Value;
        var services = new ServiceCollection();
        services.AddSingleton(user);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddElarionAuthorization();
        assembly.GetType("Sample.App.ListCostTypesRegistration")!
            .GetMethod("AddListCostTypes", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        return ((Task<string>)assembly.GetType("Sample.App.Probe")!.GetMethod("List")!.Invoke(null, [provider])!)
            .GetAwaiter().GetResult();
    }
}
