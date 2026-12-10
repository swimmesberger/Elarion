using AwesomeAssertions;
using Elarion.Modules;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Elarion.Tests.Services;

public sealed class ModuleSwitchesTests {
    private static IConfiguration Configuration(params (string Module, string Value)[] switches) {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(switches.Select(static s =>
                new KeyValuePair<string, string?>($"Modules:{s.Module}:Enabled", s.Value)))
            .Build();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(" ", true)]
    [InlineData("true", true)]
    [InlineData("False", false)]
    public void IsEnabled_ReadsTheSwitch_AndDefaultsToOn(string? value, bool expected) {
        var configuration = value is null ? Configuration() : Configuration(("Invoicing", value));

        ModuleSwitches.IsEnabled(configuration, "Invoicing").Should().Be(expected);
    }

    [Fact]
    public void IsEnabled_RejectsAValueThatIsNoBoolean() {
        var act = () => ModuleSwitches.IsEnabled(Configuration(("Invoicing", "nope")), "Invoicing");

        act.Should().Throw<InvalidOperationException>().WithMessage("*'Modules:Invoicing:Enabled' must be a boolean*");
    }

    [Fact]
    public void EnsureStartable_AcceptsAConsistentComposition() {
        ModuleSwitch[] modules = [
            new() { Name = "Pricing" },
            new() { Name = "Invoicing", IsSwitchable = true, DependsOn = ["Pricing"] },
            new() { Name = "Reports", IsSwitchable = true, DependsOn = ["Invoicing"] }
        ];

        // Switching off a module and every module that depends on it is fine.
        var act = () => ModuleSwitches.EnsureStartable(
            Configuration(("Invoicing", "false"), ("Reports", "false")), modules);

        act.Should().NotThrow();
    }

    [Fact]
    public void EnsureStartable_RefusesAnEnabledModuleThatDependsOnADisabledOne_NamingBoth() {
        ModuleSwitch[] modules = [
            new() { Name = "Invoicing", IsSwitchable = true },
            new() { Name = "Reports", IsSwitchable = true, DependsOn = ["Invoicing"] }
        ];

        var act = () => ModuleSwitches.EnsureStartable(Configuration(("Invoicing", "false")), modules);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Module 'Reports' depends on module 'Invoicing', which 'Modules:Invoicing:Enabled' switches off*");
    }

    [Fact]
    public void EnsureStartable_RefusesADependencyOnAModuleThatIsNotComposed() {
        ModuleSwitch[] modules = [new() { Name = "Reports", DependsOn = ["Invoicing"] }];

        var act = () => ModuleSwitches.EnsureStartable(Configuration(), modules);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Module 'Reports' depends on module 'Invoicing', which the application does not compose*");
    }

    [Fact]
    public void EnsureStartable_RefusesToSwitchOffAModuleTheHostDoesNotNameSwitchable() {
        ModuleSwitch[] modules = [new() { Name = "Pricing" }, new() { Name = "Invoicing", IsSwitchable = true }];

        var act = () => ModuleSwitches.EnsureStartable(
            Configuration(("Pricing", "false"), ("Invoicing", "false")), modules);

        act.Should().Throw<InvalidOperationException>()
            .Where(e => e.Message.Contains("module 'Pricing'", StringComparison.Ordinal)
                        && !e.Message.Contains("module 'Invoicing'", StringComparison.Ordinal));
    }

    [Fact]
    public void EnsureStartable_ReportsEveryProblemAtOnce() {
        ModuleSwitch[] modules = [
            new() { Name = "Pricing" },
            new() { Name = "Invoicing", IsSwitchable = true },
            new() { Name = "Reports", DependsOn = ["Invoicing", "Archive"] }
        ];

        var act = () => ModuleSwitches.EnsureStartable(
            Configuration(("Pricing", "false"), ("Invoicing", "false")), modules);

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().StartWith("The modules cannot start as configured:");
        message.Split(Environment.NewLine).Should().HaveCount(4);
    }
}
