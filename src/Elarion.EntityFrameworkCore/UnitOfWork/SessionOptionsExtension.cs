using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>
/// Gives a context on the SQL session the two EF Core services that refuse what the session owns (ADR-0303):
/// <see cref="SessionTransactionManager"/> and <see cref="SessionMigrator"/>. It carries no state, so every such context on
/// one database provider shares EF Core's internal service provider.
/// </summary>
/// <remarks>
/// It is added after the provider's options, and EF Core applies the extensions in that order, so the provider's migrator is
/// registered when this one wraps it.
/// </remarks>
internal sealed class SessionOptionsExtension : IDbContextOptionsExtension {
    public static SessionOptionsExtension Instance { get; } = new();

    private DbContextOptionsExtensionInfo? _info;

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) {
        services.Replace(ServiceDescriptor.Scoped<IDbContextTransactionManager, SessionTransactionManager>());

        // The provider's own migrator stays behind the wrapper, made from its registration: naming EF Core's type would tie
        // this package to an internal constructor.
        if (services.LastOrDefault(static service => service.ServiceType == typeof(IMigrator)) is { ImplementationType: { } migrator })
            services.Replace(ServiceDescriptor.Scoped<IMigrator>(provider => new SessionMigrator(
                (IMigrator)ActivatorUtilities.CreateInstance(provider, migrator),
                provider.GetRequiredService<IRelationalConnection>(),
                provider.GetRequiredService<ICurrentDbContext>())));
    }

    public void Validate(IDbContextOptions options) {
    }

    private sealed class ExtensionInfo(SessionOptionsExtension extension) : DbContextOptionsExtensionInfo(extension) {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "on the SQL session ";

        public override int GetServiceProviderHashCode() {
            return 0;
        }

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) {
            return other is ExtensionInfo;
        }

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) {
            debugInfo["Elarion:SqlSession"] = "1";
        }
    }
}
