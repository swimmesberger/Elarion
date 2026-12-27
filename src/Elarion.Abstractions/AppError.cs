using System.Text.Json.Serialization;

namespace Elarion.Abstractions;

/// <summary>
/// Categorizes the kind of application error.
/// The transport layer is responsible for mapping these to protocol-specific codes. Written to JSON by its member name,
/// as the framework's own context writes it, so an error carried inside a module's answer agrees with the error a
/// transport answers.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ErrorKind>))]
public enum ErrorKind {
    /// <summary>Invalid input or constraint violation.</summary>
    Validation,

    /// <summary>The requested resource does not exist.</summary>
    NotFound,

    /// <summary>The operation conflicts with existing state (e.g., duplicate, concurrent modification).</summary>
    Conflict,

    /// <summary>The caller is not authorized to perform this operation.</summary>
    Forbidden,

    /// <summary>A domain business rule was violated.</summary>
    BusinessRule,

    /// <summary>An unexpected internal error occurred.</summary>
    Internal,

    /// <summary>The caller is not authenticated (no/invalid credentials). Maps to HTTP 401.</summary>
    Unauthorized,

    /// <summary>
    /// The request is valid but needs the caller's decision before it runs ("this looks like a duplicate — import it
    /// anyway?"). The caller answers through <see cref="IDecidingRequest.Decisions"/> and sends the request again.
    /// Maps to HTTP 409; see <see cref="AppError.DecisionRequired"/>.
    /// </summary>
    DecisionRequired,

    /// <summary>
    /// The caller called too often. Nothing is wrong with the request: the same one can succeed later. Maps to HTTP 429;
    /// see <see cref="AppError.RateLimited"/>.
    /// </summary>
    RateLimited
}

/// <summary>
/// Represents a structured application error: a semantic <see cref="Kind"/>, a stable machine-readable
/// <see cref="Code"/>, a human-readable <see cref="Message"/> and an optional typed <see cref="Data"/> payload.
/// Used as the failure type in <see cref="Result{T}"/> — transport-agnostic.
/// The API layer maps <see cref="Kind"/> to transport-specific status codes (for example JSON-RPC integer codes)
/// and carries <see cref="Code"/> and <see cref="Data"/> on every transport.
/// </summary>
/// <example>
/// <code>
/// return AppError.NotFound($"Client {id} not found");
/// return AppError.Conflict("The seat is taken.", code: "seat.taken", data: new SeatTaken(seatId));
/// </code>
/// </example>
public sealed record AppError {
    private readonly string? _code;

    /// <summary>The semantic category of this error; it drives the transport status mapping.</summary>
    public required ErrorKind Kind { get; init; }

    /// <summary>A human-readable description of the error. Prose, localizable and not a contract; branch on <see cref="Code"/>.</summary>
    public required string Message { get; init; }

    /// <summary>
    /// The stable machine-readable identifier of this failure (for example <c>"token.malformed"</c>); always
    /// present. An error created without a specific code carries its kind's default code
    /// (<see cref="ErrorCodes.ForKind"/>, for example <c>"not_found"</c>). A code is a public contract — see
    /// <see cref="ErrorCodes"/> for the format. A handler declares its own codes as the cases of its result
    /// (<see cref="DeclaredErrorAttribute"/>), and the codes it forwards from a service with
    /// <see cref="ProducesErrorAttribute"/>.
    /// </summary>
    public string Code {
        get => _code ?? ErrorCodes.ForKind(Kind);
        // A null or empty value means "unset" (the kind's default code): a deserializer hands a missing member to a
        // required initializer as empty. Factories validate an explicit code themselves.
        init => _code = string.IsNullOrEmpty(value) ? null : ErrorCodes.ThrowIfInvalid(value);
    }

    /// <summary>
    /// Optional typed payload providing structured context for this <see cref="Code"/>; carried on every
    /// transport as the error's <c>data</c>.
    /// </summary>
    /// <remarks>
    /// The payload is serialized by its runtime type, so its JSON metadata must be in the canonical options; an
    /// unregistered type fails on an AOT-strict host. A declared error (<see cref="DeclaredErrorAttribute"/>) is its own
    /// payload, and its metadata is generated with the module of the handler that declares it. A payload of a forwarded
    /// error is declared with <see cref="ProducesErrorAttribute"/>, so the schema and the generated clients describe it,
    /// and registered in a <c>JsonSerializerContext</c> under the module's namespace.
    /// </remarks>
    public object? Data { get; init; }

    /// <summary>An internal error singleton for unexpected exceptions.</summary>
    public static readonly AppError InternalError = new() { Kind = ErrorKind.Internal, Message = "Internal error" };

    /// <summary>Two errors are equal when kind, message, effective code and payload are equal.</summary>
    public bool Equals(AppError? other) {
        return other is not null
               && Kind == other.Kind
               && Message == other.Message
               && Code == other.Code
               && Equals(Data, other.Data);
    }

    /// <inheritdoc />
    public override int GetHashCode() {
        return HashCode.Combine(Kind, Message, Code, Data);
    }

