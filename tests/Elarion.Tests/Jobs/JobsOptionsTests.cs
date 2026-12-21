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

    private static JobsOptions Options(
        IEnumerable<KeyValuePair<string, string?>> configuration, Action<JobsOptions>? configure = null) {
        var root = new ConfigurationBuilder().AddInMemoryCollection(configuration).Build();
        using var services = new ServiceCollection().AddElarionJobs(root, configure).BuildServiceProvider();

        return services.GetRequiredService<IOptions<JobsOptions>>().Value;
    }
}
