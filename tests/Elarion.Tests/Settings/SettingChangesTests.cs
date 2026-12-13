using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Settings;
using Elarion.Settings;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>Spec 0057: an admin form applies several settings at once, respecting deployment pins.</summary>
public sealed class SettingChangesTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Apply_WithoutPins_WritesEveryChangeInOrder() {
        using var provider = SettingsTestHost.Build();
        var manager = SettingsTestHost.Scoped<ISettingsManager>(provider);
        await manager.SetAsync(TestSettings.Enabled, false, cancellationToken: Ct);

        var applied = await manager.ApplyAsync(new SettingChanges()
            .Set(TestSettings.Port, 2525)
            .Set(TestSettings.Title, "Inbox")
            .Reset(TestSettings.Enabled), cancellationToken: Ct);

        applied.IsSuccess.Should().BeTrue();
        applied.Value.Written.Should().Equal("app:smtp:port", "app:title", "app:enabled");
        applied.Value.Unchanged.Should().BeEmpty();
        (await manager.GetAsync(TestSettings.Port, cancellationToken: Ct)).Should().Be(2525);
        (await manager.GetAsync(TestSettings.Title, cancellationToken: Ct)).Should().Be("Inbox");
        (await manager.GetResolvedAsync(TestSettings.Enabled, cancellationToken: Ct)).Source
            .Should().Be(SettingSource.Default);
    }

    [Fact]
    public async Task Apply_APinnedSettingLeftAsItIs_IsSkipped_AndTheOthersAreWritten() {
        using var provider = SettingsTestHost.Build(new Dictionary<string, string?> { ["app:smtp:port"] = "5" });
        var manager = SettingsTestHost.Scoped<ISettingsManager>(provider);

        var applied = await manager.ApplyAsync(new SettingChanges()
            .Set(TestSettings.Port, 5)
            .Set(TestSettings.Title, "Inbox"), cancellationToken: Ct);

        applied.IsSuccess.Should().BeTrue();
        applied.Value.Written.Should().Equal("app:title");
        applied.Value.Unchanged.Should().Equal("app:smtp:port");
        (await manager.GetAsync(TestSettings.Title, cancellationToken: Ct)).Should().Be("Inbox");
    }

    [Fact]
    public async Task Apply_ChangingAPinnedSetting_RefusesEverything_NamingTheKeyAndItsVariable() {
        using var provider = SettingsTestHost.Build(new Dictionary<string, string?> { ["app:smtp:port"] = "5" });
        var manager = SettingsTestHost.Scoped<ISettingsManager>(provider);

        var applied = await manager.ApplyAsync(new SettingChanges()
            .Set(TestSettings.Title, "Inbox")
            .Set(TestSettings.Port, 6), cancellationToken: Ct);

        applied.IsSuccess.Should().BeFalse();
        applied.Error.Code.Should().Be(SettingErrorCodes.Pinned);
        applied.Error.Kind.Should().Be(ErrorKind.BusinessRule);
        applied.Error.Message.Should().Contain("'app:smtp:port' (app__smtp__port)");
        applied.Error.Data.As<SettingChangesFailure>().Keys.Should().Equal("app:smtp:port");
        (await manager.GetResolvedAsync(TestSettings.Title, cancellationToken: Ct)).Source
            .Should().Be(SettingSource.Default, "a refused form writes nothing");
    }

    [Fact]
    public async Task Apply_ResettingAPinnedSetting_IsRefused() {
        using var provider = SettingsTestHost.Build(new Dictionary<string, string?> { ["app:title"] = "pinned" });
        var manager = SettingsTestHost.Scoped<ISettingsManager>(provider);

        var applied = await manager.ApplyAsync(new SettingChanges().Reset(TestSettings.Title), cancellationToken: Ct);

        applied.IsSuccess.Should().BeFalse();
        applied.Error.Code.Should().Be(SettingErrorCodes.Pinned);
    }

    [Fact]
    public async Task Apply_TwoPinnedSettingsChanged_AreNamedInOneFailure() {
        using var provider = SettingsTestHost.Build(new Dictionary<string, string?> {
            ["app:title"] = "pinned", ["app:smtp:port"] = "5",
        });
        var manager = SettingsTestHost.Scoped<ISettingsManager>(provider);

        var applied = await manager.ApplyAsync(new SettingChanges()
            .Set(TestSettings.Title, "other")
            .Set(TestSettings.Port, 6), cancellationToken: Ct);

        applied.Error.Data.As<SettingChangesFailure>().Keys.Should().Equal("app:title", "app:smtp:port");
        applied.Error.Message.Should().Contain("app__title").And.Contain("app__smtp__port");
    }

    [Fact]
    public void ModuleDefinitions_JoinTheCatalog_OnceEvenWhenTheHostListsThemToo() {
        var moduleOnly = new SettingDefinition<string>("module:name", new SettingDefinitionOptions(), "x");
        using var provider = SettingsTestHost.Build(customize: services => {
            services.AddSingleton(new ModuleSettingDefinitions("Module", [moduleOnly, TestSettings.Title]));
        });

        var catalog = provider.GetRequiredService<ISettingDefinitionCatalog>();

        catalog.All.Should().Contain(moduleOnly);
        catalog.All.Count(static d => d.Key == "app:title").Should().Be(1);
    }

    [Fact]
    public void ModuleDefinitions_WithAKeyAnotherDefinitionHas_AreRefused() {
        var clash = new SettingDefinition<string>("app:title", new SettingDefinitionOptions(), "x");
        using var provider = SettingsTestHost.Build(customize: services => {
            services.AddSingleton(new ModuleSettingDefinitions("Module", [clash]));
        });

        var build = () => provider.GetRequiredService<ISettingDefinitionCatalog>();

        build.Should().Throw<InvalidOperationException>().WithMessage("*app:title*");
    }
}
