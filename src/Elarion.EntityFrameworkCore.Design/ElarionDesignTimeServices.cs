using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.EntityFrameworkCore.Design;

/// <summary>
/// The design-time services <c>dotnet ef</c> loads for an application that references
/// <c>Elarion.EntityFrameworkCore.Design</c>: the migrations scaffolder that keeps old Designer files free of
/// entities (<see cref="SlimmingMigrationsScaffolder"/>).
/// </summary>
/// <remarks>
/// The package's build targets put a <see cref="DesignTimeServicesReferenceAttribute"/> naming this type on the
/// referencing assembly, so nothing has to be written by hand. EF Core runs referenced design-time services
/// before it adds its own with <c>TryAdd</c>, which is why registering the scaffolder here replaces the default.
/// </remarks>
public sealed class ElarionDesignTimeServices : IDesignTimeServices {
    /// <inheritdoc />
    public void ConfigureDesignTimeServices(IServiceCollection serviceCollection)
        => serviceCollection.AddScoped<IMigrationsScaffolder, SlimmingMigrationsScaffolder>();
}
