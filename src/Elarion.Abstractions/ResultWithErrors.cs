using System.Runtime.CompilerServices;

namespace Elarion.Abstractions;

/// <summary>What the results with declared errors share: the sentinel of a <c>default</c> result, and how a declared
/// error is described as an <see cref="AppError"/> and recognised in one.</summary>
internal static class ErrorUnionDefaults {
    public static readonly AppError Uninitialized = new() {
        Kind = ErrorKind.Internal,
        Message = "Uninitialized result: the result was default-initialized instead of being created from a value or an error."
    };

    /// <summary>The <see cref="AppError"/> a declared error is read as: its code, kind and message, and itself as data.</summary>
    public static AppError Describe<TError>(object error) where TError : IDeclaredError<TError> {
        return AppError.Create(TError.Kind, ((TError)error).Message, TError.Code, error);
    }

    /// <summary>
    /// Whether <paramref name="error"/> is exactly what <see cref="Describe{TError}"/> answers for the declared error it
    /// carries. Only then is turning it back into the case lossless.
    /// </summary>
    public static bool Describes<TError>(AppError error) where TError : IDeclaredError<TError> {
        return error.Data is TError declared
               && error.Code == TError.Code
               && error.Kind == TError.Kind
               && error.Message == declared.Message;
    }

    // The Error of each arity. They take the fields instead of the result, and the results' getters only call them:
    // a getter that small is inlined into generic code that reads Error through IResultError, so the result is not
    // boxed for the call, with or without profile-guided optimization.

    public static AppError Error<TError1>(byte @case, object? error)
        where TError1 : IDeclaredError<TError1> {
        return @case switch {
            1 => default!,
            2 => Describe<TError1>(error!),
            255 => (AppError)error!,
            _ => Uninitialized
        };
    }

    public static AppError Error<TError1, TError2>(byte @case, object? error)
        where TError1 : IDeclaredError<TError1>
        where TError2 : IDeclaredError<TError2> {
        return @case switch {
            1 => default!,
            2 => Describe<TError1>(error!),
            3 => Describe<TError2>(error!),
            255 => (AppError)error!,
            _ => Uninitialized
        };
    }

    public static AppError Error<TError1, TError2, TError3>(byte @case, object? error)
        where TError1 : IDeclaredError<TError1>
        where TError2 : IDeclaredError<TError2>
        where TError3 : IDeclaredError<TError3> {
        return @case switch {
            1 => default!,
            2 => Describe<TError1>(error!),
            3 => Describe<TError2>(error!),
            4 => Describe<TError3>(error!),
            255 => (AppError)error!,
            _ => Uninitialized
        };
    }

    public static AppError Error<TError1, TError2, TError3, TError4>(byte @case, object? error)
        where TError1 : IDeclaredError<TError1>
        where TError2 : IDeclaredError<TError2>
        where TError3 : IDeclaredError<TError3>
        where TError4 : IDeclaredError<TError4> {
        return @case switch {
            1 => default!,
            2 => Describe<TError1>(error!),
            3 => Describe<TError2>(error!),
            4 => Describe<TError3>(error!),
            5 => Describe<TError4>(error!),
            255 => (AppError)error!,
            _ => Uninitialized
        };
    }

    public static AppError Error<TError1, TError2, TError3, TError4, TError5>(byte @case, object? error)
        where TError1 : IDeclaredError<TError1>
        where TError2 : IDeclaredError<TError2>
        where TError3 : IDeclaredError<TError3>
        where TError4 : IDeclaredError<TError4>
        where TError5 : IDeclaredError<TError5> {
        return @case switch {
            1 => default!,
            2 => Describe<TError1>(error!),
            3 => Describe<TError2>(error!),
            4 => Describe<TError3>(error!),
            5 => Describe<TError4>(error!),
            6 => Describe<TError5>(error!),
            255 => (AppError)error!,
            _ => Uninitialized
        };
    }

    public static AppError Error<TError1, TError2, TError3, TError4, TError5, TError6>(byte @case, object? error)
        where TError1 : IDeclaredError<TError1>
        where TError2 : IDeclaredError<TError2>
        where TError3 : IDeclaredError<TError3>
        where TError4 : IDeclaredError<TError4>
        where TError5 : IDeclaredError<TError5>
        where TError6 : IDeclaredError<TError6> {
        return @case switch {
            1 => default!,
            2 => Describe<TError1>(error!),
            3 => Describe<TError2>(error!),
            4 => Describe<TError3>(error!),
            5 => Describe<TError4>(error!),
            6 => Describe<TError5>(error!),
            7 => Describe<TError6>(error!),
            255 => (AppError)error!,
            _ => Uninitialized
        };
    }
}

