namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// Maps an exception that ends a framework-owned unit of work — thrown by the handler (a <c>SaveChanges</c> that hit a
/// unique index) or by the commit itself (a <c>DEFERRABLE INITIALLY DEFERRED</c> constraint checked at
/// <c>COMMIT</c>) — to the <see cref="AppError"/> the caller should get instead of an unexpected error.
/// </summary>
/// <remarks>
/// <para>
/// <c>TransactionDecorator</c> asks every registered translator, in registration order, once the exception has ended
/// the unit of work; the first non-<see langword="null"/> answer becomes the command's failed result and the unit of
/// work rolls back. When none answers, or the command's response is not a <see cref="Result"/>/<see cref="Result{T}"/>,
/// the exception propagates as before. A commit failure never reaches an EF Core <c>SaveChangesInterceptor</c>, so this
/// is the one place a mapping covers both moments.
/// </para>
/// <para>
/// Translate only what the caller can act on (a duplicate, an overlap, a missing referenced row), and never put the
/// exception text in the message: it can name tables, columns and values.
/// </para>
/// <para>
/// A translator meant for some handlers only reads <see cref="UnitOfWorkFailureContext.Handler"/> — a marker attribute
/// on the handler, or its namespace — and returns <see langword="null"/> for the others, which keep the default answer.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class ConstraintTranslator : IUnitOfWorkFailureTranslator {
///     public AppError? Translate(UnitOfWorkFailureContext context) =&gt;
///         (context.Exception as PostgresException ?? context.Exception.InnerException as PostgresException) switch {
///             { SqlState: PostgresErrorCodes.ExclusionViolation, ConstraintName: "ex_periods_overlap" }
///                 =&gt; AppError.Conflict("The period overlaps another one.", "schedule.overlap"),
///             { SqlState: PostgresErrorCodes.UniqueViolation } =&gt; AppError.Conflict("The value is already taken."),
///             _ =&gt; null
///         };
/// }
///
/// services.AddSingleton&lt;IUnitOfWorkFailureTranslator, ConstraintTranslator&gt;();
///
/// // Only for handlers marked [SettlementCommand]; every other handler keeps the default answer.
/// public sealed class SettlementConflictTranslator : IUnitOfWorkFailureTranslator {
///     public AppError? Translate(UnitOfWorkFailureContext context) =&gt;
///         context.Handler.GetAttribute&lt;SettlementCommandAttribute&gt;() is not null
///         &amp;&amp; context.Exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure }
///             ? AppError.Conflict("The settlement changed concurrently; reload and try again.")
///             : null;
/// }
/// </code>
/// </example>
public interface IUnitOfWorkFailureTranslator {
    /// <summary>The error for the context's exception, or <see langword="null"/> to let it propagate.</summary>
    /// <param name="context">The exception, and the handler whose unit of work it ended.</param>
    AppError? Translate(UnitOfWorkFailureContext context);
}
