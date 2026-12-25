using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// One statement of a <see cref="SqlBatch"/>, without the type of its answer: what <see cref="SqlBatch.Failed"/> is, to
/// compare with the result a call answered or to log.
/// </summary>
public abstract class SqlBatchResult {
    private protected SqlBatchResult(SqlBatch batch, ISqlBatchStatement statement, int position) {
        Batch = batch;
        Statement = statement;
        Position = position;
    }

    /// <summary>The statement's place in the batch, counted from 1.</summary>
    public int Position { get; }

    internal ISqlBatchStatement Statement { get; }

    /// <summary>Whether the statement was added to read rows; <see langword="false"/> when its answer is the rows it changed, or nothing.</summary>
    internal abstract bool ReadsRows { get; }

    private protected SqlBatch Batch { get; }

    /// <summary>
    /// The statement's place and its SQL with placeholders, never the bound values, so a log or an error cannot leak
    /// them.
    /// </summary>
    public override string ToString() {
        return $"statement {Position} of the batch: {Statement.Text}";
    }

    /// <summary>Reads the statement's answer from the result the reader stands on.</summary>
    internal abstract ValueTask ReadAsync(DbDataReader reader, CancellationToken cancellationToken);
}

/// <summary>The answer of one statement of a <see cref="SqlBatch"/>, there once the batch has run.</summary>
/// <typeparam name="T">The type the statement was asked to answer.</typeparam>
public sealed class SqlBatchResult<T> : SqlBatchResult {
    private readonly Func<DbDataReader, CancellationToken, ValueTask<T>>? _read;
    private T _value = default!;

    internal SqlBatchResult(
        SqlBatch batch, ISqlBatchStatement statement, int position, Func<DbDataReader, CancellationToken, ValueTask<T>>? read)
        : base(batch, statement, position) {
        _read = read;
    }

    /// <summary>What the same statement would have answered on the session.</summary>
    /// <exception cref="InvalidOperationException">
    /// The batch has not run, or it failed; then the message names the statement that failed and the inner exception is
    /// the error.
    /// </exception>
    public T Value {
        get {
            Batch.ThrowUnlessCompleted();
            return _value;
        }
    }

    internal override bool ReadsRows => _read is not null;

    internal override async ValueTask ReadAsync(DbDataReader reader, CancellationToken cancellationToken) {
        _value = await _read!(reader, cancellationToken).ConfigureAwait(false);
    }

    internal void SetValue(T value) {
        _value = value;
    }
}