/// <summary>
/// The result of a handler that declares its own error: the success value <typeparamref name="T"/>, the declared
/// error <typeparamref name="TError1"/>, or an <see cref="AppError"/> the pipeline or a called service answered
/// with. A C# union: a handler returns any of the three directly, and a caller's <c>switch</c> over the cases is
/// exhaustive.
/// </summary>
/// <remarks>
/// <para>
/// Each declared error is a partial type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind.
/// The generator derives the operation's error contract from the cases, so the schema and the generated client
/// describe them. The pipeline carries this result as the handler returned it; <see cref="Error"/> describes a
/// declared error as an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error itself, which is what a
/// transport answers with. The <see cref="AppError"/> case stays open for what the handler does not own: validation,
/// authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <example>
/// <code>
/// public async ValueTask&lt;Result&lt;Response, ClientNotFound&gt;&gt; HandleAsync(Query query, CancellationToken ct) {
///     var client = await db.FindAsync(ClientRow.ByKey(query.Id), ct);
///     return client is null ? new ClientNotFound(query.Id) : new Response(client.Id, client.Name);
/// }
///
/// var text = await getClient.HandleAsync(query, ct) switch {
///     Response client => client.Name,
///     ClientNotFound missing => $"No client {missing.ClientId}",
///     AppError error => error.Message
/// };
/// </code>
/// </example>
[Union]
public readonly struct Result<T, TError1> : Result<T, TError1>.IUnionMembers,
    IValueResult<Result<T, TError1>, T>, IResultFailureSource<Result<T, TError1>>
    where TError1 : IDeclaredError<TError1> {
    // 0: default (the uninitialized error), 1: the value, 2..: the declared errors in order, 255: an AppError.
    private readonly T _value;
    private readonly object? _error;
    private readonly byte _case;

    private Result(T value) {
        _value = value;
        _error = null;
        _case = 1;
    }

    private Result(object error, byte errorCase) {
        _value = default!;
        _error = error;
        _case = errorCase;
    }

    /// <summary>Whether the result holds the success value.</summary>
    public bool IsSuccess => _case == 1;

    /// <summary>The success value. Only valid when <see cref="IsSuccess"/> is <see langword="true"/>.</summary>
    public T Value => _value;

    /// <summary>
    /// The union members the compiler uses: one creation member per case, and the non-boxing access the patterns of a
    /// <c>switch</c> read. Kept on this interface so <see cref="Value"/> stays the success value, as on
    /// <see cref="Result{T}"/>.
    /// </summary>
    public interface IUnionMembers {
        /// <summary>Creates a successful result.</summary>
        public static Result<T, TError1> Create(T value) => new(value);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError1"/>.</summary>
        public static Result<T, TError1> Create(TError1 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 2);

        /// <summary>Creates a result that failed with an error the handler does not declare as a case.</summary>
        public static Result<T, TError1> Create(AppError error) => FromError(error);

        /// <summary>The case the result holds, boxed.</summary>
        object Value { get; }

        /// <summary>Always <see langword="true"/>: a result always holds a case.</summary>
        bool HasValue { get; }

        /// <summary>Gets the success value.</summary>
        bool TryGetValue(out T value);

        /// <summary>Gets the declared error <typeparamref name="TError1"/>.</summary>
        bool TryGetValue(out TError1 value);

        /// <summary>Gets the <see cref="AppError"/>, which a <c>default</c> result holds as well.</summary>
        bool TryGetValue(out AppError value);
    }

    object IUnionMembers.Value => _case switch {
        1 => _value!,
        0 => ErrorUnionDefaults.Uninitialized,
        _ => _error!
    };

    bool IUnionMembers.HasValue => true;

    bool IUnionMembers.TryGetValue(out T value) {
        value = _value;
        return _case == 1;
    }

    bool IUnionMembers.TryGetValue(out TError1 value) {
        if (_case == 2) {
            value = (TError1)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out AppError value) {
        switch (_case) {
            case 255:
                value = (AppError)_error!;
                return true;
            case 0:
                value = ErrorUnionDefaults.Uninitialized;
                return true;
            default:
                value = default!;
                return false;
        }
    }

    /// <summary>
    /// The failure as an <see cref="AppError"/>, which a pipeline stage and a transport read. A declared error is
    /// described at that moment, with its code, kind and message and itself as <see cref="AppError.Data"/>, so each
    /// read of a declared error builds a new <see cref="AppError"/>: a stage that needs it more than once keeps it.
    /// Only valid when <see cref="IsSuccess"/> is <see langword="false"/>.
    /// </summary>
    public AppError Error => ErrorUnionDefaults.Error<TError1>(_case, _error);

    /// <summary>Creates a successful result wrapping <paramref name="value"/>.</summary>
    public static Result<T, TError1> Success(T value) => new(value);

    /// <summary>
    /// Creates a failed result from <paramref name="error"/>. An error that is exactly what a declared error of this
    /// result describes (that error as <see cref="AppError.Data"/>, with its code, kind and message) becomes that case
    /// again, so a failure forwarded from another handler or replayed from a store reaches a caller as its case. Any
    /// other error is the <see cref="AppError"/> case and is kept as it is: an error whose kind or message a stage
    /// changed is not turned back into the case, which would undo the change.
    /// </summary>
    public static Result<T, TError1> Failure(AppError error) => FromError(error);

    private static Result<T, TError1> FromError(AppError error) {
        System.ArgumentNullException.ThrowIfNull(error);
        if (ErrorUnionDefaults.Describes<TError1>(error)) return new(error.Data!, 2);

        return new(error, 255);
    }

    Result<T, TError1> IResultFailureSource<Result<T, TError1>>.CreateFailure(AppError error) => FromError(error);

    /// <inheritdoc />
    public override string ToString() {
        return _case switch {
            1 => $"Success({_value})",
            0 => $"Failure({ErrorUnionDefaults.Uninitialized})",
            _ => $"Failure({_error})"
        };
    }
}

/// <summary>
/// The result of a handler that declares 2 errors of its own: the success value <typeparamref name="T"/>, one of
/// the declared errors, or an <see cref="AppError"/> the pipeline or a called service answered with. A C# union: a
/// handler returns any case directly, and a caller's <c>switch</c> over the cases is exhaustive.
/// </summary>
/// <remarks>
/// <para>
/// Each declared error is a partial type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind.
/// The generator derives the operation's error contract from the cases, so the schema and the generated client
/// describe them. The pipeline carries this result as the handler returned it; <see cref="Error"/> describes a
/// declared error as an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error itself, which is what a
/// transport answers with. The <see cref="AppError"/> case stays open for what the handler does not own: validation,
/// authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError2">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <example>
/// <code>
/// return amount &gt; limit ? new CreditLimitExceeded(limit) : new Response(invoiceId);
/// </code>
/// </example>
[Union]
public readonly struct Result<T, TError1, TError2> : Result<T, TError1, TError2>.IUnionMembers,
    IValueResult<Result<T, TError1, TError2>, T>, IResultFailureSource<Result<T, TError1, TError2>>
    where TError1 : IDeclaredError<TError1>
    where TError2 : IDeclaredError<TError2> {
    // 0: default (the uninitialized error), 1: the value, 2..: the declared errors in order, 255: an AppError.
    private readonly T _value;
    private readonly object? _error;
    private readonly byte _case;

    private Result(T value) {
        _value = value;
        _error = null;
        _case = 1;
    }

    private Result(object error, byte errorCase) {
        _value = default!;
        _error = error;
        _case = errorCase;
    }

    /// <summary>Whether the result holds the success value.</summary>
    public bool IsSuccess => _case == 1;

    /// <summary>The success value. Only valid when <see cref="IsSuccess"/> is <see langword="true"/>.</summary>
    public T Value => _value;

    /// <summary>
    /// The union members the compiler uses: one creation member per case, and the non-boxing access the patterns of a
    /// <c>switch</c> read. Kept on this interface so <see cref="Value"/> stays the success value, as on
    /// <see cref="Result{T}"/>.
    /// </summary>
    public interface IUnionMembers {
        /// <summary>Creates a successful result.</summary>
        public static Result<T, TError1, TError2> Create(T value) => new(value);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError1"/>.</summary>
        public static Result<T, TError1, TError2> Create(TError1 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 2);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError2"/>.</summary>
        public static Result<T, TError1, TError2> Create(TError2 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 3);

        /// <summary>Creates a result that failed with an error the handler does not declare as a case.</summary>
        public static Result<T, TError1, TError2> Create(AppError error) => FromError(error);

        /// <summary>The case the result holds, boxed.</summary>
        object Value { get; }

        /// <summary>Always <see langword="true"/>: a result always holds a case.</summary>
        bool HasValue { get; }

        /// <summary>Gets the success value.</summary>
        bool TryGetValue(out T value);

        /// <summary>Gets the declared error <typeparamref name="TError1"/>.</summary>
        bool TryGetValue(out TError1 value);

        /// <summary>Gets the declared error <typeparamref name="TError2"/>.</summary>
        bool TryGetValue(out TError2 value);

        /// <summary>Gets the <see cref="AppError"/>, which a <c>default</c> result holds as well.</summary>
        bool TryGetValue(out AppError value);
    }

    object IUnionMembers.Value => _case switch {
        1 => _value!,
        0 => ErrorUnionDefaults.Uninitialized,
        _ => _error!
    };

    bool IUnionMembers.HasValue => true;

    bool IUnionMembers.TryGetValue(out T value) {
        value = _value;
        return _case == 1;
    }

    bool IUnionMembers.TryGetValue(out TError1 value) {
        if (_case == 2) {
            value = (TError1)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError2 value) {
        if (_case == 3) {
            value = (TError2)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out AppError value) {
        switch (_case) {
            case 255:
                value = (AppError)_error!;
                return true;
            case 0:
                value = ErrorUnionDefaults.Uninitialized;
                return true;
            default:
                value = default!;
                return false;
        }
    }

    /// <summary>
    /// The failure as an <see cref="AppError"/>, which a pipeline stage and a transport read. A declared error is
    /// described at that moment, with its code, kind and message and itself as <see cref="AppError.Data"/>, so each
    /// read of a declared error builds a new <see cref="AppError"/>: a stage that needs it more than once keeps it.
    /// Only valid when <see cref="IsSuccess"/> is <see langword="false"/>.
    /// </summary>
    public AppError Error => ErrorUnionDefaults.Error<TError1, TError2>(_case, _error);

    /// <summary>Creates a successful result wrapping <paramref name="value"/>.</summary>
    public static Result<T, TError1, TError2> Success(T value) => new(value);

    /// <summary>
    /// Creates a failed result from <paramref name="error"/>. An error that is exactly what a declared error of this
    /// result describes (that error as <see cref="AppError.Data"/>, with its code, kind and message) becomes that case
    /// again, so a failure forwarded from another handler or replayed from a store reaches a caller as its case. Any
    /// other error is the <see cref="AppError"/> case and is kept as it is: an error whose kind or message a stage
    /// changed is not turned back into the case, which would undo the change.
    /// </summary>
    public static Result<T, TError1, TError2> Failure(AppError error) => FromError(error);

    private static Result<T, TError1, TError2> FromError(AppError error) {
        System.ArgumentNullException.ThrowIfNull(error);
        if (ErrorUnionDefaults.Describes<TError1>(error)) return new(error.Data!, 2);
        if (ErrorUnionDefaults.Describes<TError2>(error)) return new(error.Data!, 3);

        return new(error, 255);
    }

    Result<T, TError1, TError2> IResultFailureSource<Result<T, TError1, TError2>>.CreateFailure(AppError error) => FromError(error);

    /// <inheritdoc />
    public override string ToString() {
        return _case switch {
            1 => $"Success({_value})",
            0 => $"Failure({ErrorUnionDefaults.Uninitialized})",
            _ => $"Failure({_error})"
        };
    }
}

/// <summary>
/// The result of a handler that declares 3 errors of its own: the success value <typeparamref name="T"/>, one of
/// the declared errors, or an <see cref="AppError"/> the pipeline or a called service answered with. A C# union: a
/// handler returns any case directly, and a caller's <c>switch</c> over the cases is exhaustive.
/// </summary>
/// <remarks>
/// <para>
/// Each declared error is a partial type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind.
/// The generator derives the operation's error contract from the cases, so the schema and the generated client
/// describe them. The pipeline carries this result as the handler returned it; <see cref="Error"/> describes a
/// declared error as an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error itself, which is what a
/// transport answers with. The <see cref="AppError"/> case stays open for what the handler does not own: validation,
/// authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError2">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError3">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <example>
/// <code>
/// return amount &gt; limit ? new CreditLimitExceeded(limit) : new Response(invoiceId);
/// </code>
/// </example>
[Union]
public readonly struct Result<T, TError1, TError2, TError3> : Result<T, TError1, TError2, TError3>.IUnionMembers,
    IValueResult<Result<T, TError1, TError2, TError3>, T>, IResultFailureSource<Result<T, TError1, TError2, TError3>>
    where TError1 : IDeclaredError<TError1>
    where TError2 : IDeclaredError<TError2>
    where TError3 : IDeclaredError<TError3> {
    // 0: default (the uninitialized error), 1: the value, 2..: the declared errors in order, 255: an AppError.
    private readonly T _value;
    private readonly object? _error;
    private readonly byte _case;

    private Result(T value) {
        _value = value;
        _error = null;
        _case = 1;
    }

    private Result(object error, byte errorCase) {
        _value = default!;
        _error = error;
        _case = errorCase;
    }

    /// <summary>Whether the result holds the success value.</summary>
    public bool IsSuccess => _case == 1;

    /// <summary>The success value. Only valid when <see cref="IsSuccess"/> is <see langword="true"/>.</summary>
    public T Value => _value;

    /// <summary>
    /// The union members the compiler uses: one creation member per case, and the non-boxing access the patterns of a
    /// <c>switch</c> read. Kept on this interface so <see cref="Value"/> stays the success value, as on
    /// <see cref="Result{T}"/>.
    /// </summary>
    public interface IUnionMembers {
        /// <summary>Creates a successful result.</summary>
        public static Result<T, TError1, TError2, TError3> Create(T value) => new(value);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError1"/>.</summary>
        public static Result<T, TError1, TError2, TError3> Create(TError1 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 2);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError2"/>.</summary>
        public static Result<T, TError1, TError2, TError3> Create(TError2 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 3);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError3"/>.</summary>
        public static Result<T, TError1, TError2, TError3> Create(TError3 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 4);

        /// <summary>Creates a result that failed with an error the handler does not declare as a case.</summary>
        public static Result<T, TError1, TError2, TError3> Create(AppError error) => FromError(error);

        /// <summary>The case the result holds, boxed.</summary>
        object Value { get; }

        /// <summary>Always <see langword="true"/>: a result always holds a case.</summary>
        bool HasValue { get; }

        /// <summary>Gets the success value.</summary>
        bool TryGetValue(out T value);

        /// <summary>Gets the declared error <typeparamref name="TError1"/>.</summary>
        bool TryGetValue(out TError1 value);

        /// <summary>Gets the declared error <typeparamref name="TError2"/>.</summary>
        bool TryGetValue(out TError2 value);

        /// <summary>Gets the declared error <typeparamref name="TError3"/>.</summary>
        bool TryGetValue(out TError3 value);

        /// <summary>Gets the <see cref="AppError"/>, which a <c>default</c> result holds as well.</summary>
        bool TryGetValue(out AppError value);
    }

    object IUnionMembers.Value => _case switch {
        1 => _value!,
        0 => ErrorUnionDefaults.Uninitialized,
        _ => _error!
    };

    bool IUnionMembers.HasValue => true;

    bool IUnionMembers.TryGetValue(out T value) {
        value = _value;
        return _case == 1;
    }

    bool IUnionMembers.TryGetValue(out TError1 value) {
        if (_case == 2) {
            value = (TError1)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError2 value) {
        if (_case == 3) {
            value = (TError2)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError3 value) {
        if (_case == 4) {
            value = (TError3)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out AppError value) {
        switch (_case) {
            case 255:
                value = (AppError)_error!;
                return true;
            case 0:
                value = ErrorUnionDefaults.Uninitialized;
                return true;
            default:
                value = default!;
                return false;
        }
    }

    /// <summary>
    /// The failure as an <see cref="AppError"/>, which a pipeline stage and a transport read. A declared error is
    /// described at that moment, with its code, kind and message and itself as <see cref="AppError.Data"/>, so each
    /// read of a declared error builds a new <see cref="AppError"/>: a stage that needs it more than once keeps it.
    /// Only valid when <see cref="IsSuccess"/> is <see langword="false"/>.
    /// </summary>
    public AppError Error => ErrorUnionDefaults.Error<TError1, TError2, TError3>(_case, _error);

    /// <summary>Creates a successful result wrapping <paramref name="value"/>.</summary>
    public static Result<T, TError1, TError2, TError3> Success(T value) => new(value);

    /// <summary>
    /// Creates a failed result from <paramref name="error"/>. An error that is exactly what a declared error of this
    /// result describes (that error as <see cref="AppError.Data"/>, with its code, kind and message) becomes that case
    /// again, so a failure forwarded from another handler or replayed from a store reaches a caller as its case. Any
    /// other error is the <see cref="AppError"/> case and is kept as it is: an error whose kind or message a stage
    /// changed is not turned back into the case, which would undo the change.
    /// </summary>
    public static Result<T, TError1, TError2, TError3> Failure(AppError error) => FromError(error);

    private static Result<T, TError1, TError2, TError3> FromError(AppError error) {
        System.ArgumentNullException.ThrowIfNull(error);
        if (ErrorUnionDefaults.Describes<TError1>(error)) return new(error.Data!, 2);
        if (ErrorUnionDefaults.Describes<TError2>(error)) return new(error.Data!, 3);
        if (ErrorUnionDefaults.Describes<TError3>(error)) return new(error.Data!, 4);

        return new(error, 255);
    }

    Result<T, TError1, TError2, TError3> IResultFailureSource<Result<T, TError1, TError2, TError3>>.CreateFailure(AppError error) => FromError(error);

    /// <inheritdoc />
    public override string ToString() {
        return _case switch {
            1 => $"Success({_value})",
            0 => $"Failure({ErrorUnionDefaults.Uninitialized})",
            _ => $"Failure({_error})"
        };
    }
}

/// <summary>
/// The result of a handler that declares 4 errors of its own: the success value <typeparamref name="T"/>, one of
/// the declared errors, or an <see cref="AppError"/> the pipeline or a called service answered with. A C# union: a
/// handler returns any case directly, and a caller's <c>switch</c> over the cases is exhaustive.
/// </summary>
/// <remarks>
/// <para>
/// Each declared error is a partial type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind.
/// The generator derives the operation's error contract from the cases, so the schema and the generated client
/// describe them. The pipeline carries this result as the handler returned it; <see cref="Error"/> describes a
/// declared error as an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error itself, which is what a
/// transport answers with. The <see cref="AppError"/> case stays open for what the handler does not own: validation,
/// authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError2">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError3">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError4">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <example>
/// <code>
/// return amount &gt; limit ? new CreditLimitExceeded(limit) : new Response(invoiceId);
/// </code>
/// </example>
[Union]
public readonly struct Result<T, TError1, TError2, TError3, TError4> : Result<T, TError1, TError2, TError3, TError4>.IUnionMembers,
    IValueResult<Result<T, TError1, TError2, TError3, TError4>, T>, IResultFailureSource<Result<T, TError1, TError2, TError3, TError4>>
    where TError1 : IDeclaredError<TError1>
    where TError2 : IDeclaredError<TError2>
    where TError3 : IDeclaredError<TError3>
    where TError4 : IDeclaredError<TError4> {
    // 0: default (the uninitialized error), 1: the value, 2..: the declared errors in order, 255: an AppError.
    private readonly T _value;
    private readonly object? _error;
    private readonly byte _case;

    private Result(T value) {
        _value = value;
        _error = null;
        _case = 1;
    }

    private Result(object error, byte errorCase) {
        _value = default!;
        _error = error;
        _case = errorCase;
    }

    /// <summary>Whether the result holds the success value.</summary>
    public bool IsSuccess => _case == 1;

    /// <summary>The success value. Only valid when <see cref="IsSuccess"/> is <see langword="true"/>.</summary>
    public T Value => _value;

    /// <summary>
    /// The union members the compiler uses: one creation member per case, and the non-boxing access the patterns of a
    /// <c>switch</c> read. Kept on this interface so <see cref="Value"/> stays the success value, as on
    /// <see cref="Result{T}"/>.
    /// </summary>
    public interface IUnionMembers {
        /// <summary>Creates a successful result.</summary>
        public static Result<T, TError1, TError2, TError3, TError4> Create(T value) => new(value);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError1"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4> Create(TError1 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 2);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError2"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4> Create(TError2 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 3);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError3"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4> Create(TError3 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 4);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError4"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4> Create(TError4 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 5);

        /// <summary>Creates a result that failed with an error the handler does not declare as a case.</summary>
        public static Result<T, TError1, TError2, TError3, TError4> Create(AppError error) => FromError(error);

        /// <summary>The case the result holds, boxed.</summary>
        object Value { get; }

        /// <summary>Always <see langword="true"/>: a result always holds a case.</summary>
        bool HasValue { get; }

        /// <summary>Gets the success value.</summary>
        bool TryGetValue(out T value);

        /// <summary>Gets the declared error <typeparamref name="TError1"/>.</summary>
        bool TryGetValue(out TError1 value);

        /// <summary>Gets the declared error <typeparamref name="TError2"/>.</summary>
        bool TryGetValue(out TError2 value);

        /// <summary>Gets the declared error <typeparamref name="TError3"/>.</summary>
        bool TryGetValue(out TError3 value);

        /// <summary>Gets the declared error <typeparamref name="TError4"/>.</summary>
        bool TryGetValue(out TError4 value);

        /// <summary>Gets the <see cref="AppError"/>, which a <c>default</c> result holds as well.</summary>
        bool TryGetValue(out AppError value);
    }

    object IUnionMembers.Value => _case switch {
        1 => _value!,
        0 => ErrorUnionDefaults.Uninitialized,
        _ => _error!
    };

    bool IUnionMembers.HasValue => true;

    bool IUnionMembers.TryGetValue(out T value) {
        value = _value;
        return _case == 1;
    }

    bool IUnionMembers.TryGetValue(out TError1 value) {
        if (_case == 2) {
            value = (TError1)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError2 value) {
        if (_case == 3) {
            value = (TError2)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError3 value) {
        if (_case == 4) {
            value = (TError3)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError4 value) {
        if (_case == 5) {
            value = (TError4)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out AppError value) {
        switch (_case) {
            case 255:
                value = (AppError)_error!;
                return true;
            case 0:
                value = ErrorUnionDefaults.Uninitialized;
                return true;
            default:
                value = default!;
                return false;
        }
    }

    /// <summary>
    /// The failure as an <see cref="AppError"/>, which a pipeline stage and a transport read. A declared error is
    /// described at that moment, with its code, kind and message and itself as <see cref="AppError.Data"/>, so each
    /// read of a declared error builds a new <see cref="AppError"/>: a stage that needs it more than once keeps it.
    /// Only valid when <see cref="IsSuccess"/> is <see langword="false"/>.
    /// </summary>
    public AppError Error => ErrorUnionDefaults.Error<TError1, TError2, TError3, TError4>(_case, _error);

    /// <summary>Creates a successful result wrapping <paramref name="value"/>.</summary>
    public static Result<T, TError1, TError2, TError3, TError4> Success(T value) => new(value);

    /// <summary>
    /// Creates a failed result from <paramref name="error"/>. An error that is exactly what a declared error of this
    /// result describes (that error as <see cref="AppError.Data"/>, with its code, kind and message) becomes that case
    /// again, so a failure forwarded from another handler or replayed from a store reaches a caller as its case. Any
    /// other error is the <see cref="AppError"/> case and is kept as it is: an error whose kind or message a stage
    /// changed is not turned back into the case, which would undo the change.
    /// </summary>
    public static Result<T, TError1, TError2, TError3, TError4> Failure(AppError error) => FromError(error);

    private static Result<T, TError1, TError2, TError3, TError4> FromError(AppError error) {
        System.ArgumentNullException.ThrowIfNull(error);
        if (ErrorUnionDefaults.Describes<TError1>(error)) return new(error.Data!, 2);
        if (ErrorUnionDefaults.Describes<TError2>(error)) return new(error.Data!, 3);
        if (ErrorUnionDefaults.Describes<TError3>(error)) return new(error.Data!, 4);
        if (ErrorUnionDefaults.Describes<TError4>(error)) return new(error.Data!, 5);

        return new(error, 255);
    }

    Result<T, TError1, TError2, TError3, TError4> IResultFailureSource<Result<T, TError1, TError2, TError3, TError4>>.CreateFailure(AppError error) => FromError(error);

    /// <inheritdoc />
    public override string ToString() {
        return _case switch {
            1 => $"Success({_value})",
            0 => $"Failure({ErrorUnionDefaults.Uninitialized})",
            _ => $"Failure({_error})"
        };
    }
}

/// <summary>
/// The result of a handler that declares 5 errors of its own: the success value <typeparamref name="T"/>, one of
/// the declared errors, or an <see cref="AppError"/> the pipeline or a called service answered with. A C# union: a
/// handler returns any case directly, and a caller's <c>switch</c> over the cases is exhaustive.
/// </summary>
/// <remarks>
/// <para>
/// Each declared error is a partial type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind.
/// The generator derives the operation's error contract from the cases, so the schema and the generated client
/// describe them. The pipeline carries this result as the handler returned it; <see cref="Error"/> describes a
/// declared error as an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error itself, which is what a
/// transport answers with. The <see cref="AppError"/> case stays open for what the handler does not own: validation,
/// authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError2">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError3">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError4">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError5">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <example>
/// <code>
/// return amount &gt; limit ? new CreditLimitExceeded(limit) : new Response(invoiceId);
/// </code>
/// </example>
[Union]
public readonly struct Result<T, TError1, TError2, TError3, TError4, TError5> : Result<T, TError1, TError2, TError3, TError4, TError5>.IUnionMembers,
    IValueResult<Result<T, TError1, TError2, TError3, TError4, TError5>, T>, IResultFailureSource<Result<T, TError1, TError2, TError3, TError4, TError5>>
    where TError1 : IDeclaredError<TError1>
    where TError2 : IDeclaredError<TError2>
    where TError3 : IDeclaredError<TError3>
    where TError4 : IDeclaredError<TError4>
    where TError5 : IDeclaredError<TError5> {
    // 0: default (the uninitialized error), 1: the value, 2..: the declared errors in order, 255: an AppError.
    private readonly T _value;
    private readonly object? _error;
    private readonly byte _case;

    private Result(T value) {
        _value = value;
        _error = null;
        _case = 1;
    }

    private Result(object error, byte errorCase) {
        _value = default!;
        _error = error;
        _case = errorCase;
    }

    /// <summary>Whether the result holds the success value.</summary>
    public bool IsSuccess => _case == 1;

    /// <summary>The success value. Only valid when <see cref="IsSuccess"/> is <see langword="true"/>.</summary>
    public T Value => _value;

    /// <summary>
    /// The union members the compiler uses: one creation member per case, and the non-boxing access the patterns of a
    /// <c>switch</c> read. Kept on this interface so <see cref="Value"/> stays the success value, as on
    /// <see cref="Result{T}"/>.
    /// </summary>
    public interface IUnionMembers {
        /// <summary>Creates a successful result.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5> Create(T value) => new(value);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError1"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5> Create(TError1 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 2);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError2"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5> Create(TError2 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 3);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError3"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5> Create(TError3 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 4);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError4"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5> Create(TError4 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 5);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError5"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5> Create(TError5 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 6);

        /// <summary>Creates a result that failed with an error the handler does not declare as a case.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5> Create(AppError error) => FromError(error);

        /// <summary>The case the result holds, boxed.</summary>
        object Value { get; }

        /// <summary>Always <see langword="true"/>: a result always holds a case.</summary>
        bool HasValue { get; }

        /// <summary>Gets the success value.</summary>
        bool TryGetValue(out T value);

        /// <summary>Gets the declared error <typeparamref name="TError1"/>.</summary>
        bool TryGetValue(out TError1 value);

        /// <summary>Gets the declared error <typeparamref name="TError2"/>.</summary>
        bool TryGetValue(out TError2 value);

        /// <summary>Gets the declared error <typeparamref name="TError3"/>.</summary>
        bool TryGetValue(out TError3 value);

        /// <summary>Gets the declared error <typeparamref name="TError4"/>.</summary>
        bool TryGetValue(out TError4 value);

        /// <summary>Gets the declared error <typeparamref name="TError5"/>.</summary>
        bool TryGetValue(out TError5 value);

        /// <summary>Gets the <see cref="AppError"/>, which a <c>default</c> result holds as well.</summary>
        bool TryGetValue(out AppError value);
    }

    object IUnionMembers.Value => _case switch {
        1 => _value!,
        0 => ErrorUnionDefaults.Uninitialized,
        _ => _error!
    };

    bool IUnionMembers.HasValue => true;

    bool IUnionMembers.TryGetValue(out T value) {
        value = _value;
        return _case == 1;
    }

    bool IUnionMembers.TryGetValue(out TError1 value) {
        if (_case == 2) {
            value = (TError1)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError2 value) {
        if (_case == 3) {
            value = (TError2)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError3 value) {
        if (_case == 4) {
            value = (TError3)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError4 value) {
        if (_case == 5) {
            value = (TError4)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError5 value) {
        if (_case == 6) {
            value = (TError5)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out AppError value) {
        switch (_case) {
            case 255:
                value = (AppError)_error!;
                return true;
            case 0:
                value = ErrorUnionDefaults.Uninitialized;
                return true;
            default:
                value = default!;
                return false;
        }
    }

    /// <summary>
    /// The failure as an <see cref="AppError"/>, which a pipeline stage and a transport read. A declared error is
    /// described at that moment, with its code, kind and message and itself as <see cref="AppError.Data"/>, so each
    /// read of a declared error builds a new <see cref="AppError"/>: a stage that needs it more than once keeps it.
    /// Only valid when <see cref="IsSuccess"/> is <see langword="false"/>.
    /// </summary>
    public AppError Error => ErrorUnionDefaults.Error<TError1, TError2, TError3, TError4, TError5>(_case, _error);

    /// <summary>Creates a successful result wrapping <paramref name="value"/>.</summary>
    public static Result<T, TError1, TError2, TError3, TError4, TError5> Success(T value) => new(value);

    /// <summary>
    /// Creates a failed result from <paramref name="error"/>. An error that is exactly what a declared error of this
    /// result describes (that error as <see cref="AppError.Data"/>, with its code, kind and message) becomes that case
    /// again, so a failure forwarded from another handler or replayed from a store reaches a caller as its case. Any
    /// other error is the <see cref="AppError"/> case and is kept as it is: an error whose kind or message a stage
    /// changed is not turned back into the case, which would undo the change.
    /// </summary>
    public static Result<T, TError1, TError2, TError3, TError4, TError5> Failure(AppError error) => FromError(error);

    private static Result<T, TError1, TError2, TError3, TError4, TError5> FromError(AppError error) {
        System.ArgumentNullException.ThrowIfNull(error);
        if (ErrorUnionDefaults.Describes<TError1>(error)) return new(error.Data!, 2);
        if (ErrorUnionDefaults.Describes<TError2>(error)) return new(error.Data!, 3);
        if (ErrorUnionDefaults.Describes<TError3>(error)) return new(error.Data!, 4);
        if (ErrorUnionDefaults.Describes<TError4>(error)) return new(error.Data!, 5);
        if (ErrorUnionDefaults.Describes<TError5>(error)) return new(error.Data!, 6);

        return new(error, 255);
    }

    Result<T, TError1, TError2, TError3, TError4, TError5> IResultFailureSource<Result<T, TError1, TError2, TError3, TError4, TError5>>.CreateFailure(AppError error) => FromError(error);

    /// <inheritdoc />
    public override string ToString() {
        return _case switch {
            1 => $"Success({_value})",
            0 => $"Failure({ErrorUnionDefaults.Uninitialized})",
            _ => $"Failure({_error})"
        };
    }
}

/// <summary>
/// The result of a handler that declares 6 errors of its own: the success value <typeparamref name="T"/>, one of
/// the declared errors, or an <see cref="AppError"/> the pipeline or a called service answered with. A C# union: a
/// handler returns any case directly, and a caller's <c>switch</c> over the cases is exhaustive.
/// </summary>
/// <remarks>
/// <para>
/// Each declared error is a partial type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind.
/// The generator derives the operation's error contract from the cases, so the schema and the generated client
/// describe them. The pipeline carries this result as the handler returned it; <see cref="Error"/> describes a
/// declared error as an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error itself, which is what a
/// transport answers with. The <see cref="AppError"/> case stays open for what the handler does not own: validation,
/// authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError2">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError3">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError4">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError5">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError6">A declared error, a partial type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <example>
/// <code>
/// return amount &gt; limit ? new CreditLimitExceeded(limit) : new Response(invoiceId);
/// </code>
/// </example>
[Union]
public readonly struct Result<T, TError1, TError2, TError3, TError4, TError5, TError6> : Result<T, TError1, TError2, TError3, TError4, TError5, TError6>.IUnionMembers,
    IValueResult<Result<T, TError1, TError2, TError3, TError4, TError5, TError6>, T>, IResultFailureSource<Result<T, TError1, TError2, TError3, TError4, TError5, TError6>>
    where TError1 : IDeclaredError<TError1>
    where TError2 : IDeclaredError<TError2>
    where TError3 : IDeclaredError<TError3>
    where TError4 : IDeclaredError<TError4>
    where TError5 : IDeclaredError<TError5>
    where TError6 : IDeclaredError<TError6> {
    // 0: default (the uninitialized error), 1: the value, 2..: the declared errors in order, 255: an AppError.
    private readonly T _value;
    private readonly object? _error;
    private readonly byte _case;

    private Result(T value) {
        _value = value;
        _error = null;
        _case = 1;
    }

    private Result(object error, byte errorCase) {
        _value = default!;
        _error = error;
        _case = errorCase;
    }

    /// <summary>Whether the result holds the success value.</summary>
    public bool IsSuccess => _case == 1;

    /// <summary>The success value. Only valid when <see cref="IsSuccess"/> is <see langword="true"/>.</summary>
    public T Value => _value;

    /// <summary>
    /// The union members the compiler uses: one creation member per case, and the non-boxing access the patterns of a
    /// <c>switch</c> read. Kept on this interface so <see cref="Value"/> stays the success value, as on
    /// <see cref="Result{T}"/>.
    /// </summary>
    public interface IUnionMembers {
        /// <summary>Creates a successful result.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> Create(T value) => new(value);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError1"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> Create(TError1 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 2);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError2"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> Create(TError2 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 3);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError3"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> Create(TError3 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 4);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError4"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> Create(TError4 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 5);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError5"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> Create(TError5 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 6);

        /// <summary>Creates a result that failed with the declared error <typeparamref name="TError6"/>.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> Create(TError6 error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 7);

        /// <summary>Creates a result that failed with an error the handler does not declare as a case.</summary>
        public static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> Create(AppError error) => FromError(error);

        /// <summary>The case the result holds, boxed.</summary>
        object Value { get; }

        /// <summary>Always <see langword="true"/>: a result always holds a case.</summary>
        bool HasValue { get; }

        /// <summary>Gets the success value.</summary>
        bool TryGetValue(out T value);

        /// <summary>Gets the declared error <typeparamref name="TError1"/>.</summary>
        bool TryGetValue(out TError1 value);

        /// <summary>Gets the declared error <typeparamref name="TError2"/>.</summary>
        bool TryGetValue(out TError2 value);

        /// <summary>Gets the declared error <typeparamref name="TError3"/>.</summary>
        bool TryGetValue(out TError3 value);

        /// <summary>Gets the declared error <typeparamref name="TError4"/>.</summary>
        bool TryGetValue(out TError4 value);

        /// <summary>Gets the declared error <typeparamref name="TError5"/>.</summary>
        bool TryGetValue(out TError5 value);

        /// <summary>Gets the declared error <typeparamref name="TError6"/>.</summary>
        bool TryGetValue(out TError6 value);

        /// <summary>Gets the <see cref="AppError"/>, which a <c>default</c> result holds as well.</summary>
        bool TryGetValue(out AppError value);
    }

    object IUnionMembers.Value => _case switch {
        1 => _value!,
        0 => ErrorUnionDefaults.Uninitialized,
        _ => _error!
    };

    bool IUnionMembers.HasValue => true;

    bool IUnionMembers.TryGetValue(out T value) {
        value = _value;
        return _case == 1;
    }

    bool IUnionMembers.TryGetValue(out TError1 value) {
        if (_case == 2) {
            value = (TError1)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError2 value) {
        if (_case == 3) {
            value = (TError2)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError3 value) {
        if (_case == 4) {
            value = (TError3)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError4 value) {
        if (_case == 5) {
            value = (TError4)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError5 value) {
        if (_case == 6) {
            value = (TError5)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out TError6 value) {
        if (_case == 7) {
            value = (TError6)_error!;
            return true;
        }

        value = default!;
        return false;
    }

    bool IUnionMembers.TryGetValue(out AppError value) {
        switch (_case) {
            case 255:
                value = (AppError)_error!;
                return true;
            case 0:
                value = ErrorUnionDefaults.Uninitialized;
                return true;
            default:
                value = default!;
                return false;
        }
    }

    /// <summary>
    /// The failure as an <see cref="AppError"/>, which a pipeline stage and a transport read. A declared error is
    /// described at that moment, with its code, kind and message and itself as <see cref="AppError.Data"/>, so each
    /// read of a declared error builds a new <see cref="AppError"/>: a stage that needs it more than once keeps it.
    /// Only valid when <see cref="IsSuccess"/> is <see langword="false"/>.
    /// </summary>
    public AppError Error => ErrorUnionDefaults.Error<TError1, TError2, TError3, TError4, TError5, TError6>(_case, _error);

    /// <summary>Creates a successful result wrapping <paramref name="value"/>.</summary>
    public static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> Success(T value) => new(value);

    /// <summary>
    /// Creates a failed result from <paramref name="error"/>. An error that is exactly what a declared error of this
    /// result describes (that error as <see cref="AppError.Data"/>, with its code, kind and message) becomes that case
    /// again, so a failure forwarded from another handler or replayed from a store reaches a caller as its case. Any
    /// other error is the <see cref="AppError"/> case and is kept as it is: an error whose kind or message a stage
    /// changed is not turned back into the case, which would undo the change.
    /// </summary>
    public static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> Failure(AppError error) => FromError(error);

    private static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> FromError(AppError error) {
        System.ArgumentNullException.ThrowIfNull(error);
        if (ErrorUnionDefaults.Describes<TError1>(error)) return new(error.Data!, 2);
        if (ErrorUnionDefaults.Describes<TError2>(error)) return new(error.Data!, 3);
        if (ErrorUnionDefaults.Describes<TError3>(error)) return new(error.Data!, 4);
        if (ErrorUnionDefaults.Describes<TError4>(error)) return new(error.Data!, 5);
        if (ErrorUnionDefaults.Describes<TError5>(error)) return new(error.Data!, 6);
        if (ErrorUnionDefaults.Describes<TError6>(error)) return new(error.Data!, 7);

        return new(error, 255);
    }

    Result<T, TError1, TError2, TError3, TError4, TError5, TError6> IResultFailureSource<Result<T, TError1, TError2, TError3, TError4, TError5, TError6>>.CreateFailure(AppError error) => FromError(error);

    /// <inheritdoc />
    public override string ToString() {
        return _case switch {
            1 => $"Success({_value})",
            0 => $"Failure({ErrorUnionDefaults.Uninitialized})",
            _ => $"Failure({_error})"
        };
    }
}