    /// <summary>Creates an error of <paramref name="kind"/>.</summary>
    /// <param name="kind">The semantic category.</param>
    /// <param name="message">The human-readable description.</param>
    /// <param name="code">A specific stable code, or <see langword="null"/> for the kind's default code.</param>
    /// <param name="data">The optional typed payload.</param>
    public static AppError Create(ErrorKind kind, string message, string? code = null, object? data = null) {
        return code is null
            ? new AppError { Kind = kind, Message = message, Data = data }
            : new AppError { Kind = kind, Message = message, Code = ErrorCodes.ThrowIfInvalid(code), Data = data };
    }

    /// <summary>Creates a validation error with optional details.</summary>
    public static AppError Validation(string message, string? code = null, object? data = null) {
        return Create(ErrorKind.Validation, message, code, data);
    }

    /// <summary>Creates a validation error with a list of error messages as data.</summary>
    public static AppError Validation(string message, IReadOnlyList<string> errors, string? code = null) {
        return Create(ErrorKind.Validation, message, code, new ValidationErrorData { Errors = errors });
    }

    /// <summary>
    /// Creates a validation error carrying messages keyed by wire-named field path (e.g.
    /// <c>"address.street"</c>; the empty-string key is for messages not specific to a field). The flat
    /// <see cref="ValidationErrorData.Errors"/> list is derived by flattening in ordinal key order, so
    /// consumers of either shape see the same messages.
    /// </summary>
    public static AppError Validation(
        string message, IReadOnlyDictionary<string, string[]> fieldErrors, string? code = null) {
        return Create(ErrorKind.Validation, message, code, new ValidationErrorData {
            Errors = ValidationErrorData.Flatten(fieldErrors),
            FieldErrors = fieldErrors
        });
    }

    /// <summary>Creates a not-found error.</summary>
    public static AppError NotFound(string message, string? code = null, object? data = null) {
        return Create(ErrorKind.NotFound, message, code, data);
    }

    /// <summary>Creates a conflict error (e.g., duplicate, concurrent modification).</summary>
    public static AppError Conflict(string message, string? code = null, object? data = null) {
        return Create(ErrorKind.Conflict, message, code, data);
    }

    /// <summary>Creates a forbidden/authorization error (authenticated but not permitted).</summary>
    public static AppError Forbidden(string message, string? code = null, object? data = null) {
        return Create(ErrorKind.Forbidden, message, code, data);
    }

    /// <summary>Creates an unauthorized/authentication error (no or invalid credentials).</summary>
    public static AppError Unauthorized(string message, string? code = null, object? data = null) {
        return Create(ErrorKind.Unauthorized, message, code, data);
    }

    /// <summary>Creates a business rule violation error with optional details.</summary>
    public static AppError BusinessRule(string message, string? code = null, object? data = null) {
        return Create(ErrorKind.BusinessRule, message, code, data);
    }

    /// <summary>
    /// Creates the answer of a request that needs the caller's decision before it runs (ADR-0101). The
    /// <paramref name="code"/> names the decision a handler declares with <see cref="RequiresDecisionAttribute"/>; the
    /// caller answers it in <see cref="IDecidingRequest.Decisions"/> and resends. Ask inside the transaction, only when
    /// the state that needs the decision is there, so a resend after the state changed simply runs.
    /// </summary>
    /// <param name="code">The decision's stable code, for example <c>"banking.possible_duplicate"</c>.</param>
    /// <param name="message">A human-readable question.</param>
    /// <param name="data">What the caller needs to decide (for a per-item decision, the items with their keys).</param>
    /// <example>
    /// <code>
    /// if (duplicates.Count &gt; 0 &amp;&amp; !command.IsConfirmed(Codes.PossibleDuplicate))
    ///     return AppError.DecisionRequired(Codes.PossibleDuplicate, "This looks like a booking you already have.",
    ///         new PossibleDuplicate(duplicates[0].Id));
    /// </code>
    /// </example>
    public static AppError DecisionRequired(string code, string message, object? data = null) {
        ArgumentNullException.ThrowIfNull(code);
        return Create(ErrorKind.DecisionRequired, message, code, data);
    }

    /// <summary>
    /// Creates the answer to a caller who called too often (ADR-0286), with the time to wait as
    /// <see cref="RateLimitedData"/>. An operation with a rate limit policy answers it before its handler runs; a handler
    /// answers it for what only it can count, such as the mails sent to one address.
    /// </summary>
    /// <param name="message">The human-readable description.</param>
    /// <param name="retryAfter">How long the caller has to wait, rounded up to whole seconds; <see langword="null"/> when unknown.</param>
    /// <param name="code">A specific stable code, or <see langword="null"/> for <see cref="ErrorCodes.RateLimited"/>.</param>
    /// <example>
    /// <code>
    /// if (sentToday &gt;= 5)
    ///     return AppError.RateLimited("This address got too many mails today.", TimeSpan.FromHours(1));
    /// </code>
    /// </example>
    public static AppError RateLimited(string message, TimeSpan? retryAfter = null, string? code = null) {
        return Create(ErrorKind.RateLimited, message, code, new RateLimitedData {
            RetryAfterSeconds = retryAfter is { } wait
                ? (int)Math.Clamp(Math.Ceiling(wait.TotalSeconds), 1, int.MaxValue)
                : null
        });
    }

