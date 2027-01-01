using System;
using System.Buffers;
using System.IO;
using Lidgren.Network;
using Robust.Shared.Utility;

namespace Robust.Shared.Network;

internal readonly struct ZStdPayload : IDisposable
{
    public readonly int UncompressedLength;
    public readonly int CompressedLength;
    private readonly byte[] _buffer;

    // Pirate: a PVS worker can lend us its own scratch buffer.
    private readonly bool _rented;

    private ZStdPayload(byte[] buffer, int uncompressedLength, int compressedLength, bool rented = false)
    {
        _buffer = buffer;
        _rented = rented;
        UncompressedLength = uncompressedLength;
        CompressedLength = compressedLength;
    }

    public bool IsCompressed => CompressedLength > 0;

    public ReadOnlySpan<byte> Data => _buffer.AsSpan(0, IsCompressed ? CompressedLength : UncompressedLength);

    public int EncodedSize => VariableInt32Size(UncompressedLength) + VariableInt32Size(CompressedLength) + Data.Length;

    public static ZStdPayload Create(MemoryStream stream, ZStdCompressionContext ctx, int threshold, byte[]? scratch = null)
    {
        var length = (int) stream.Length;
        if (length <= threshold)
            return new ZStdPayload(stream.GetBuffer(), length, 0);

        var bound = ZStd.CompressBound(length);
        var buffer = scratch != null && scratch.Length >= bound ? scratch : ArrayPool<byte>.Shared.Rent(bound);
        var rented = buffer != scratch;
        try
        {
            var compressedLength = ctx.Compress2(buffer, stream.AsSpan());
            return new ZStdPayload(buffer, length, compressedLength, rented);
        }
        catch
        {
            if (rented)
                ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    public void WriteTo(NetOutgoingMessage buffer)
    {
        buffer.WriteVariableInt32(UncompressedLength);
        buffer.WriteVariableInt32(CompressedLength);
        buffer.Write(Data);
    }

    public void Dispose()
    {
        if (_rented)
            ArrayPool<byte>.Shared.Return(_buffer);
    }

    private static int VariableInt32Size(int value)
    {
        // Look at NetSerializer if you want to understand the zigzag.
        var zigzag = (uint) ((value << 1) ^ (value >> 31));
        var size = 1;

        while (zigzag >= 0x80)
        {
            zigzag >>= 7;
            size++;
        }

        return size;
    }
}
