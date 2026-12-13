using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// Spec 0054: the public base URL, its absolute URLs, its validation, and the default every <c>AddElarion</c> host
/// registers, answered outside a request.
/// </summary>
public sealed class PublicBaseUrlTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("https://gateway.example.com", "/ai-gateway/v1", "https://gateway.example.com/ai-gateway/v1")]
    [InlineData("https://gateway.example.com/", "/ai-gateway/v1", "https://gateway.example.com/ai-gateway/v1")]
    [InlineData("https://example.com/suite/", "/ai-gateway/v1?x=1", "https://example.com/suite/ai-gateway/v1?x=1")]
    [InlineData("https://example.com/suite", "/a#b", "https://example.com/suite/a#b")]
    [InlineData("HTTP://Example.COM:80/suite", "/", "http://example.com/suite/")]
    [InlineData("https://example.com:8443", "/invitations/42", "https://example.com:8443/invitations/42")]
    public void ToAbsoluteUrl_IsTheBaseUrlFollowedByThePath(string configured, string path, string expected) {
        var publicBaseUrl = Configured(configured);

        publicBaseUrl.ToAbsoluteUrl(path).AbsoluteUri.Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ai-gateway/v1")]
    [InlineData("https://other.example/x")]
    [InlineData("//other.example/x")]
    public void ToAbsoluteUrl_RefusesAPathThatIsNotApplicationRelative(string path) {
        var publicBaseUrl = Configured("https://gateway.example.com");

        var act = () => publicBaseUrl.ToAbsoluteUrl(path);

        act.Should().Throw<ArgumentException>().WithParameterName("path");
    }

    [Theory]
    [InlineData("gateway.example.com")]
    [InlineData("/suite")]
    [InlineData("ftp://gateway.example.com")]
    [InlineData("https://gateway.example.com/?a=1")]
    [InlineData("https://gateway.example.com/#top")]
    [InlineData("https://user@gateway.example.com")]
    [InlineData("https://user:secret@gateway.example.com")]
    public void TryParse_RefusesAValueThatIsNoPublicBaseUrl_NamingTheKey(string value) {
        PublicBaseUrl.TryParse(value, out var baseUrl, out var error).Should().BeFalse();

        baseUrl.Should().BeNull();
        error.Should().StartWith("PublicBaseUrl is '").And.Contain("absolute http or https URL");
    }

    [Fact]
    public void GetRequired_WithoutABaseUrl_FailsNamingTheKey() {
        IPublicBaseUrl unknown = new Fixed(null);

        var act = () => unknown.ToAbsoluteUrl("/invitations/42");

        act.Should().Throw<InvalidOperationException>().WithMessage("*set PublicBaseUrl in the host's configuration*");
    }

    [Fact]
    public async Task AHostWithTheValue_AnswersItOutsideARequest() {
        var builder = Builder();
        builder.Configuration[PublicBaseUrl.ConfigurationKey] = "https://example.com/suite/";
        Compose(builder);

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await using var scope = host.Services.CreateAsyncScope();
        var publicBaseUrl = scope.ServiceProvider.GetRequiredService<IPublicBaseUrl>();

        publicBaseUrl.Find()!.AbsoluteUri.Should().Be("https://example.com/suite");
        publicBaseUrl.ToAbsoluteUrl("/invitations/42").AbsoluteUri.Should().Be("https://example.com/suite/invitations/42");
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task AHostWithoutTheValue_AnswersNone_AndBuildingAUrlFails() {
        var builder = Builder();
        Compose(builder);

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await using var scope = host.Services.CreateAsyncScope();
        var publicBaseUrl = scope.ServiceProvider.GetRequiredService<IPublicBaseUrl>();

        publicBaseUrl.Find().Should().BeNull();
        var act = () => publicBaseUrl.ToAbsoluteUrl("/invitations/42");
        act.Should().Throw<InvalidOperationException>().WithMessage("*PublicBaseUrl*");
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task AHostWithAMalformedValue_RefusesToStart_NamingTheKey() {
        var builder = Builder();
        builder.Configuration[PublicBaseUrl.ConfigurationKey] = "gateway.example.com";
        Compose(builder);

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("PublicBaseUrl is 'gateway.example.com', not an absolute http or https URL");
    }

    [Fact]
    public async Task AnApplicationsOwnRegistration_TakesPrecedence() {
        var builder = Builder();
        builder.Configuration[PublicBaseUrl.ConfigurationKey] = "https://example.com";
        builder.Services.AddScoped<IPublicBaseUrl>(static _ => new Fixed(new Uri("https://tenant-a.example.org")));
        Compose(builder);

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await using var scope = host.Services.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<IPublicBaseUrl>().ToAbsoluteUrl("/x").AbsoluteUri
            .Should().Be("https://tenant-a.example.org/x");
        await host.StopAsync(Ct);
    }

    private static IPublicBaseUrl Configured(string value) {
        PublicBaseUrl.TryParse(value, out var baseUrl, out var error).Should().BeTrue(error);
        return new Fixed(baseUrl);
    }

    private static HostApplicationBuilder Builder() {
        return Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
    }

    private static void Compose(IHostApplicationBuilder builder) {
        ElarionComposition.Compose(builder, static elarion => elarion.UseInMemory(), static _ => { }, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }

    private sealed class Fixed(Uri? baseUrl) : IPublicBaseUrl {
        public Uri? Find() {
            return baseUrl;
        }
    }
}