    /// <summary>Creates an internal error with an optional detail message.</summary>
    public static AppError Internal(string message, string? code = null, object? data = null) {
        return Create(ErrorKind.Internal, message, code, data);
    }

    /// <summary>
    /// Makes the work a handler runs for wait and run again: a job (ADR-0252) or a message of a queue (ADR-0275). The attempt
    /// does not count as failed, so a service that is busy for hours does not use up the attempts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Use it when the handler knows when trying again makes sense: another system answered that it is busy and said for
    /// how long, a file is not there yet. An error or an exception of any other kind is a failed attempt, or the end, by the
    /// rules of the job or the queue. A job may be postponed for <see cref="Jobs.JobAttribute.MaxPostponed"/> in all, one day
    /// unless declared: the delays add up, and the one that would pass the limit ends the job as failed at once
    /// (<see cref="Jobs.JobError.PostponedTooLongCode"/>). A job's delay below one second waits one second.
    /// </para>
    /// <para>
    /// Work that waits occupies no worker, no place in its queue's limits and no running key. With
    /// <paramref name="holdQueue"/> the rest of its queue waits too: no node starts anything of it until the delay passed, so
    /// not each one finds out that the service is busy. Give the work that calls the service a queue of its own for it. The
    /// longer of two holds counts, what runs goes on, and an operator ends a hold by resuming the queue.
    /// </para>
    /// <para>
    /// It is an <see cref="ErrorKind.Internal"/> error whose <see cref="Data"/> carries the delay, so a direct caller of the
    /// handler (a user over a transport) sees an internal error, not a new kind every transport would have to map.
    /// </para>
    /// </remarks>
    /// <param name="delay">How long to wait before the next attempt; not negative.</param>
    /// <param name="message">
    /// What the work waits for, shown as the reason of its postponement and of the hold; a default sentence when omitted.
    /// </param>
    /// <param name="holdQueue">Whether nothing else of its queue starts either until the delay passed.</param>
    /// <returns>The error to return from the handler.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is negative.</exception>
    /// <example>
    /// <code>
    /// if (response.StatusCode == HttpStatusCode.TooManyRequests)
    ///     return AppError.RetryAfter(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(5),
    ///         "The mail service is busy.", holdQueue: true);
    /// </code>
    /// </example>
    public static AppError RetryAfter(TimeSpan delay, string? message = null, bool holdQueue = false) {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        return Create(ErrorKind.Internal, message ?? "The handler asked to run again later.", ErrorCodes.RetryAfter,
            new RetryAfterData { Delay = delay, HoldQueue = holdQueue });
    }

    /// <summary>
    /// Reads the delay of an error <see cref="RetryAfter"/> made: <see langword="true"/> with the delay for one, otherwise
    /// <see langword="false"/>.
    /// </summary>
    /// <param name="error">The error a handler answered.</param>
    /// <param name="delay">The delay the handler asked for.</param>
    public static bool TryGetRetryAfter(AppError error, out TimeSpan delay) {
        ArgumentNullException.ThrowIfNull(error);
        if (error is { Kind: ErrorKind.Internal, Code: ErrorCodes.RetryAfter, Data: RetryAfterData data }) {
            delay = data.Delay;
            return true;
        }

        delay = TimeSpan.Zero;
        return false;
    }
}

/// <summary>The data of <see cref="AppError.RetryAfter"/>: how long the work waits before its next attempt.</summary>
public sealed record RetryAfterData {
    /// <summary>How long it waits before its next attempt.</summary>
    public required TimeSpan Delay { get; init; }

    /// <summary>Whether nothing else of its queue starts either until the delay passed.</summary>
    public bool HoldQueue { get; init; }
}

/// <summary>The payload of <see cref="ErrorCodes.RateLimited"/>: how long the caller has to wait.</summary>
public sealed record RateLimitedData {
    /// <summary>
    /// The whole seconds to wait before the same call can succeed, at least one; <see langword="null"/> when unknown. Over
    /// HTTP it is the <c>Retry-After</c> header as well.
    /// </summary>
    public int? RetryAfterSeconds { get; init; }
}

/// <summary>Structured data payload for validation errors.</summary>
public sealed record ValidationErrorData {
    /// <summary>Human-readable validation messages.</summary>
    public required IReadOnlyList<string> Errors { get; init; }

    /// <summary>
    /// Validation messages keyed by wire-named field path (e.g. <c>"address.street"</c>, matching the property
    /// names the client sent per the canonical JSON naming policy); the empty-string key carries messages not
    /// specific to a single field. <see langword="null"/> when the error was built from a flat message list.
    /// </summary>
    public IReadOnlyDictionary<string, string[]>? FieldErrors { get; init; }

    /// <summary>Flattens field-keyed messages into one list, in deterministic (ordinal key) order.</summary>
    internal static string[] Flatten(IReadOnlyDictionary<string, string[]> fieldErrors) {
        return [
            .. fieldErrors.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .SelectMany(static pair => pair.Value)
        ];
    }
}
