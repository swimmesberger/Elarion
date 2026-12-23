using Elarion.Abstractions.Results;

namespace Elarion.Abstractions;

/// <summary>
/// What the overloads that take a plain <see cref="ICommand"/> share: the pipeline runs a command that answers nothing as
/// a request of <see cref="Unit"/>, and its caller gets the <see cref="Result"/> its handler answered.
/// </summary>
internal static class PlainCommand {
    // A call that completed at once, such as a replayed step, costs no state machine.
    public static ValueTask<Result> Answer(ValueTask<Result<Unit>> call) {
        return call.IsCompletedSuccessfully ? new ValueTask<Result>(Of(call.Result)) : Awaited(call);

        static async ValueTask<Result> Awaited(ValueTask<Result<Unit>> call) {
            return Of(await call.ConfigureAwait(false));
        }

        static Result Of(Result<Unit> result) {
            return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
        }
    }
}
