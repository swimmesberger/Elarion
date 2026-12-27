using System.ComponentModel;

namespace Elarion.Sql;

/// <summary>
/// The rows a write of many rows reads one after the other, from a sequence or from an asynchronous stream, so that a
/// generated writer has one body for both. Application code passes its rows to <c>CopyInAsync</c>,
/// <c>InsertManyAsync</c> or <c>UpsertManyAsync</c>, never this type.
/// </summary>
/// <typeparam name="T">The row.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlRowSource<T> : IAsyncDisposable {
    private readonly IEnumerator<T>? _rows;
    private readonly IAsyncEnumerator<T>? _stream;
    private bool _onFirst;

    /// <summary>The rows of a sequence; reading them never suspends.</summary>
    /// <param name="rows">The sequence.</param>
    public SqlRowSource(IEnumerable<T> rows) {
        ArgumentNullException.ThrowIfNull(rows);
        _rows = rows.GetEnumerator();
    }

    private SqlRowSource(IAsyncEnumerator<T> stream) {
        _stream = stream;
        _onFirst = true;
    }

    /// <summary>
    /// The rows of a stream, whose first row is awaited here: <see langword="null"/> when it yields none, so the caller
    /// asks for a connection only once there is something to write.
    /// </summary>
    internal static async ValueTask<SqlRowSource<T>?> OpenAsync(IAsyncEnumerable<T> rows, CancellationToken cancellationToken) {
        var stream = rows.GetAsyncEnumerator(cancellationToken);
        var opened = false;
        try {
            opened = await stream.MoveNextAsync().ConfigureAwait(false);
            return opened ? new SqlRowSource<T>(stream) : null;
        }
        finally {
            if (!opened) await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The row the last <see cref="MoveNextAsync"/> moved to.</summary>
    public T Current => _rows is not null ? _rows.Current : _stream!.Current;

    /// <summary>Moves to the next row; <see langword="false"/> when there is none.</summary>
    public ValueTask<bool> MoveNextAsync() {
        if (_rows is not null) return new ValueTask<bool>(_rows.MoveNext());
        if (!_onFirst) return _stream!.MoveNextAsync();

        // The first row was awaited when the stream was opened.
        _onFirst = false;
        return new ValueTask<bool>(true);
    }

    /// <summary>Disposes the enumerator.</summary>
    public ValueTask DisposeAsync() {
        if (_stream is not null) return _stream.DisposeAsync();

        _rows!.Dispose();
        return default;
    }
}
