namespace Elarion.Abstractions;

/// <summary>
/// Names the rate limit policy of an operation (ADR-0286): how often one caller may call it. The host says what the
/// policy allows; every transport asks it before it reads the arguments of a call, and all of them share one count.
/// </summary>
/// <remarks>
/// <para>
/// The host registers the policy with <c>AddElarionRateLimit</c> of the package <c>Elarion.RateLimiting</c>, and does not
/// start when an operation it composes names one it did not register. Operations that name the same policy count together.
/// </para>
/// <para>
/// A call over the limit answers <see cref="ErrorCodes.RateLimited"/> with the time to wait
/// (<see cref="RateLimitedData"/>), which is in the operation's error contract without declaring it. It is asked before
/// authorization and validation, so a call they refuse counts too. A call the application makes itself, through
/// <see cref="IHandler{TRequest, TResponse}"/> or <see cref="IHandlerSender"/>, does not count.
/// </para>
/// <para>
/// A limit by a value of the request, such as a mail address, is the handler's: it counts itself and answers
/// <see cref="AppError.RateLimited"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Operation("devices.pair")]
/// [AllowAnonymous]
/// [RateLimit("pairing")]
/// public sealed class PairDevice : IHandler&lt;PairDevice.Command, Result&lt;PairDevice.Response&gt;&gt; { … }
///
/// // The host:
/// builder.Services.AddElarionRateLimit("pairing", permits: 10, window: TimeSpan.FromMinutes(1));
/// </code>
/// </example>
/// <param name="policy">The policy's name. An empty one is a build error (<c>ELRATE001</c>).</param>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class RateLimitAttribute(string policy) : Attribute {
    /// <summary>The policy's name.</summary>
    public string Policy { get; } = policy;
}
