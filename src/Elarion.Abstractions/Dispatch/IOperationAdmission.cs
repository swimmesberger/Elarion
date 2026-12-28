namespace Elarion.Abstractions.Dispatch;

/// <summary>
/// What a transport asks once it knows the operation and the caller, before it reads the arguments (ADR-0286): whether
/// the call is let in at all. Scoped: ask the scope the operation runs in.
/// </summary>
/// <remarks>
/// A transport calls <see cref="OperationRoute.AdmitAsync"/>, which costs nothing for an operation without a rate limit.
/// One that does not ask leaves no hole: the operation's way in asks then, after the arguments were read. A call counts
/// once either way, because the scope remembers that it was asked.
/// </remarks>
public interface IOperationAdmission {
    /// <summary>Asks the rate limit policy of an operation.</summary>
    /// <param name="requestType">The operation's request type.</param>
    /// <param name="policy">The policy the operation names.</param>
    /// <param name="operation">The operation's name.</param>
    /// <param name="caller">
    /// The address the call came from, for a transport whose scope was not seeded with it; <see langword="null"/> keeps
    /// the scope's.
    /// </param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns><see langword="null"/> when the call is let in, otherwise the error to answer.</returns>
    ValueTask<AppError?> AdmitAsync(
        Type requestType, string policy, string operation, CallerAddress? caller, CancellationToken ct);

    /// <summary>
    /// Counts a call under a former name of an operation (<see cref="OperationAttribute.Aliases"/>), so a developer sees
    /// when nobody uses it any more.
    /// </summary>
    /// <param name="operation">The operation's present name.</param>
    /// <param name="formerName">The former name as it is declared.</param>
    void RecordFormerName(string operation, string formerName);
}
