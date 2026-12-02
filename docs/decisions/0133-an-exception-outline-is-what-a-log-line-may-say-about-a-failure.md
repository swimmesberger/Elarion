---
type: Architecture Decision Record
title: "ADR-0133: An exception outline is what a log line may say about a failure that handled personal data"
description: "exception.Outline() gives the exception types, provider error codes and optionally the stack traces, never a message; it is logged as a value and no exception object is passed to the logger."
status: stable
---
# ADR-0133: An exception outline is what a log line may say about a failure that handled personal data

- Status: Accepted (implemented 2026-12-02)
- Date: 2026-12-02
- Related: [ADR-0059](0059-merged-handler-observability-decorator.md) (what the handler
  span says about a failure)

## Context

An exception's message is written by whoever threw it, and often quotes what the operation handled. A database
provider puts the conflicting key into a unique violation, a parser the text it could not read, an HTTP client the
URL. Code that works on personal data (mail, contacts, imported files) and catches such an exception to go on must
not write that message to the log.

The hand-written answer is to log the type only:
`logger.LogWarning("…: {ExceptionType}", …, exception.GetType().FullName)`. An application repeats it at every such
catch, and it loses more than it needs to: the inner exception that names the real cause, the SQLSTATE that tells a
unique violation from a deadlock, and the stack trace. None of these holds data.

Elarion's own spans follow the same line where it matters (`exception.type` on a span, "never raw exception text" in
the connection metrics), but there was no helper an application could call.

## Decision

1. **`exception.Outline()`** (`Elarion.Diagnostics`, core `Elarion` package) returns an `ExceptionOutline`, a small
   value whose `ToString()` is one line: the full type names from the outermost to the innermost exception, joined by
   `" <- "`, each followed by the error code its provider attaches: `DbException.SqlState`,
   `SocketException.SocketErrorCode`, `HttpRequestException.StatusCode`. An `AggregateException` is followed through
   its first inner exception and says how many it holds. A chain is cut after eight exceptions.
2. **`exception.Outline(stackTrace: true)`** appends the stack trace of every exception in the chain. A stack trace
   names methods and source locations.
3. **The outline never reads `Message`, `Data` or `ToString()` of an exception.** What it reads is a closed list of
   members that hold codes and names.
4. **It is logged as a value, and no exception object is passed to the logger**:
   `logger.LogWarning("… failed: {Failure}", id, exception.Outline())`. The text is built when the line is
   formatted, so a disabled level costs no string.
5. The convention is for failures of operations that handle personal data or content. Everywhere else
   `logger.LogError(exception, …)` stays the right call.

## Consequences

- One call replaces the type-only line and says more: the cause, the code, optionally where it was thrown.
- The codes come from base classes of the BCL, so core `Elarion` takes no provider dependency. A provider-specific
  detail that is safe (a constraint name) is not in the outline; the application adds it as its own log property.
- A structured sink records the outline as its text, not as an exception: exception-based alerting and grouping do
  not see these failures. That is the price of not handing the sink the message.
- Elarion's own log lines are unchanged by this decision.

## Rejected alternatives

- **A wrapper exception whose message is withheld**, passed as the logger's exception argument. Sinks would group and
  alert on it, but they read `Message`, `ToString()` and inner exceptions through members a wrapper can only
  partly override, the reported type would be the wrapper's, and one sink that walks `InnerException` writes the
  message after all.
- **Redaction by `Microsoft.Extensions.Compliance`** (data classification and redactors on log properties). It
  redacts values the application classifies; an exception message is free text from a third party and cannot be
  classified piecewise. It also adds a dependency to core for one call.
- **Scrubbing the message** (masking quoted values with a pattern). Every provider phrases its messages differently
  and changes them between versions; a pattern that misses once leaks.
- **An `ILogger` extension per level** (`LogWarningWithoutMessage`). It multiplies the logging surface and bypasses
  `LoggerMessage` source generation; a value composes with every logging call there is.
