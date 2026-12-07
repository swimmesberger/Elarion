using System.ComponentModel;
using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Pipeline;

/// <summary>
/// The exclusive stage of the handler pipeline (ADR-0156): takes the advisory locks a command names with
/// <see cref="ExclusiveAttribute"/> in the command's unit of work, before the handler runs, so commands that name the
/// same scope and key run one after another.
/// </summary>
/// <remarks>
/// <para>
/// The generator attaches it to a command with <c>[Exclusive]</c>, directly inside the stage that owns the command's
/// unit of work (the transaction stage, or the idempotency stage of an <c>[Idempotent]</c> command), so the lock is the
/// first statement of the transaction and is taken again when an aborted transaction runs again. The keys come from a
/// generated function over the request, ordered and without duplicates.
/// </para>
/// <para>
/// Under the transaction stage the wait is bounded by the transaction's lock timeout, which that stage set. Under the
/// idempotency stage, whose claim leaves the database's own setting behind, the generator passes the declared or the
/// host's lock timeout, which bounds this wait only. A wait past it fails as <c>concurrency.locked</c>, which the owner
/// of the unit of work answers (ADR-0138).
/// </para>
/// </remarks>
public sealed class ExclusiveDecorator<TRequest, TResponse> : IHandler<TRequest, TResponse> {
    private readonly IHandler<TRequest, TResponse> _inner;
    private readonly IUnitOfWork _unitOfWork;
    private readonly Func<TRequest, IReadOnlyList<string>> _keys;
    private readonly TimeSpan? _lockTimeout;

    /// <summary>Creates the stage.</summary>
    /// <param name="inner">The rest of the pipeline.</param>
    /// <param name="unitOfWork">The scope's unit of work; <see langword="null"/> when the host registers none, which is refused.</param>
    /// <param name="keys">The texts of the keys of one request (<c>scope:key</c>), ordered and without duplicates.</param>
    /// <param name="lockTimeout">How long to wait for the locks; <see langword="null"/> for the transaction's own.</param>
    /// <exception cref="InvalidOperationException">The host registers no unit of work: the command could not exclude.</exception>
    public ExclusiveDecorator(
        IHandler<TRequest, TResponse> inner,
        IUnitOfWork? unitOfWork,
        Func<TRequest, IReadOnlyList<string>> keys,
        TimeSpan? lockTimeout = null) {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(keys);
        _inner = inner;
        _unitOfWork = unitOfWork ?? throw new InvalidOperationException(
            $"The command '{typeof(TRequest).FullName}' declares [Exclusive], but the host registers no unit of work, so " +
            "it would run without a transaction and exclude nothing. Register a database for the SQL session " +
            "(AddElarionPostgreSql, AddElarionSqlite).");
        _keys = keys;
        _lockTimeout = lockTimeout;
    }

    /// <inheritdoc />
    public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        await _unitOfWork.AdvisoryLockAsync(_keys(request), _lockTimeout, ct).ConfigureAwait(false);
        return await _inner.HandleAsync(request, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// The key texts of an exclusive command, for the function the generator writes per command (ADR-0156): each key as
/// text, and the set in one stable order.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ExclusiveLocks {
    /// <summary>A string key as it is.</summary>
    /// <exception cref="InvalidOperationException">The value is <see langword="null"/>: there is nothing to exclude on.</exception>
    public static string Key(string? value, string member) {
        return value ?? throw new InvalidOperationException(
            $"The exclusive key member '{member}' of the request is null; a key member must have a value.");
    }

    /// <summary>A <see cref="Guid"/> key in its <c>D</c> format.</summary>
    public static string Key(Guid value) {
        return value.ToString("D");
    }

    /// <summary>A signed integral key, or an enum's underlying value, in invariant digits.</summary>
    public static string Key(long value) {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>An unsigned integral key, or an enum's underlying value, in invariant digits.</summary>
    public static string Key(ulong value) {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Orders <paramref name="keys"/> by ordinal comparison and removes duplicates, in place.</summary>
    public static IReadOnlyList<string> Order(string[] keys) {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Length < 2) return keys;

        Array.Sort(keys, StringComparer.Ordinal);
        var distinct = 1;
        for (var i = 1; i < keys.Length; i++)
            if (!string.Equals(keys[i], keys[distinct - 1], StringComparison.Ordinal))
                keys[distinct++] = keys[i];

        return distinct == keys.Length ? keys : keys[..distinct];
    }
}
