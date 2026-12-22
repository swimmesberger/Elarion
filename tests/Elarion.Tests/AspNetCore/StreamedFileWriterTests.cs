using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// Spec 0086, FR-041, as spec 0088, FR-015 and FR-018, keeps it: the content of a streamed file is written after the
/// handler returned, and a deferred file is opened then too. The file records no standing of the code that created it: a
/// handler that is no operation, which the writer or the open sends, runs when the response is written, as it runs
/// wherever the application sends it.
/// </summary>
public sealed class StreamedFileWriterTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed record WritePage;

    /// <summary>A handler that is no operation, as the generator wires it: without an authorization stage.</summary>
    private sealed class WritePageHandler : IHandler<WritePage, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(WritePage request, CancellationToken ct) {
            return ValueTask.FromResult(Result<string>.Success("page"));
        }
    }

    [Fact]
    public async Task Spec0088_FR018_AWriter_SendsAHandlerThatIsNoOperation_WhenTheResponseIsWritten() {
        IHandler<WritePage, Result<string>> writePage = new WritePageHandler();
        var file = ElarionStreamedFile.FromWriter(async (body, ct) => {
            var page = await writePage.HandleAsync(new WritePage(), ct);
            await body.WriteAsync(System.Text.Encoding.UTF8.GetBytes(page.IsSuccess ? page.Value : "refused"), ct);
        }, "text/plain") with { FileName = "page.txt" };

        var context = HttpContext();
        await ElarionHttpResults.ToStreamedFileResult(file).ExecuteAsync(context);

        Body(context).Should().Be("page");
    }

    [Fact]
    public async Task Spec0088_FR018_ADeferredFile_OpensAndWrites_WhenTheResponseIsWritten() {
        var seen = new List<string>();
        var file = ElarionStreamedFile.Deferred(async ct => {
            await Task.Yield();
            seen.Add("opened");
            return ElarionStreamedFile.FromWriter((_, _) => {
                seen.Add("written");
                return Task.CompletedTask;
            }, "text/plain");
        });

        await ElarionHttpResults.ToStreamedFileResult(file).ExecuteAsync(HttpContext());

        seen.Should().Equal("opened", "written");
    }

    [Fact]
    public async Task Spec0088_FR018_ACopyOfTheFile_WritesWithTheWriterOfTheOriginal() {
        var written = false;
        var file = ElarionStreamedFile.FromWriter((_, _) => {
            written = true;
            return Task.CompletedTask;
        }, "text/plain");

        await (file with { FileName = "copy.txt" }).WriteToAsync(Stream.Null, Ct);

        written.Should().BeTrue();
    }

    private static DefaultHttpContext HttpContext() {
        return new DefaultHttpContext {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
            Response = { Body = new MemoryStream() }
        };
    }

    private static string Body(HttpContext context) {
        var body = (MemoryStream)context.Response.Body;
        return System.Text.Encoding.UTF8.GetString(body.ToArray());
    }
}
