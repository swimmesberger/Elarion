using AwesomeAssertions;
using Elarion.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>The options of the jobs, from code and from the section <c>Elarion:Jobs</c> (spec 0068, FR-025).</summary>
public sealed class JobsOptionsTests {
    [Fact]
    public void Spec0068_FR025_APerNodeLimitOfZero_IsReadFromConfiguration() {
        var options = Options([new("Elarion:Jobs:Queues:ocr:PerNode", "0")]);

        options.Queues["ocr"].PerNode.Should().Be(0);
    }

    [Fact]
    public void Spec0068_FR025_ConfigurationIsReadOnTopOfCode_ValueByValue() {
        var options = Options(
            [new("Elarion:Jobs:Queues:convert:PerNode", "0")],
            static options => {
                options.Queues["convert"] = new JobQueueOptions { PerNode = 20, AcrossNodes = 40 };
                options.Queues["analysis"] = new JobQueueOptions { PerNode = 2 };
            });

        options.Queues["convert"].PerNode.Should().Be(0);
        options.Queues["convert"].AcrossNodes.Should().Be(40);
        options.Queues["analysis"].PerNode.Should().Be(2);
    }

    [Theory]
    [InlineData("Elarion:Jobs:Queues:ocr:PerNode", "-1", "zero or a positive integer")]
    [InlineData("Elarion:Jobs:Queues:ocr:PerNode", "many", "zero or a positive integer")]
    [InlineData("Elarion:Jobs:Queues:ocr:AcrossNodes", "0", "a positive integer")]
    [InlineData("Elarion:Jobs:MaxConcurrentJobs", "0", "a positive integer")]
    public void Spec0068_FR025_ALimitThatCannotBeRead_IsRefusedByItsWholeKey(string key, string value, string expected) {
        var read = () => Options([new(key, value)]);

        read.Should().Throw<InvalidOperationException>().WithMessage($"*'{key}' must be {expected}.");
    }

    [Fact]
    public void Spec0093_FR001_FR002_AWeight_IsOneByDefault_AndConfigurationIsReadOnTopOfCode() {
        var options = Options(
            [
                new("Elarion:Jobs:Queues:ocr-normal:Weight", "3"), new("Elarion:Jobs:Queues:ocr-premium:PerNode", "4"),
                new("Elarion:Jobs:Queues:ocr:PerNode", "2")
            ],
            static options => {
                options.Queues["ocr-normal"] = new JobQueueOptions { Weight = 5 };
                options.Queues["ocr-premium"] = new JobQueueOptions { Weight = 8 };
            });

        options.Queues["ocr"].Weight.Should().Be(1);
        options.Queues["ocr-normal"].Weight.Should().Be(3);
        options.Queues["ocr-premium"].Weight.Should().Be(8, "the section sets a limit of the queue and no weight");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("1001")]
    [InlineData("x")]
    public void Spec0093_FR003_AWeightThatIsNoWholeNumberFromOneToAThousand_IsRefused_AndTheMessageSaysWhatToUse(string value) {
        var read = () => Options([new("Elarion:Jobs:Queues:ocr:Weight", value)]);

        read.Should().Throw<InvalidOperationException>()
            .WithMessage("*'Elarion:Jobs:Queues:ocr:Weight' must be a whole number from 1 to 1000.*lower Priority*PerNode to 0*pause*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1001)]
    public void Spec0093_FR003_AWeightOutsideTheRange_IsRefusedInCodeToo(int value) {
        var set = () => new JobQueueOptions { Weight = value };

        set.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*Weight*from 1 to 1000*lower Priority*");
        new JobQueueOptions { Weight = 1000 }.Weight.Should().Be(1000);
    }

    private static JobsOptions Options(
        IEnumerable<KeyValuePair<string, string?>> configuration, Action<JobsOptions>? configure = null) {
        var root = new ConfigurationBuilder().AddInMemoryCollection(configuration).Build();
        using var services = new ServiceCollection().AddElarionJobs(root, configure).BuildServiceProvider();

        return services.GetRequiredService<IOptions<JobsOptions>>().Value;
    }
}
