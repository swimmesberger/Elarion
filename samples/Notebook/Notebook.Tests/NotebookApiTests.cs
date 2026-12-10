using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Notebook.Api.Modules.Comments;
using Notebook.Api.Modules.Pages;
using Notebook.Text;
using Xunit;

namespace Notebook.Tests;

/// <summary>
/// The two modules over the shared kernel (ADR-0180): the formatted text is described once, by the kernel's generated
/// metadata, which both modules contribute and the canonical options hold once; pages and comments read and write it
/// over HTTP. <c>samples/Notebook/aot-smoke.sh</c> sends the same requests to the NativeAOT binary.
/// </summary>
public sealed class NotebookApiTests : IAsyncLifetime {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WebApplicationFactory<Program> _factory = null!;
    private List<IJsonTypeInfoResolver>? _resolvers;

    public ValueTask InitializeAsync() {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.ConfigureElarionJson(options => _resolvers = [.. options.TypeInfoResolvers])));
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() {
        await _factory.DisposeAsync();
    }

    [Fact]
    public void TheSharedTypes_AreDescribedByTheKernel_AndByNeitherModule() {
        var serialization = _factory.Services.GetRequiredService<IElarionJsonSerialization>();

        foreach (var shared in new[] { typeof(RichText), typeof(Block), typeof(Run), typeof(RunStyle), typeof(Reaction) }) {
            PagesModuleElarionJsonMetadata.Default.GetTypeInfo(shared).Should().BeNull(shared.Name);
            CommentsModuleElarionJsonMetadata.Default.GetTypeInfo(shared).Should().BeNull(shared.Name);
            serialization.GetTypeInfo(shared).OriginatingResolver.Should()
                .BeSameAs(ElarionSharedJsonMetadata.Default, shared.Name);
        }

        serialization.GetTypeInfo(typeof(Page)).OriginatingResolver.Should()
            .BeSameAs(PagesModuleElarionJsonMetadata.Default);
        serialization.GetTypeInfo(typeof(Comment)).OriginatingResolver.Should()
            .BeSameAs(CommentsModuleElarionJsonMetadata.Default);
        _resolvers.Should().ContainSingle(resolver => ReferenceEquals(resolver, ElarionSharedJsonMetadata.Default),
            "both modules contribute the shared metadata, and the canonical options hold it once");
    }

    [Fact]
    public async Task APage_WritesAndReadsItsFormattedText() {
        using var client = _factory.CreateClient();

        var saved = await client.PutAsync("/pages", Json(WelcomePage), Ct);
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        var page = JsonNode.Parse(await saved.Content.ReadAsStringAsync(Ct))!;

        page["revision"]!.GetValue<int>().Should().Be(1);
        JsonNode.DeepEquals(page["body"], JsonNode.Parse(WelcomePage)!["body"]).Should().BeTrue(page.ToJsonString());

        var read = JsonNode.Parse(await client.GetStringAsync("/pages/welcome", Ct))!;
        JsonNode.DeepEquals(read, page).Should().BeTrue(read.ToJsonString());
        (await client.GetAsync("/pages/missing", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AComment_WritesItsFormattedText_ItsMood_AndItsReactionsByName() {
        using var client = _factory.CreateClient();

        var added = await client.PostAsync("/comments", Json(
            """
            {"pageSlug":"welcome","body":{"blocks":[{"type":"paragraph","runs":[{"text":"Agreed","style":"Italic"}]}]},"mood":"Insightful"}
            """), Ct);
        added.StatusCode.Should().Be(HttpStatusCode.OK, await added.Content.ReadAsStringAsync(Ct));
        var comment = JsonNode.Parse(await added.Content.ReadAsStringAsync(Ct))!;
        comment["mood"]!.GetValue<string>().Should().Be("Insightful");
        var id = comment["id"]!.GetValue<Guid>();

        var reaction = $$"""{"commentId":"{{id}}","reaction":"Like"}""";
        await client.PostAsync("/comments/reactions", Json(reaction), Ct);
        var reacted = await client.PostAsync("/comments/reactions", Json(reaction), Ct);
        reacted.StatusCode.Should().Be(HttpStatusCode.OK, await reacted.Content.ReadAsStringAsync(Ct));

        var comments = JsonNode.Parse(await client.GetStringAsync("/pages/welcome/comments", Ct))!.AsArray();
        comments.Should().ContainSingle();
        comments[0]!["reactions"]!.ToJsonString().Should().Be("""{"Like":2}""");
        comments[0]!["body"]!.ToJsonString().Should()
            .Be("""{"blocks":[{"type":"paragraph","runs":[{"text":"Agreed","style":"Italic"}]}]}""");
    }

    // Every operation is [AllowAnonymous]: the application has no permission to grant, so the host, which grants none,
    // starts without the warning that it grants nothing.
    [Fact]
    public async Task AnApplicationOfAnonymousOperations_StartsWithoutTheGrantWarning() {
        var warnings = new WarningCollector();
        await using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(warnings)));
        using var client = factory.CreateClient();

        factory.Services.GetRequiredService<IPermissionCatalog>().Permissions.Should().BeEmpty();
        warnings.Messages.Should().NotContain(message => message.StartsWith("No permission is granted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReactionThatIsNoDeclaredName_IsRefused() {
        using var client = _factory.CreateClient();

        var refused = await client.PostAsync("/comments/reactions",
            Json($$"""{"commentId":"{{Guid.CreateVersion7()}}","reaction":"Shrug"}"""), Ct);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private const string WelcomePage =
        """
        {
          "slug": "welcome",
          "title": "Welcome",
          "body": {
            "blocks": [
              { "type": "heading", "level": 1, "text": "Welcome" },
              { "type": "paragraph", "runs": [
                { "text": "Read ", "style": "None" },
                { "text": "the guide", "style": "Bold, Italic", "link": "https://example.org/guide" }
              ] },
              { "type": "quotation", "runs": [ { "text": "Describe it once.", "style": "Code" } ], "source": "ADR-0180" }
            ]
          }
        }
        """;

    private static StringContent Json(string json) {
        return new StringContent(json, System.Text.Encoding.UTF8, "application/json");
    }

    private sealed class WarningCollector : ILoggerProvider, ILogger {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) {
            return this;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return logLevel >= LogLevel.Warning;
        }

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            if (IsEnabled(logLevel))
                Messages.Enqueue(formatter(state, exception));
        }

        public void Dispose() { }
    }
}
