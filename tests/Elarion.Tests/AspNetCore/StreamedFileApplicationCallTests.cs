using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.AspNetCore;
using Elarion.Pipeline;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// Spec 0086, FR-041: the content of a streamed file is written after the handler returned, outside the application call
/// the operation ran in, and a deferred file is opened there too. Created inside an application call, the writer and the
/// open run inside one, as after-commit work does; created outside one, they run as they were created. So a handler that
/// is no operation, which the writer sends, runs when the response is written.
/// </summary>
public sealed class StreamedFileApplicationCallTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed record WritePage;

    /// <summary>A handler that is no operation: its guard refuses it outside an application call.</summary>
    private sealed class WritePageHandler : IHandler<WritePage, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(WritePage request, CancellationToken ct) {
            return ValueTask.FromResult(Result<string>.Success("page"));
        }
    }

    private static IHandler<WritePage, Result<string>> GuardedWritePage() {
        return new ApplicationCallGuardDecorator<WritePage, Result<string>>(
            new WritePageHandler(),
            new HandlerMetadata(typeof(WritePageHandler), typeof(WritePage), typeof(Result<string>)));
    }

    [Fact]
    public async Task Spec0086_FR041_AWriterCreatedInsideAnApplicationCall_SendsAHandlerThatIsNoOperation_WhenTheResponseIsWritten() {
        var writePage = GuardedWritePage();
        ElarionStreamedFile file;
        using (ApplicationCall.Begin())
            file = ElarionStreamedFile.FromWriter(async (body, ct) => {
                var page = await writePage.HandleAsync(new WritePage(), ct);
                await body.WriteAsync(System.Text.Encoding.UTF8.GetBytes(page.IsSuccess ? page.Value : "refused"), ct);
            }, "text/plain") with { FileName = "page.txt" };

        var context = HttpContext();
        await ElarionHttpResults.ToStreamedFileResult(file).ExecuteAsync(context);

        Body(context).Should().Be("page");
        ApplicationCall.IsActive.Should().BeFalse("the writer's application call ends with the writer");
    }

    [Fact]
    public async Task Spec0086_FR041_ADeferredFileCreatedInsideAnApplicationCall_OpensAndWritesAsTheApplication() {
        var seen = new List<bool>();
        ElarionStreamedFile file;
        using (ApplicationCall.Begin())
            file = ElarionStreamedFile.Deferred(async ct => {
                await Task.Yield();
                seen.Add(ApplicationCall.IsActive);
                return ElarionStreamedFile.FromWriter((_, _) => {
                    seen.Add(ApplicationCall.IsActive);
                    return Task.CompletedTask;
                }, "text/plain");
            });

        await ElarionHttpResults.ToStreamedFileResult(file).ExecuteAsync(HttpContext());

        seen.Should().Equal(true, true);
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData("bytes=1-2", 2)]
    public async Task Spec0086_FR041_ARangedFileCreatedInsideAnApplicationCall_OpensItsPartAsTheApplication(
        string? requested, int length) {
        var seen = new List<bool>();
        ElarionStreamedFile file;
        using (ApplicationCall.Begin())
            file = ElarionStreamedFile.FromRanges(async (range, _) => {
                await Task.Yield();
                seen.Add(ApplicationCall.IsActive);
                return ElarionStreamedFile.FromStream(new MemoryStream(new byte[range.Length]), "text/plain");
            }, "text/plain", 4) with { EntityTag = "v1" };

        var context = HttpContext();
        context.Request.Method = "GET";
        context.Request.Headers.Range = requested;
        await ElarionHttpResults.ToStreamedFileResult(file).ExecuteAsync(context);

        seen.Should().Equal(true);
        context.Response.Body.Length.Should().Be(length);
    }

    [Fact]
    public async Task Spec0086_FR041_AWriterCreatedOutsideAnApplicationCall_RunsAsItWasCreated() {
        var writePage = GuardedWritePage();
        bool? sawApplicationCall = null;
        Result<string>? page = null;
        var file = ElarionStreamedFile.FromWriter(async (_, ct) => {
            sawApplicationCall = ApplicationCall.IsActive;
            page = await writePage.HandleAsync(new WritePage(), ct);
        }, "text/plain");

        await file.WriteToAsync(Stream.Null, Ct);

        sawApplicationCall.Should().BeFalse("code outside an application call, an outer-slot decorator, created it");
        page!.Value.Error!.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task Spec0086_FR041_ACopyOfTheFile_KeepsTheStandingOfTheCodeThatCreatedIt() {
        bool? sawApplicationCall = null;
        ElarionStreamedFile file;
        using (ApplicationCall.Begin())
            file = ElarionStreamedFile.FromWriter((_, _) => {
                sawApplicationCall = ApplicationCall.IsActive;
                return Task.CompletedTask;
            }, "text/plain");

        await (file with { FileName = "copy.txt" }).WriteToAsync(Stream.Null, Ct);

        sawApplicationCall.Should().BeTrue();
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
