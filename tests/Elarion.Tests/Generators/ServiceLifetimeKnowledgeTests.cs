using Elarion.Sql.Tenancy;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Elarion.Agents;
using Elarion.Generators;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Identity;
using Elarion.Tests.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// ADR-0323: the generator's table of lifetimes says of the framework's own services what their registrations say. A
/// service added to a package with a scoped registration belongs in <c>ServiceLifetimeKnowledge</c>.
/// </summary>
public sealed partial class ServiceLifetimeKnowledgeTests {
    // A singleton in an application with one database, and it holds no connection, so an actor may take it.
    private const string Database = "global::Elarion.Sql.ISqlDatabase";

    [Fact]
    public void EveryServiceThePackagesRegisterPerScope_IsOneAnActorCannotTake() {
        var perScope = PackageServices()
            .Where(static service => service.Lifetime is not ServiceLifetime.Singleton)
            .Select(static service => NameOf(service.ServiceType))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();
        perScope.Should().HaveCountGreaterThan(40, "the packages register that many")
            .And.Contain(Database, "each tenant has a database of its own here");

        string.Join(", ", perScope.Except([Database]).Except(ReportedForAnActor(perScope))).Should().BeEmpty("the table has to name each of them");
    }

    [Fact]
    public void WhatThePackagesRegisterAsSingletonOnly_IsNothingAnActorIsRefused() {
        var services = PackageServices();
        var perScope = services.Where(static service => service.Lifetime is not ServiceLifetime.Singleton)
            .Select(static service => service.ServiceType).ToHashSet();
        var singletons = services.Select(static service => service.ServiceType)
            .Where(type => !perScope.Contains(type))
            .Select(NameOf)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();

        string.Join(", ", ReportedForAnActor(singletons)).Should().BeEmpty("they live as long as the actor");
    }

    /// <summary>The public services of an application on PostgreSQL that uses every package with durable work.</summary>
    private static ServiceDescriptor[] PackageServices() {
        const string connection = "Host=nowhere";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connection);
        services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        services.AddElarionTenantStores(PostgreSqlTenantStores.On(connection));
        services.AddElarionTenantScoping();
        services.AddElarionClaimsCurrentUser();
        services.AddElarionAuthorization();
        services.AddElarionPostgreSqlResourceGrants();
        services.AddElarionIdentity<SqlUser, SqlRole>().AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>();
        services.AddElarionPostgreSqlIdentityPeopleDirectory();
        services.AddElarionPostgreSqlIdentityPrincipalDirectory<Guid>();
        services.AddElarionSignIns();
        services.AddElarionValidation();
        services.AddElarionAuditing();
        services.AddElarionPostgreSqlAuditing();
        services.AddElarionIdempotency();
        services.AddElarionPostgreSqlIdempotency();
        services.AddElarionOpenFeature();
        services.AddElarionAfterCommit();
        services.AddElarionHandlerSender();
        services.AddElarionOperationSender();
        services.AddElarionOperationAdmission();
        services.AddElarionDomainEventBus();
        services.AddElarionQueues();
        services.AddElarionJournals();
        services.AddElarionDurableEvents();
        services.AddElarionJobs();
        services.AddElarionDurableObjects();
        services.AddElarionWorkflows();
        services.AddElarionConnections();
        services.AddElarionPostgreSqlClientCalls();
        services.AddElarionPostgreSqlClientCommands();
        services.AddElarionClientEvents();
        services.AddElarionSettings();
        services.AddElarionSqlSettings();
        services.AddElarionPostgreSqlBlobStore();
        services.AddElarionPostgreSqlBlobLifecycle();
        services.AddElarionPostgreSqlStagedUploads();
        services.AddElarionUploadedFiles();
        services.AddElarionPostgreSqlDevices();
        services.AddElarionDeviceUpdates(static options => options.PublicKeys.Add(ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportSubjectPublicKeyInfoPem()));
        services.AddElarionAppPasswords();
        services.AddElarionPostgreSqlAppPasswords();
        services.AddElarionPostgreSqlWebDav();
        services.AddElarionWebDav();
        services.AddElarionCalDav();
        services.AddElarionCardDav();
        services.AddElarionSqlWebPush(static options => options.Subject = "mailto:ops@example.com");
        services.AddElarionMail();
        services.AddElarionWebhooks();
        services.AddElarionWebhookReceivers();
        services.AddElarionSpreadsheets();
        services.AddElarionAgents(new AgentsOptions(), AppContext.BaseDirectory);
        services.AddElarionDbContext<StoreHostDbContext>(static (options, connection) => options.UseNpgsql(connection));
        services.AddElarionResourceGrantFilters<StoreHostDbContext>();
        services.AddElarionActorSystem();

        return [
            .. services.Where(static service => !service.IsKeyedService && service.ServiceType.IsVisible &&
                                                service.ServiceType.Assembly.GetName().Name!.StartsWith("Elarion", StringComparison.Ordinal))
        ];
    }

    /// <summary>Those of <paramref name="services"/> that <c>ELACT015</c> names when an actor takes them all.</summary>
    private static string[] ReportedForAnActor(string[] services) {
        var parameters = services.Select(static (service, index) => $"        {service} s{index}");
        var source = $$"""
                       namespace Sample {
                           [Elarion.Abstractions.Modules.AppModule("Sample")]
                           public static class SampleModule { }

                           [Elarion.Actors.Actor]
                           public sealed class GreedyActor(
                       {{string.Join(",\n", parameters)}}) {
                               public System.Threading.Tasks.Task Work() => System.Threading.Tasks.Task.CompletedTask;
                           }
                       }
                       """;
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ServiceLifetimeKnowledgeTests",
            [CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: ct)],
            [
                .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(static path => SharedMetadataReferences.FromFile(path))
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics(ct).Where(static d => d.Severity is DiagnosticSeverity.Error).Should().BeEmpty();

        var lines = source.Split('\n');
        return [
            .. CSharpGeneratorDriver.Create(new ActorRegistrationGenerator()).WithUpdatedParseOptions(parseOptions)
                .RunGenerators(compilation, ct).GetRunResult().Diagnostics
                .Where(static d => d.Id is "ELACT015")
                .Select(d => Parameter().Match(lines[d.Location.GetLineSpan().StartLinePosition.Line]).Groups[1].Value)
        ];
    }

    private static string NameOf(Type type) {
        var name = "global::" + type.FullName!.Split('[')[0].Replace('+', '.');
        if (!type.IsGenericType) return name;
        var arguments = type.GetGenericArguments().Select(static argument =>
            !argument.IsGenericParameter ? NameOf(argument)
            : argument.GenericParameterAttributes.HasFlag(System.Reflection.GenericParameterAttributes.NotNullableValueTypeConstraint) ? "global::System.Guid"
            : "global::System.Exception");
        return $"{name.Split('`')[0]}<{string.Join(", ", arguments)}>";
    }

    [GeneratedRegex(@"^\s*(global::.+) s\d+[,)]")]
    private static partial Regex Parameter();
}
