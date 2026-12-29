using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Coordination;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.Coordination;

public sealed class InProcessNodeHintsTests : NodeHintsContractTests {
    private protected override Task<(INodeHints Sender, INodeHints Hearer)> NodesAsync() {
        var hints = new InProcessNodeHints(NullLogger<InProcessNodeHints>.Instance);
        return Task.FromResult<(INodeHints, INodeHints)>((hints, hints));
    }

    [Fact]
    public async Task Spec0150_FR034_ATextIsHeardWhenSendReturns_AndNothingIsWaitedFor() {
        var (hints, _) = await NodesAsync();
        var log = new HintLog();
        await using var _1 = hints.Listen("one", log);

        hints.Send("one", "a");

        log.Heard.Should().Equal("a");
        hints.ReachesOtherNodes.Should().BeFalse();
        hints.CatchUpAsync(Ct).IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public void Spec0150_FR034_AHostIsOneNode_UnlessItSaysOtherwise_OnPostgreSqlToo() {
        using var provider = Host(static services => services.AddElarionPostgreSql("Host=localhost;Database=none"));

        provider.GetRequiredService<INodeHints>().Should().BeOfType<InProcessNodeHints>();
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("False", false)]
    public void Spec0150_FR034_TheSettingIsReadFromTheConfiguration_AndWinsOverCode(string value, bool several) {
        using var provider = Host(services => {
            services.AddElarionPostgreSql("Host=localhost;Database=none");
            services.AddElarionNodeHints(options => options.SeveralNodes = !several);
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection([KeyValuePair.Create<string, string?>("Elarion:SeveralNodes", value)]).Build());
        });

        provider.GetRequiredService<INodeHints>().ReachesOtherNodes.Should().Be(several);
    }

    [Fact]
    public void Spec0150_FR034_SeveralNodesWithoutAnythingThatReachesThem_IsRefused() {
        using var provider = Host(static services => services.AddSeveralNodes());

        FluentActions.Invoking(() => provider.GetRequiredService<INodeHints>()).Should().Throw<InvalidOperationException>()
            .WithMessage("*'Elarion:SeveralNodes' is true*registers an INodeHints of its own*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0150_FR021_AnApplicationsOwnChannel_ReplacesBoth_WithoutTheSetting(bool isFirst) {
        await using var own = new OutsideChannel().AddNode();
        await using var provider = Host(services => {
            if (isFirst) services.AddSingleton<INodeHints>(own);
            services.AddElarionPostgreSql("Host=localhost;Database=none");
            if (!isFirst) services.AddSingleton<INodeHints>(own);
        });

        provider.GetRequiredService<INodeHints>().Should().BeSameAs(own);
    }

    private static ServiceProvider Host(Action<IServiceCollection> configure) {
        var services = new ServiceCollection();
        configure(services);
        services.AddElarionNodeHints();
        return services.BuildServiceProvider();
    }
}

public sealed class OutsideChannelTests : NodeHintsContractTests {
    private readonly OutsideChannel _channel = new();

    private protected override Task<(INodeHints Sender, INodeHints Hearer)> NodesAsync() {
        return Task.FromResult<(INodeHints, INodeHints)>((_channel.AddNode(), _channel.AddNode()));
    }
}
