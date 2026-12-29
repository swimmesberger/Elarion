using System.Buffers;

namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>The bytes of one body, in a buffer of the pool that it gives back when it is disposed.</summary>
internal sealed class WebhookBytes : IDisposable {
    private const int FirstSize = 16 * 1024;

    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(FirstSize);
    private int _length;

    /// <summary>What was read; valid until this is disposed.</summary>
    public ReadOnlyMemory<byte> Written => _buffer.AsMemory(0, _length);

    /// <summary>Reads to the end, or stops behind <paramref name="limit"/> and answers false.</summary>
    public async Task<bool> ReadAsync(Stream body, int limit, CancellationToken ct) {
        while (true) {
            if (_length == _buffer.Length) {
                var larger = ArrayPool<byte>.Shared.Rent(2 * _buffer.Length);
                _buffer.AsSpan(0, _length).CopyTo(larger);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = larger;
            }

            var read = await body.ReadAsync(_buffer.AsMemory(_length), ct).ConfigureAwait(false);
            if (read == 0) return true;

            _length += read;
            if (_length > limit) return false;
        }
    }

    /// <inheritdoc />
    public void Dispose() {
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
        _length = 0;
    }
}
