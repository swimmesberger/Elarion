using AwesomeAssertions;
using Elarion.Abstractions.Settings;
using Elarion.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>Spec 0057: a composed module that declares settings needs the host's settings subsystem.</summary>
public sealed class ModuleSettingsStartCheckTests {
    private static readonly SettingDefinition<string> Currency =
        new("billing:currency", new SettingDefinitionOptions(), "EUR");

    [Fact]
    public void AModuleWithSettings_WithoutTheSubsystem_RefusesToBuild_InOneSentence() {
        var builder = Builder();
        builder.Services.AddSingleton(new ModuleSettingDefinitions("Billing", [Currency]));
        Compose(builder);

        var act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "The host cannot start:*- Module Billing declares settings, and the settings subsystem is not registered: "
            + "call AddElarionSettings (Elarion.Settings), and AddElarionSqlSettings (Elarion.Settings.Sql) to keep them "
            + "in the database.");
    }

    [Fact]
    public void AModuleWithSettings_WithTheSubsystem_Builds_AndTheCatalogHoldsThem() {
        var builder = Builder();
        builder.Services.AddSingleton(new ModuleSettingDefinitions("Billing", [Currency]));
        builder.Services.AddElarionSettings();
        Compose(builder);

        using var host = builder.Build();

        host.Services.GetRequiredService<Elarion.Settings.ISettingDefinitionCatalog>().All.Should().Contain(Currency);
    }

    [Fact]
    public void ModulesWithoutSettings_NeedNoSubsystem() {
        var builder = Builder();
        builder.Services.AddSingleton(new ModuleSettingDefinitions("Billing", []));
        Compose(builder);

        var act = () => builder.Build().Dispose();

        act.Should().NotThrow();
    }

    private static HostApplicationBuilder Builder() {
        return Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
    }

    private static void Compose(IHostApplicationBuilder builder) {
        ElarionComposition.Compose(builder, static elarion => elarion.UseInMemory(), static _ => { },
            static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }
}
