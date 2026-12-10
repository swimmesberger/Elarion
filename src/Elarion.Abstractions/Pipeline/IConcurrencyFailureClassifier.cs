namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// Says whether an exception that ended a unit of work is a concurrency failure, and which one (ADR-0138).
/// </summary>
/// <remarks>
/// <para>
/// The framework knows the databases it supports, and an application registers nothing for them: core reads the
/// SQLSTATE of any <c>System.Data.Common.DbException</c> in the exception's chain (<c>40001</c>, <c>40P01</c>,
/// <c>55P03</c>), the EF Core unit of work recognises <c>DbUpdateConcurrencyException</c>, and the SQLite packages
/// recognise a busy or locked database. An application on another database registers one classifier for it, as a
/// singleton; every registered classifier is asked.
/// </para>
/// <para>
/// The database's code wins over the exception's type: the SQLSTATE classifier is asked first, and a classifier that
/// reads a type should leave an exception alone when its chain carries a database error it does not know. Walk
/// <see cref="Exception.InnerException"/>: a provider often arrives wrapped (EF Core wraps it in a
/// <c>DbUpdateException</c>, and an execution strategy in an <see cref="InvalidOperationException"/>).
/// </para>
/// <para>
/// A classifier is asked only once an exception is in flight, never on the path of a command that succeeds. It must
/// be synchronous, free of I/O and must not throw: the failed transaction may still hold its locks while it runs.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // SQL Server reports a deadlock victim as error 1205 and a lock timeout as 1222.
/// public sealed class SqlServerConcurrencyFailures : IConcurrencyFailureClassifier {
///     public ConcurrencyFailureKind? Classify(Exception exception) {
///         for (var current = exception; current is not null; current = current.InnerException)
///             if (current is SqlException sql)
///                 return sql.Number switch {
///                     1205 =&gt; ConcurrencyFailureKind.Deadlock,
///                     1222 =&gt; ConcurrencyFailureKind.LockNotAvailable,
///                     _ =&gt; null
///                 };
///
///         return null;
///     }
/// }
///
/// services.AddSingleton&lt;IConcurrencyFailureClassifier, SqlServerConcurrencyFailures&gt;();
/// </code>
/// </example>
public interface IConcurrencyFailureClassifier {
    /// <summary>The kind of concurrency failure <paramref name="exception"/> is, or <see langword="null"/> when it is none.</summary>
    /// <param name="exception">The exception the handler or the commit threw, as it arrived (often wrapping the provider's).</param>
    ConcurrencyFailureKind? Classify(Exception exception);
}
