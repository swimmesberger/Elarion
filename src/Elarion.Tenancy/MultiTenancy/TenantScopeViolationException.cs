namespace Elarion.Abstractions.MultiTenancy;

/// <summary>
/// Thrown when a scope that worked in the store of one tenant is asked to work in another one's.
/// </summary>
/// <remarks>
/// This is a programming error, and no <c>AppError</c>: no caller should handle it. Work in several tenants has a scope for each
/// (<c>ITenantLoop</c>).
/// </remarks>
public sealed class TenantScopeViolationException : InvalidOperationException {
    /// <summary>Creates the exception with a description of the violation.</summary>
    /// <param name="message">What was attempted, and in which scope.</param>
    public TenantScopeViolationException(string message) : base(message) {
    }

    /// <summary>Creates the exception with a description of the violation and an underlying cause.</summary>
    /// <param name="message">What was attempted, and in which scope.</param>
    /// <param name="innerException">The underlying cause.</param>
    public TenantScopeViolationException(string message, Exception innerException) : base(message, innerException) {
    }
}
