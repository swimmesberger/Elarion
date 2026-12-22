using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests;

/// <summary>
/// A plain <see cref="ICommand"/>, whose handler answers <see cref="Result"/>, is sent without type arguments through
/// <see cref="IHandlerSender"/> and <see cref="IOperationSender"/>, and a request that declares its response keeps the
/// overload that answers its value. The types on the left of each send are the assertion: a send that bound to another
/// overload does not compile.
/// </summary>
public sealed class PlainCommandSendTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APlainCommand_IsSentWithoutTypeArguments_AndAnswersItsHandlersResult(bool asACaller) {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();

        Result archived = await SendAsync(scope.ServiceProvider, new Archive("open"), asACaller);
        Result refused = await SendAsync(scope.ServiceProvider, new Archive("locked"), asACaller);

        archived.IsSuccess.Should().BeTrue();
        refused.IsSuccess.Should().BeFalse();
        refused.Error.Message.Should().Be("The record is locked.");
    }

    [Fact]
    public async Task APlainCommand_ThatCompletesLater_AnswersItsHandlersResult() {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();

        Result archived = await scope.ServiceProvider.GetRequiredService<IHandlerSender>().SendAsync(new Archive("slow"), Ct);

        archived.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task ACommandOrQueryThatDeclaresItsResponse_KeepsTheOverloadThatAnswersItsValue() {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();
        var handlers = scope.ServiceProvider.GetRequiredService<IHandlerSender>();
        var operations = scope.ServiceProvider.GetRequiredService<IOperationSender>();

        Result<int> command = await handlers.SendAsync(new Count("a"), Ct);
        Result<int> commandAsACaller = await operations.SendAsync(new Count("ab"), Ct);
        Result<string> query = await handlers.SendAsync(new Read("abc"), Ct);
        Result<string> queryAsACaller = await operations.SendAsync(new Read("abcd"), Ct);

        command.Value.Should().Be(1);
        commandAsACaller.Value.Should().Be(2);
        query.Value.Should().Be("abc");
        queryAsACaller.Value.Should().Be("abcd");
    }

    [Fact]
    public async Task APlainCommand_WithBothTypeArguments_IsStillTheRequestOfUnit() {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();

        Result<Unit> archived = await scope.ServiceProvider.GetRequiredService<IHandlerSender>()
            .SendAsync<Archive, Unit>(new Archive("open"), Ct);

        archived.IsSuccess.Should().BeTrue();
    }

    // The command does not say that its handler answers a value, so the send compiles and finds no handler of Unit.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APlainCommandWhoseHandlerAnswersAValue_Throws_NamingTheCommandAndTheWayOut(bool asACaller) {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();

        var send = async () => await SendAsync(scope.ServiceProvider, new Rename("b"), asACaller);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(typeof(Rename).FullName!).And.Contain("ICommand<TSelf, TResponse>").And.Contain("both type arguments");
    }

    [Fact]
    public async Task ARequestWithoutAHandler_Throws_WithoutTheHintForPlainCommands() {
        await using var provider = Build();
        await using var scope = provider.CreateAsyncScope();

        var send = async () => await scope.ServiceProvider.GetRequiredService<IHandlerSender>()
            .SendAsync<Rename, int>(new Rename("b"), Ct);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(typeof(Rename).FullName!).And.Contain("Int32").And.NotContain("ICommand<TSelf, TResponse>");
    }

    private static ValueTask<Result> SendAsync<TCommand>(IServiceProvider services, TCommand command, bool asACaller)
        where TCommand : notnull, ICommand {
        return asACaller
            ? services.GetRequiredService<IOperationSender>().SendAsync(command, Ct)
            : services.GetRequiredService<IHandlerSender>().SendAsync(command, Ct);
    }

    private static ServiceProvider Build() {
        return new ServiceCollection()
            .AddElarionHandlerSender()
            .AddElarionOperationSender()
            .AddScoped<IHandler<Archive, Result<Unit>>, ArchiveHandler>()
            .AddScoped<IOperation<Archive, Result<Unit>>, ArchiveWayIn>()
            .AddScoped<IHandler<Count, Result<int>>, CountHandler>()
            .AddScoped<IOperation<Count, Result<int>>, CountHandler>()
            .AddScoped<IHandler<Read, Result<string>>, ReadHandler>()
            .AddScoped<IOperation<Read, Result<string>>, ReadHandler>()
            .AddScoped<IHandler<Rename, Result<string>>, RenameHandler>()
            .AddScoped<IOperation<Rename, Result<string>>, RenameHandler>()
            .BuildServiceProvider();
    }

    private sealed record Archive(string State) : ICommand;

    private sealed class ArchiveHandler : IHandler<Archive> {
        public async ValueTask<Result> HandleAsync(Archive request, CancellationToken ct) {
            if (request.State == "slow") await Task.Yield();
            return request.State == "locked" ? AppError.Conflict("The record is locked.") : Result.Success();
        }
    }

    private sealed class ArchiveWayIn : IOperation<Archive, Result<Unit>> {
        public async ValueTask<Result<Unit>> HandleAsync(Archive request, CancellationToken ct) {
            return await new ArchiveHandler().HandleAsync(request, ct);
        }
    }

    private sealed record Count(string Text) : ICommand<Count, int>;

    private sealed class CountHandler : IHandler<Count, Result<int>>, IOperation<Count, Result<int>> {
        public ValueTask<Result<int>> HandleAsync(Count request, CancellationToken ct) {
            return ValueTask.FromResult<Result<int>>(request.Text.Length);
        }
    }

    private sealed record Read(string Text) : IQuery<Read, string>;

    private sealed class ReadHandler : IHandler<Read, Result<string>>, IOperation<Read, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(Read request, CancellationToken ct) {
            return ValueTask.FromResult<Result<string>>(request.Text);
        }
    }

    private sealed record Rename(string Name) : ICommand;

    private sealed class RenameHandler : IHandler<Rename, Result<string>>, IOperation<Rename, Result<string>> {
        public ValueTask<Result<string>> HandleAsync(Rename request, CancellationToken ct) {
            return ValueTask.FromResult<Result<string>>(request.Name);
        }
    }
}
