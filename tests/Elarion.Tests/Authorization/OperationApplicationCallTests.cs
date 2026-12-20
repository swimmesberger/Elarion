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
/// Spec 0086, FR-017 and FR-018: an operation that admitted its caller runs as an application call, so a handler that is
/// no operation, which it sends in process, runs. That holds for an <c>[AllowAnonymous]</c> operation, for an operation
/// whose host's authorizer checks nothing of the caller, and for every step of a stream operation. The pipelines are the
/// ones the generator emits: the guard on the handler, and the operation's authorization slot.
/// </summary>
public sealed class OperationApplicationCallTests {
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
    public async Task Spec0086_FR014_TheHandler_ReachedByItsTypeOutsideAnyOperation_IsRefused() {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();

        var refused = await scope.ServiceProvider.GetRequiredService<IHandler<WritePage, Result<string>>>()
            .HandleAsync(new WritePage(), Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task Spec0086_FR018_AnAnonymousOperation_RunsAsAnApplicationCall_AndTheHandlerItSendsRuns() {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        var operation = new ApplicationCallDecorator<Publish, Result<string>>(
            new PublishHandler(scope.ServiceProvider.GetRequiredService<IHandler<WritePage, Result<string>>>()));

        var answer = await operation.HandleAsync(new Publish(), Ct);

        answer.Value.Should().Be("written");
        ApplicationCall.IsActive.Should().BeFalse("the application call ends with the operation");
    }

    [Fact]
    public async Task Spec0086_FR018_AnOperation_WhoseAuthorizerChecksNothing_RunsAsAnApplicationCall() {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        var operation = new AuthorizationDecorator<Publish, Result<string>>(
            new PublishHandler(scope.ServiceProvider.GetRequiredService<IHandler<WritePage, Result<string>>>()),
            new HandlerMetadata(typeof(PublishHandler), typeof(Publish), typeof(Result<string>)),
            new AdmitsEveryone(),
            "pages.publish");

        var answer = await operation.HandleAsync(new Publish(), Ct);

        answer.Value.Should().Be("written");
        ApplicationCall.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0086_FR018_AStreamOperation_RunsEveryStepAsAnApplicationCall_AndSendsTheHandlerForItsLastItem() {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        var operation = new StreamAuthorizationDecorator<Tail, string>(
            new TailHandler(scope.ServiceProvider.GetRequiredService<IHandler<WritePage, Result<string>>>()),
            new StreamHandlerMetadata(typeof(TailHandler), typeof(Tail), typeof(string)),
            new AdmitsEveryone(),
            "pages.tail");

        var started = await operation.HandleAsync(new Tail(), Ct);
        var items = new List<string>();
        await foreach (var item in started.Value!.WithCancellation(Ct)) {
            items.Add(item);
            ApplicationCall.IsActive.Should().BeFalse("the enumerating code is not inside the operation between steps");
        }

        items.Should().Equal("first", "second", "written");
    }

    [Fact]
    public async Task Spec0086_FR018_AnAnonymousStreamOperation_RunsEveryStepAsAnApplicationCall() {
        await using var provider = Services();
        await using var scope = provider.CreateAsyncScope();
        var operation = new StreamApplicationCallDecorator<Tail, string>(
            new TailHandler(scope.ServiceProvider.GetRequiredService<IHandler<WritePage, Result<string>>>()));

        var started = await operation.HandleAsync(new Tail(), Ct);
        var items = new List<string>();
        await foreach (var item in started.Value!.WithCancellation(Ct))
            items.Add(item);

        items.Should().Equal("first", "second", "written");
    }

    // The handler's generated pipeline: its guard, which needs neither an authorizer nor a user.
    private static ServiceProvider Services() {
        var services = new ServiceCollection();
        services.AddScoped<IHandler<WritePage, Result<string>>>(static _ =>
            new ApplicationCallGuardDecorator<WritePage, Result<string>>(
                new WritePageHandler(),
                new HandlerMetadata(typeof(WritePageHandler), typeof(WritePage), typeof(Result<string>)),
                null,
                null));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>A host's authorizer that admits every caller and reads nothing of the application call.</summary>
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
