using AwesomeAssertions;
using Elarion.Queues;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>The limits of the queues jobs wait in, from code and from the section <c>Elarion:Queues</c> (spec 0068, FR-025).</summary>
public sealed class JobsOptionsTests {
    [Fact]
    public void Spec0068_FR025_APerNodeLimitOfZero_IsReadFromConfiguration() {
        var options = Options([new("Elarion:Queues:ByName:ocr:PerNode", "0")]);

        options.ByName["ocr"].PerNode.Should().Be(0);
    }

    [Fact]
    public void Spec0068_FR025_ConfigurationIsReadOnTopOfCode_ValueByValue() {
        var options = Options(
            [new("Elarion:Queues:ByName:convert:PerNode", "0")],
            static options => {
                options.ByName["convert"] = new QueueOptions { PerNode = 20, AcrossNodes = 40 };
                options.ByName["analysis"] = new QueueOptions { PerNode = 2 };
            });

        options.ByName["convert"].PerNode.Should().Be(0);
        options.ByName["convert"].AcrossNodes.Should().Be(40);
        options.ByName["analysis"].PerNode.Should().Be(2);
    }

    [Theory]
    [InlineData("Elarion:Queues:ByName:ocr:PerNode", "-1", "a whole number from 0")]
    [InlineData("Elarion:Queues:ByName:ocr:PerNode", "many", "a whole number from 0")]
    [InlineData("Elarion:Queues:ByName:ocr:AcrossNodes", "0", "a whole number from 1")]
    [InlineData("Elarion:Queues:MaxConcurrency", "0", "a whole number from 1")]
    public void Spec0068_FR025_ALimitThatCannotBeRead_IsRefusedByItsWholeKey(string key, string value, string expected) {
        var read = () => Options([new(key, value)]);

        read.Should().Throw<InvalidOperationException>().WithMessage($"*'{key}' must be {expected}.");
    }

    [Fact]
    public void Spec0093_FR001_FR002_AWeight_IsOneByDefault_AndConfigurationIsReadOnTopOfCode() {
        var options = Options(
            [
                new("Elarion:Queues:ByName:ocr-normal:Weight", "3"), new("Elarion:Queues:ByName:ocr-premium:PerNode", "4"),
                new("Elarion:Queues:ByName:ocr:PerNode", "2")
            ],
            static options => {
                options.ByName["ocr-normal"] = new QueueOptions { Weight = 5 };
                options.ByName["ocr-premium"] = new QueueOptions { Weight = 8 };
            });

        options.ByName["ocr"].Weight.Should().Be(1);
        options.ByName["ocr-normal"].Weight.Should().Be(3);
        options.ByName["ocr-premium"].Weight.Should().Be(8, "the section sets a limit of the queue and no weight");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("1001")]
    [InlineData("x")]
    public void Spec0093_FR003_AWeightThatIsNoWholeNumberFromOneToAThousand_IsRefused_AndTheMessageSaysWhatToUse(string value) {
        var read = () => Options([new("Elarion:Queues:ByName:ocr:Weight", value)]);

        read.Should().Throw<InvalidOperationException>()
            .WithMessage("*'Elarion:Queues:ByName:ocr:Weight' must be a whole number from 1 to 1000.*lower Priority*PerNode to 0*pause*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1001)]
    public void Spec0093_FR003_AWeightOutsideTheRange_IsRefusedInCodeToo(int value) {
        var set = () => new QueueOptions { Weight = value };

        set.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*Weight*from 1 to 1000*lower Priority*");
        new QueueOptions { Weight = 1000 }.Weight.Should().Be(1000);
    }

    private static QueuesOptions Options(
        IEnumerable<KeyValuePair<string, string?>> configuration, Action<QueuesOptions>? configure = null) {
        var root = new ConfigurationBuilder().AddInMemoryCollection(configuration).Build();
        using var services = new ServiceCollection().AddSingleton<IConfiguration>(root).AddElarionQueues(configure).BuildServiceProvider();

        return services.GetRequiredService<IOptions<QueuesOptions>>().Value;
    }
}
