using Elarion.Abstractions;

namespace Elarion.Retries;

/// <summary>
/// Which errors of work that runs later are tried again, compiled into each package that runs some: the queue, the jobs
/// and the steps of the workflows agree on it.
/// </summary>
internal static class RetryableError {
    /// <summary>Whether trying again can help: an internal error, a call that came too often, or a conflict of concurrent work.</summary>
    public static bool Is(AppError error) {
        ArgumentNullException.ThrowIfNull(error);
        return error.Kind is ErrorKind.Internal or ErrorKind.RateLimited
               || (error.Kind == ErrorKind.Conflict && error.Code.StartsWith("concurrency.", StringComparison.Ordinal));
    }
}
