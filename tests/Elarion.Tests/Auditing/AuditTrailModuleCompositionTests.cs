using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Hosting;
using Elarion.Auditing.PostgreSql;
using Elarion.Auditing.PostgreSql.Operations;
using Elarion.Hosting;
using Elarion.Tests.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using AuditTrailSets = Elarion.Auditing.PostgreSql.ElarionPermissionSets.AuditTrail;

namespace Elarion.Tests.Auditing;

/// <summary>
/// The module AuditTrail as its package ships it (spec 0164, FR-004 to FR-007): its operations with a permission each, the
/// sets read and operate, and what a host with an audit trail of its own is told.
/// </summary>
public sealed class AuditTrailModuleCompositionTests {
    private static readonly string[] Reads = [AuditTrailModule.List, AuditTrailModule.Get, AuditTrailModule.Status];

    [Fact]
    public void Spec0164_FR004_FR005_TheModule_DeclaresAPermissionPerOperation_AndOneForAllTenants_InASetOfItsOwn() {
        var services = new ServiceCollection();
        AuditTrailModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionAuthorization();
        using var provider = services.BuildServiceProvider();

        var module = provider.GetRequiredService<IPermissionCatalog>().Modules.Single();

        module.Module.Should().Be("AuditTrail");
        module.Permissions.Select(static entry => entry.Permission).Should()
            .BeEquivalentTo("auditTrail.list", "auditTrail.get", "auditTrail.status", "auditTrail.export", "auditTrail.allTenants");
        AuditTrailSets.Read.Should().Be("auditTrail:read");
        AuditTrailSets.Operate.Should().Be("auditTrail:operate");
        module.PermissionSets.Single(static set => set.Id == AuditTrailSets.Read).Permissions.Should().BeEquivalentTo(Reads);
        module.PermissionSets.Single(static set => set.Id == AuditTrailSets.Operate).Permissions
            .Should().BeEquivalentTo([.. Reads, AuditTrailModule.Export]);
        AuditTrailSets.ReadAllTenants.Should().Be("auditTrail:readAllTenants");
        module.PermissionSets.Single(static set => set.Id == AuditTrailSets.ReadAllTenants).Permissions
            .Should().BeEquivalentTo(AuditTrailModule.AllTenants);
    }

    [Fact]
    public void Spec0164_FR006_AHostWithATrailOfItsOwn_IsToldItHasNoReader_AndOneWithAReaderOfItsOwnStarts() {
        var build = () => Build(static services => services.AddScoped<IAuditTrail, OwnTrail>());
        build.Should().Throw<InvalidOperationException>()
            .WithMessage("*Module AuditTrail requires IAuditTrailReader, and no implementation is registered.*");

        using var host = Build(static services => {
            services.AddScoped<IAuditTrail, OwnTrail>();
            services.AddScoped<IAuditTrailReader, OwnReader>();
        });
        host.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IAuditTrailReader)).Should().BeTrue();
    }

    // ADR-0306: the operations are a use of the trail, also the one that is not audited itself.
    [Fact]
    public void Spec0164_FR004_AHostThatNamesTheModule_HasTheTrail_AndIsRefusedOnAnotherDatabase() {
        var services = new ServiceCollection();
        AuditTrailModuleElarionModuleServices.RecordUses(services, false);
        services.Select(static descriptor => descriptor.ImplementationInstance).OfType<ElarionCapabilityUse>()
            .Where(static use => use is { Capability: ElarionCapability.Auditing, IsRequired: true } && use.Contract == typeof(IAuditTrailReader))
            .Select(static use => use.Handler)
            .Should().Contain(nameof(GetAuditTrailStatusHandler));

        using (var host = Build(static _ => { }))
            host.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IAuditTrailReader)).Should().BeTrue();

        var build = () => Build(static _ => { }, static elarion => elarion.UseInMemory());
        build.Should().Throw<InvalidOperationException>().Which.Message.Should()
            .Contain("Module AuditTrail needs IAuditTrail, and none is registered: reference Elarion.Auditing, and run the host on "
                     + "PostgreSQL (UsePostgreSql), or take \"AuditTrail\" out of [assembly: OptInModules].")
            .And.NotContain("requires IAuditTrailReader", "the reader comes with the trail");
    }

    private static IHost Build(Action<IServiceCollection> before, Action<IElarionBuilder>? database = null) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        before(builder.Services);
        ElarionComposition.Compose(builder, database ?? (static elarion => elarion.UsePostgreSql("Host=unused")), static elarion => {
            // What the generated composition of a host that names the module does.
            elarion.NameModules("AuditTrail");
            AuditTrailModuleElarionModuleServices.RecordUses(elarion.Services, false);
            elarion.RequirePort("AuditTrail", typeof(IAuditTrailReader));
            PostgreSqlAuditingPackageDefaults.Register(elarion);
        }, static (services, _) => services.BuildServiceProvider());
        return builder.Build();
    }

    private sealed class OwnTrail : IAuditTrail {
        public ValueTask<AuditRecordDurability> RecordAsync(Func<AuditRecord> buildRecord, CancellationToken cancellationToken) {
            throw new NotSupportedException();
        }

        public ValueTask RecordDetachedAsync(AuditRecord record, CancellationToken cancellationToken) {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OwnReader : IAuditTrailReader {
        public ValueTask<Result<AuditTrailPage>> ListAsync(AuditTrailFilter filter, Elarion.Abstractions.Paging.IKeysetPageRequest page,
            CancellationToken cancellationToken) {
            throw new NotSupportedException();
        }

        public ValueTask<AuditTrailEntry?> FindAsync(Guid id, CancellationToken cancellationToken) {
            throw new NotSupportedException();
        }

        public IAsyncEnumerable<AuditRecord> ReadAsync(AuditTrailFilter filter, CancellationToken cancellationToken) {
            throw new NotSupportedException();
        }

        public ValueTask<AuditTrailStatus> StatusAsync(CancellationToken cancellationToken) {
            throw new NotSupportedException();
        }
    }
}
