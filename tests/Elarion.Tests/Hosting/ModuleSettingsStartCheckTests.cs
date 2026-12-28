using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Settings;
using Elarion.Hosting;
using Elarion.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// Spec 0057: a composed module that declares settings needs the host's settings, and lists them among its host requirements
/// (spec 0055). The definitions stand for the use of a module compiled before uses of settings were recorded (spec 0155, FR-007).
/// </summary>
public sealed class ModuleSettingsStartCheckTests {
    private static readonly SettingDefinition<string> Currency =
        new("billing:currency", new SettingDefinitionOptions(), "EUR");

    [Fact]
    public void AModuleWithSettings_WithoutTheSettings_RefusesToBuild_InOneSentence() {
        var builder = Builder();
        builder.Services.AddSingleton(new ModuleSettingDefinitions("Billing", [Currency]));
        Compose(builder);

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "The host cannot start:*- Class [SettingDefinitions] of module Billing declares settings, and no ISettingsManager is "
            + "registered: reference Elarion.Settings.Sql, and name the database with UsePostgreSql, UseSqlite or UseInMemory.");
    }

    [Fact]
    public void AModuleWithSettings_WithTheSettings_Builds_AndTheCatalogHoldsThem() {
        var builder = Builder();
        builder.Services.AddSingleton(new ModuleSettingDefinitions("Billing", [Currency]));
        builder.Services.AddElarionSettings();
        Compose(builder);

        using var host = builder.Build();

        host.Services.GetRequiredService<ISettingDefinitionCatalog>().All.Should().Contain(Currency);
    }

    [Fact]
    public void ModulesWithoutSettings_NeedNone() {
        var builder = Builder();
        builder.Services.AddSingleton(new ModuleSettingDefinitions("Billing", []));
        Compose(builder);

        var act = () => builder.Build().Dispose();

        act.Should().NotThrow();
    }

    [Fact]
    public void AModuleWithSettings_ListsThem_AsAHostRequirement() {
        var without = Builder();
        without.Services.AddSingleton(new ModuleSettingDefinitions("Billing", [Currency]));
        Compose(without);
        var with = Builder();
        with.Services.AddSingleton(new ModuleSettingDefinitions("Billing", [Currency]));
        with.Services.AddElarionSettings();
        Compose(with);

        ElarionHostRequirements.Of(without.Services, "Billing").Should().ContainSingle().Which.Should().BeEquivalentTo(new {
            Module = "Billing", Kind = ElarionHostRequirementKind.Capability, Capability = ElarionCapability.Settings,
            Service = "ISettingsManager", IsProvided = false
        });
        ElarionHostRequirements.Of(with.Services, "Billing").Should().ContainSingle()
            .Which.IsProvided.Should().BeTrue();
    }

    [Fact]
    public void AModuleWithoutSettings_ListsNoSettingsRequirement() {
        var builder = Builder();
        builder.Services.AddSingleton(new ModuleSettingDefinitions("Billing", []));
        Compose(builder);

        ElarionHostRequirements.Of(builder.Services, "Billing").Should().BeEmpty();
    }

    [Fact]
    public void Spec0155_AReferencedSettingsPackage_ProvidesThem_ByTheDeclarationAlone() {
        var builder = Builder();
        builder.Services.AddSingleton(new ModuleSettingDefinitions("Billing", [Currency]));
        Compose(builder, SettingsPackageDefaults.Register);

        using var host = builder.Build();

        host.Services.GetRequiredService<ISettingDefinitionCatalog>().All.Should().Contain(Currency);
    }

    private static HostApplicationBuilder Builder() {
        return Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
    }

    private static void Compose(IHostApplicationBuilder builder, Action<IElarionBuilder>? compose = null) {
        ElarionComposition.Compose(builder, static elarion => elarion.UseInMemory(), compose ?? (static _ => { }),
            static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }
}
