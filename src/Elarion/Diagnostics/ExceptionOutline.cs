using System.Data.Common;
using System.Net.Sockets;
using System.Text;

namespace Elarion.Diagnostics;

/// <summary>
/// What an exception says about a failure without any of its text: the types of the exception and its inner
/// exceptions, the error codes a provider attaches, and on request the stack traces (ADR-0133).
/// </summary>
/// <remarks>
/// <para>
/// An exception's <see cref="Exception.Message"/> may quote the data the failing operation handled: a database
/// provider puts the conflicting key or the offending value into it, a parser the text it could not read. A log
/// line that must not hold such content takes the outline instead of the exception:
/// <c>logger.LogWarning("… failed: {Failure}", exception.Outline())</c> — and passes no exception object to the
/// logger, whose providers would write its message.
/// </para>
/// <para>
/// The outline holds type names, <see cref="DbException.SqlState"/>, <see cref="SocketException.SocketErrorCode"/>,
/// <see cref="HttpRequestException.StatusCode"/> and, with <see cref="ExceptionOutlineExtensions.Outline"/>'s
/// <c>stackTrace</c>, method names and source locations. It never reads <see cref="Exception.Message"/>,
/// <see cref="Exception.Data"/> or <see cref="object.ToString"/> of an exception. The text is built when the log
/// line is formatted, so a disabled level costs one small allocation.
/// </para>
/// </remarks>
public readonly struct ExceptionOutline {
    // An exception chain deeper than this is cut: the outline goes into one log line.
    private const int MaxDepth = 8;

    private readonly Exception? _exception;
    private readonly bool _stackTrace;

    internal ExceptionOutline(Exception exception, bool stackTrace) {
        _exception = exception;
        _stackTrace = stackTrace;
    }

    /// <summary>
    /// The outline as text: the exception types from the outermost to the innermost, joined by <c>" &lt;- "</c>, each
    /// followed by its error code where it has one
    /// (<c>Microsoft.EntityFrameworkCore.DbUpdateException &lt;- Npgsql.PostgresException [SqlState 23505]</c>), then
    /// the stack traces when they were asked for.
    /// </summary>
    public override string ToString() {
        if (_exception is null) return "";

        var text = new StringBuilder();
        var depth = 0;
        for (var current = _exception; current is not null; current = current.InnerException) {
            if (depth == MaxDepth) {
                text.Append(" <- …");
                break;
            }

            if (depth++ > 0) text.Append(" <- ");
            text.Append(current.GetType().FullName);
            AppendCode(text, current);
            if (current is AggregateException { InnerExceptions.Count: > 1 } aggregate)
                text.Append(" (first of ").Append(aggregate.InnerExceptions.Count).Append(')');
        }

        if (!_stackTrace) return text.ToString();

        depth = 0;
        for (var current = _exception; current is not null && depth < MaxDepth; current = current.InnerException, depth++) {
            if (current.StackTrace is not { Length: > 0 } frames) continue;

            text.AppendLine().Append("--- ").Append(current.GetType().FullName).AppendLine(" ---").Append(frames);
        }

        return text.ToString();
    }

    private static void AppendCode(StringBuilder text, Exception exception) {
        switch (exception) {
            case DbException { SqlState: { Length: > 0 } sqlState }:
                text.Append(" [SqlState ").Append(sqlState).Append(']');
                break;
            case SocketException socket:
                text.Append(" [").Append(socket.SocketErrorCode).Append(']');
                break;
            case HttpRequestException { StatusCode: { } status }:
                text.Append(" [").Append((int)status).Append(']');
                break;
        }
    }
}

/// <summary>Takes the <see cref="ExceptionOutline"/> of an exception.</summary>
public static class ExceptionOutlineExtensions {
    /// <summary>
    /// Returns what <paramref name="exception"/> says about a failure without its message — for a log line that must
    /// not hold content the failing operation handled.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <param name="stackTrace">Whether the text ends with the stack trace of every exception in the chain. Stack
    /// traces name methods and source locations, no data; leave them out of a line that is read as one line.</param>
    /// <example>
    /// <code>
    /// catch (Exception exception) when (exception is not OperationCanceledException) {
    ///     // Not logger.LogWarning(exception, …): the message of a database exception may quote the row.
    ///     logger.LogWarning("Mailbox {MailboxId}: the read state was not recorded: {Failure}",
    ///         mailboxId, exception.Outline());
    /// }
    /// </code>
    /// </example>
    public static ExceptionOutline Outline(this Exception exception, bool stackTrace = false) {
        ArgumentNullException.ThrowIfNull(exception);
        return new ExceptionOutline(exception, stackTrace);
    }
}
