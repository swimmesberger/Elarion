namespace Elarion.Abstractions.Dispatch;

/// <summary>
/// The flag behind <c>Elarion.Pipeline.ApplicationCall</c>: whether the code that runs now runs on behalf of the
/// application rather than of a caller. It lives here, beside the dispatcher and the operation gates, because they leave
/// it for the call they serve, and because the actor cell, which references these contracts only, enters it. Its
/// public face is <c>ApplicationCall</c> in Elarion core.
/// </summary>
/// <remarks>
/// Setting the flag to the value it holds writes nothing and gives a scope whose disposal writes nothing: a request that
/// arrives on a transport is not inside an application call, so a transport that leaves one pays a read of the
/// <see cref="AsyncLocal{T}"/>, never a write.
/// </remarks>
internal static class ApplicationCallMark {
    private static readonly AsyncLocal<bool> Active = new();

    /// <summary>Whether the code that runs now runs on behalf of the application.</summary>
    internal static bool IsActive => Active.Value;

    /// <summary>Sets the flag until the returned scope is disposed.</summary>
    /// <param name="active">Whether the code runs on behalf of the application.</param>
    /// <returns>The scope; disposing it restores the previous value, when this call changed it.</returns>
    internal static Scope Set(bool active) {
        if (Active.Value == active) return default;

        Active.Value = active;
        return new Scope(true, !active);
    }

    /// <summary>Leaves the application call for the call of a caller that a transport serves.</summary>
    /// <returns>The scope; disposing it restores the application call, when there was one.</returns>
    internal static Scope Leave() {
        return Set(false);
    }

    /// <summary>The span of a change of the flag; dispose it to restore the previous value.</summary>
    internal readonly struct Scope(bool changed, bool previous) : IDisposable {
        /// <inheritdoc />
        public void Dispose() {
            if (changed) Active.Value = previous;
        }
    }
}
