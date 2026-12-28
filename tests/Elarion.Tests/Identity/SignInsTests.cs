using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Identity;
using Elarion.Pipeline;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary><see cref="ISignIns"/> takes effect with the commit and not after a failure (spec 0141, FR-018).</summary>
public sealed class SignInsTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0141_FR018_InAHandler_ItGoesOutAfterTheCommit_AndNotAfterAFailure(bool succeeds) {
        var open = new RecordingSignIns();
        var work = new AfterCommitWork();
        var unitOfWork = new TestUnitOfWork();
        var handler = new AfterCommitDecorator<Close, Result<string>>(
            new TransactionDecorator<Close, Result<string>>(
                new CloseHandler(new SignIns(open, work, unitOfWork), open, succeeds), unitOfWork, [], []),
            work, new HandlerMetadata(typeof(CloseHandler), typeof(Close), typeof(Result<string>)));
        open.Asking = () => unitOfWork.Commits.Should().Be(1, "the checks read what is committed");

        (await handler.HandleAsync(new Close("me"), Ct)).IsSuccess.Should().Be(succeeds);

        open.Asked.Should().Equal(succeeds ? ["me"] : []);
    }

    [Fact]
    public async Task Spec0141_FR018_WithoutAUnitOfWork_ItGoesOutAtOnce() {
        var open = new RecordingSignIns();

        await new SignIns(open).ChangedAsync("one", Ct);
        await new SignIns(open, new AfterCommitWork(), new TestUnitOfWork()).ChangedAsync("two", Ct);

        open.Asked.Should().Equal("one", "two");
    }

    [Fact]
    public async Task Spec0141_FR018_InAUnitOfWorkThatNoHandlerOwns_ItIsRefused_AndGoesOutAfterItsCommit() {
        var open = new RecordingSignIns();
        var unitOfWork = new TestUnitOfWork();
        var signIns = new SignIns(open, new AfterCommitWork(), unitOfWork);
        var transaction = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);

        var early = async () => await signIns.ChangedAsync("me", Ct);
        await early.Should().ThrowAsync<InvalidOperationException>().WithMessage("*after its CommitAsync*");
        await transaction.CommitAsync(Ct);
        await signIns.ChangedAsync("me", Ct);

        open.Asked.Should().Equal("me");
    }

    private sealed record Close(string UserId) : ICommand;

    private sealed class CloseHandler(ISignIns signIns, RecordingSignIns open, bool succeeds)
        : IHandler<Close, Result<string>> {
        public async ValueTask<Result<string>> HandleAsync(Close request, CancellationToken ct) {
            await signIns.ChangedAsync(request.UserId, ct);
            open.Asked.Should().BeEmpty("nothing is committed yet");
            return succeeds ? "closed" : AppError.BusinessRule("It owes something.");
        }
    }

    private sealed class RecordingSignIns : IOpenSignIns {
        public List<string> Asked { get; } = [];

        public Action? Asking { get; set; }

        public ValueTask<IOpenSignIn?> OpenAsync(ClaimsPrincipal principal, string what,
            CancellationToken cancellationToken = default) {
            throw new NotSupportedException();
        }

        public void AskAgain(string userId) {
            Asking?.Invoke();
            Asked.Add(userId);
        }
    }

    private sealed class TestUnitOfWork : IUnitOfWork, IUnitOfWorkScope {
        public int Commits { get; private set; }

        public bool IsOpen { get; private set; }

        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            IsOpen = true;
            return ValueTask.FromResult<IUnitOfWorkScope>(this);
        }

        public ValueTask CommitAsync(CancellationToken ct) {
            Commits++;
            IsOpen = false;
            return default;
        }

        public ValueTask RollbackAsync(CancellationToken ct) {
            IsOpen = false;
            return default;
        }

        public ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
            return default;
        }

        public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
            return default;
        }

        public ValueTask DisposeAsync() {
            IsOpen = false;
            return default;
        }
    }
}
