using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Spec 0086, FR-017 and FR-018, as spec 0088, FR-015, keeps them: a handler that is no operation runs wherever the
/// application sends it, so an operation that admitted its caller sends it and it runs. That holds for an
/// <c>[AllowAnonymous]</c> operation, for an operation whose host's authorizer checks nothing of the caller, and for every
/// step of a stream operation. The pipelines are the ones the generator emits: the handler without an authorization
/// stage, and the operation's way in.
/// </summary>
public sealed class HandlerSentByAnOperationTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed record WritePage;

    public sealed record Publish;

    public sealed record Tail;

    /// <summary>A handler that is no operation: the application sends it, no caller reaches it.</summary>
    public sealed class WritePageHandler : IHandler<WritePage, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(WritePage request, CancellationToken ct) {
            return ValueTask.FromResult(Result<string>.Success("written"));
        }
    }

    /// <summary>An operation that sends the handler in process and answers what it got.</summary>
    public sealed class PublishHandler(IHandler<WritePage, Result<string>> writePage) : IHandler<Publish, Result<string>> {
        public async ValueTask<Result<string>> HandleAsync(Publish request, CancellationToken ct) {
            var written = await writePage.HandleAsync(new WritePage(), ct);
            return written.IsSuccess ? written.Value : written.Error!.Kind.ToString();
        }
    }

    /// <summary>A stream operation of three items that sends the handler while it produces its last.</summary>
    public sealed class TailHandler(IHandler<WritePage, Result<string>> writePage) : IStreamHandler<Tail, string> {
        public ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(Tail request, CancellationToken ct) {
            return ValueTask.FromResult(Result<IAsyncEnumerable<string>>.Success(Items(ct)));
        }

        private async IAsyncEnumerable<string> Items([EnumeratorCancellation] CancellationToken ct) {
            yield return "first";
            await Task.Yield();
            yield return "second";
            await Task.Yield();
            var written = await writePage.HandleAsync(new WritePage(), ct);
            yield return written.IsSuccess ? written.Value : written.Error!.Kind.ToString();
        }
    }

    [Fact]
    public async Task Spec0088_FR015_TheHandler_ResolvedByItsTypeOutsideAnyOperation_Runs() {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();

        var ran = await scope.ServiceProvider.GetRequiredService<IHandler<WritePage, Result<string>>>()
            .HandleAsync(new WritePage(), Ct);

        ran.Value.Should().Be("written", "resolving the handler is the application's call");
        scope.ServiceProvider.GetService<IOperation<WritePage, Result<string>>>().Should()
            .BeNull("a handler that is no operation has no way in");
    }

    [Fact]
    public async Task Spec0086_FR018_AnAnonymousOperation_ReachedThroughItsWayIn_SendsTheHandler_WhichRuns() {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        // The way in of an [AllowAnonymous] operation has no authorization stage.
        var operation = new Operation<Publish, Result<string>>(
            new PublishHandler(scope.ServiceProvider.GetRequiredService<IHandler<WritePage, Result<string>>>()));

        var answer = await operation.HandleAsync(new Publish(), Ct);

        answer.Value.Should().Be("written");
    }

    [Fact]
    public async Task Spec0086_FR018_AnOperation_WhoseAuthorizerChecksNothing_SendsTheHandler_WhichRuns() {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        var operation = new AuthorizationDecorator<Publish, Result<string>>(
            new PublishHandler(scope.ServiceProvider.GetRequiredService<IHandler<WritePage, Result<string>>>()),
            new HandlerMetadata(typeof(PublishHandler), typeof(Publish), typeof(Result<string>)),
            new AdmitsEveryone(),
            "pages.publish");

        var answer = await operation.HandleAsync(new Publish(), Ct);

        answer.Value.Should().Be("written");
    }

    [Fact]
    public async Task Spec0086_FR018_AStreamOperation_SendsTheHandlerForItsLastItem_WhichRuns() {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        var operation = new StreamAuthorizationDecorator<Tail, string>(
            new TailHandler(scope.ServiceProvider.GetRequiredService<IHandler<WritePage, Result<string>>>()),
            new StreamHandlerMetadata(typeof(TailHandler), typeof(Tail), typeof(string)),
            new AdmitsEveryone(),
            "pages.tail");

        var started = await operation.HandleAsync(new Tail(), Ct);
        var items = new List<string>();
        await foreach (var item in started.Value!.WithCancellation(Ct))
            items.Add(item);

        items.Should().Equal("first", "second", "written");
    }

    [Fact]
    public async Task Spec0088_AnAnonymousStreamOperation_ReachedThroughItsWayIn_SendsTheHandlerAtAStep() {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        var operation = new StreamOperation<Tail, string>(
            new TailHandler(scope.ServiceProvider.GetRequiredService<IHandler<WritePage, Result<string>>>()));

        var started = await operation.HandleAsync(new Tail(), Ct);
        var items = new List<string>();
        await foreach (var item in started.Value!.WithCancellation(Ct))
            items.Add(item);

        items.Should().Equal("first", "second", "written");
    }

    // The handler's generated pipeline: no authorization stage, since it has no resource rule, and no way in.
    private static ServiceProvider Services() {
        var services = new ServiceCollection();
        services.AddScoped<IHandler<WritePage, Result<string>>>(static _ => new WritePageHandler());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>A host's authorizer that admits every caller.</summary>
    private sealed class AdmitsEveryone : IAuthorizer {
        public ValueTask<AppError?> AuthorizeAsync(
            AuthorizationRequirements requirements, object? resource, CancellationToken ct) {
            return ValueTask.FromResult<AppError?>(null);
        }

        public ValueTask<AppError?> AuthorizeGateAsync(AuthorizationRequirements requirements, CancellationToken ct) {
            return ValueTask.FromResult<AppError?>(null);
        }
    }
}
