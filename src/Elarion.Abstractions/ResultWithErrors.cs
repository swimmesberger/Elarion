using System.Runtime.CompilerServices;

namespace Elarion.Abstractions;

/// <summary>The sentinel a <c>default</c>-initialized result with declared errors holds.</summary>
internal static class ErrorUnionDefaults {
    public static readonly AppError Uninitialized = new() {
        Kind = ErrorKind.Internal,
        Message = "Uninitialized result: the result was default-initialized instead of being created from a value or an error."
    };
}

/// <summary>
/// The result of a handler that declares its own error: the success value <typeparamref name="T"/>, the declared
/// error <typeparamref name="TError1"/>, or an <see cref="AppError"/> the pipeline or a called service answered
/// with. A C# union: a handler returns any of the three directly, and a caller's <c>switch</c> over the cases is
/// exhaustive.
/// </summary>
/// <remarks>
/// <para>
/// Each declared error is a type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind. The
/// generator derives the operation's error contract from the cases, so the schema and the generated client describe
/// them, and converts a declared error into an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error
/// itself before the pipeline and the transports see it. The <see cref="AppError"/> case stays open for what the
/// handler does not own: validation, authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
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
public readonly struct Result<T, TError1> : Result<T, TError1>.IUnionMembers, IResultLike {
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
        public static Result<T, TError1> Create(AppError error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 255);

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
/// Each declared error is a type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind. The
/// generator derives the operation's error contract from the cases, so the schema and the generated client describe
/// them, and converts a declared error into an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error
/// itself before the pipeline and the transports see it. The <see cref="AppError"/> case stays open for what the
/// handler does not own: validation, authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError2">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <example>
/// <code>
/// return amount &gt; limit ? new CreditLimitExceeded(limit) : new Response(invoiceId);
/// </code>
/// </example>
[Union]
public readonly struct Result<T, TError1, TError2> : Result<T, TError1, TError2>.IUnionMembers, IResultLike {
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
        public static Result<T, TError1, TError2> Create(AppError error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 255);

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
/// Each declared error is a type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind. The
/// generator derives the operation's error contract from the cases, so the schema and the generated client describe
/// them, and converts a declared error into an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error
/// itself before the pipeline and the transports see it. The <see cref="AppError"/> case stays open for what the
/// handler does not own: validation, authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError2">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError3">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <example>
/// <code>
/// return amount &gt; limit ? new CreditLimitExceeded(limit) : new Response(invoiceId);
/// </code>
/// </example>
[Union]
public readonly struct Result<T, TError1, TError2, TError3> : Result<T, TError1, TError2, TError3>.IUnionMembers, IResultLike {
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
        public static Result<T, TError1, TError2, TError3> Create(AppError error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 255);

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
/// Each declared error is a type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind. The
/// generator derives the operation's error contract from the cases, so the schema and the generated client describe
/// them, and converts a declared error into an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error
/// itself before the pipeline and the transports see it. The <see cref="AppError"/> case stays open for what the
/// handler does not own: validation, authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError2">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError3">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError4">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <example>
/// <code>
/// return amount &gt; limit ? new CreditLimitExceeded(limit) : new Response(invoiceId);
/// </code>
/// </example>
[Union]
public readonly struct Result<T, TError1, TError2, TError3, TError4> : Result<T, TError1, TError2, TError3, TError4>.IUnionMembers, IResultLike {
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
        public static Result<T, TError1, TError2, TError3, TError4> Create(AppError error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 255);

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
/// Each declared error is a type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind. The
/// generator derives the operation's error contract from the cases, so the schema and the generated client describe
/// them, and converts a declared error into an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error
/// itself before the pipeline and the transports see it. The <see cref="AppError"/> case stays open for what the
/// handler does not own: validation, authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError2">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError3">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError4">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError5">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <example>
/// <code>
/// return amount &gt; limit ? new CreditLimitExceeded(limit) : new Response(invoiceId);
/// </code>
/// </example>
[Union]
public readonly struct Result<T, TError1, TError2, TError3, TError4, TError5> : Result<T, TError1, TError2, TError3, TError4, TError5>.IUnionMembers, IResultLike {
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
        public static Result<T, TError1, TError2, TError3, TError4, TError5> Create(AppError error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 255);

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
/// Each declared error is a type marked <see cref="DeclaredErrorAttribute"/>, which names its code and kind. The
/// generator derives the operation's error contract from the cases, so the schema and the generated client describe
/// them, and converts a declared error into an <see cref="AppError"/> whose <see cref="AppError.Data"/> is the error
/// itself before the pipeline and the transports see it. The <see cref="AppError"/> case stays open for what the
/// handler does not own: validation, authorization, concurrency answers, and errors forwarded from a service.
/// </para>
/// <para>
/// A <c>default</c> value holds an internal <see cref="AppError"/>, so a switch never meets <see langword="null"/>.
/// </para>
/// </remarks>
/// <typeparam name="T">The success value.</typeparam>
/// <typeparam name="TError1">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError2">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError3">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError4">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError5">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <typeparam name="TError6">A declared error, a type marked <see cref="DeclaredErrorAttribute"/>.</typeparam>
/// <example>
/// <code>
/// return amount &gt; limit ? new CreditLimitExceeded(limit) : new Response(invoiceId);
/// </code>
/// </example>
[Union]
public readonly struct Result<T, TError1, TError2, TError3, TError4, TError5, TError6> : Result<T, TError1, TError2, TError3, TError4, TError5, TError6>.IUnionMembers, IResultLike {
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
        public static Result<T, TError1, TError2, TError3, TError4, TError5, TError6> Create(AppError error) => new(error ?? throw new System.ArgumentNullException(nameof(error)), 255);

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

    /// <inheritdoc />
    public override string ToString() {
        return _case switch {
            1 => $"Success({_value})",
            0 => $"Failure({ErrorUnionDefaults.Uninitialized})",
            _ => $"Failure({_error})"
        };
    }
}
