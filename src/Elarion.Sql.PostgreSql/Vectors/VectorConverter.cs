#pragma warning disable NPG9001 // Npgsql's extension interface, marked experimental: ADR-0319 says why it is used here.
using Npgsql.Internal;

namespace Elarion.Sql.PostgreSql.Vectors;

/// <summary>
/// Reads and writes a <c>float[]</c> as pgvector sends its two types: the number of dimensions, a reserved field, and one
/// number per dimension, of four bytes in a <c>vector</c> and of two in a <c>halfvec</c>.
/// </summary>
/// <param name="half">Whether the numbers have half precision, <c>halfvec</c>.</param>
internal sealed class VectorConverter(bool half) : PgStreamingConverter<float[]> {
    private const int HeaderSize = 2 * sizeof(short);

    private int NumberSize => half ? sizeof(short) : sizeof(float);

    /// <inheritdoc />
    protected override Size BindValue(in BindContext context, float[] value, ref object? writeState) {
        return HeaderSize + value.Length * NumberSize;
    }

    /// <inheritdoc />
    public override float[] Read(PgReader reader) {
        if (reader.ShouldBuffer(HeaderSize)) reader.Buffer(HeaderSize);
        var numbers = ReadHeader(reader);
        for (var i = 0; i < numbers.Length; i++) {
            if (reader.ShouldBuffer(NumberSize)) reader.Buffer(NumberSize);
            numbers[i] = ReadNumber(reader);
        }

        return numbers;
    }

    /// <inheritdoc />
    public override async ValueTask<float[]> ReadAsync(PgReader reader, CancellationToken cancellationToken = default) {
        if (reader.ShouldBuffer(HeaderSize))
            await reader.BufferAsync(HeaderSize, cancellationToken).ConfigureAwait(false);
        var numbers = ReadHeader(reader);
        for (var i = 0; i < numbers.Length; i++) {
            if (reader.ShouldBuffer(NumberSize))
                await reader.BufferAsync(NumberSize, cancellationToken).ConfigureAwait(false);
            numbers[i] = ReadNumber(reader);
        }

        return numbers;
    }

    /// <inheritdoc />
    public override void Write(PgWriter writer, float[] value) {
        if (writer.ShouldFlush(HeaderSize)) writer.Flush();
        WriteHeader(writer, value);
        foreach (var number in value) {
            if (writer.ShouldFlush(NumberSize)) writer.Flush();
            WriteNumber(writer, number);
        }
    }

    /// <inheritdoc />
    public override async ValueTask WriteAsync(
        PgWriter writer, float[] value, CancellationToken cancellationToken = default) {
        if (writer.ShouldFlush(HeaderSize)) await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        WriteHeader(writer, value);
        foreach (var number in value) {
            if (writer.ShouldFlush(NumberSize)) await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            WriteNumber(writer, number);
        }
    }

    private static float[] ReadHeader(PgReader reader) {
        var dimensions = reader.ReadUInt16();
        _ = reader.ReadUInt16();
        return new float[dimensions];
    }

    // How many dimensions a column takes, and that a number is finite, is the server's to refuse.
    private static void WriteHeader(PgWriter writer, float[] value) {
        writer.WriteUInt16((ushort)value.Length);
        writer.WriteUInt16(0);
    }

    private float ReadNumber(PgReader reader) {
        return half ? (float)BitConverter.UInt16BitsToHalf(reader.ReadUInt16()) : reader.ReadFloat();
    }

    private void WriteNumber(PgWriter writer, float number) {
        if (half) writer.WriteUInt16(BitConverter.HalfToUInt16Bits((Half)number));
        else writer.WriteFloat(number);
    }
}
