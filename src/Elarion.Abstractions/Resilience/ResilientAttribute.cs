namespace Elarion.Abstractions.Resilience;

/// <summary>
/// Applies a named resilience policy to a generated handler or scheduled job invocation.
/// </summary>
/// <remarks>
/// On handlers and compile-time scheduled jobs, the policy executes inline around the current invocation.
/// Retry delays therefore keep the caller or scheduler run active until the pipeline succeeds, fails, or is cancelled.
/// A durable job names the same policy in <see cref="Jobs.JobAttribute.Retry"/> instead: its store waits between the
/// attempts, with no run held open.
/// </remarks>
/// <param name="policyName">The stable policy name.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class ResilientAttribute(string policyName) : Attribute {
    /// <summary>
    /// Stable policy name registered by a generated <see cref="ResiliencePolicyAttribute"/> type
    /// or manual resilience pipeline registration.
    /// </summary>
    public string PolicyName { get; } = policyName;
}
