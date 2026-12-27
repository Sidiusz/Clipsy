using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Runtime.Intrinsics;

namespace Clipsy.Services;

internal static class ScreenshotPng
{
    private readonly record struct Strip(byte[] Data, int Offset, int Count, uint Adler, int RawLength);

    internal static byte[] Encode(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < checked(width * height * 4))
            throw new ArgumentException("Invalid screenshot dimensions.");
        int stride = checked(width * 3 + 1);
        int workers = Math.Clamp(Environment.ProcessorCount * 3 / 4, 1, 24);
        int count = Math.Clamp(stride * height / 262144, 1, Math.Min(2 * workers, height));
        var strips = new Strip[count];
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = workers }, index =>
        {
            int y = (int)((long)index * height / count);
            int end = (int)((long)(index + 1) * height / count);
            strips[index] = Compress(bgra, width, y, end - y, index == 0, index == count - 1);
        });

        int payload = checked(strips.Sum(s => s.Count) + 4);
        var png = GC.AllocateUninitializedArray<byte>(checked(payload + 57));
        png[0] = 0x89;
        "PNG\r\n\u001a\n"u8.CopyTo(png.AsSpan(1));
        var header = png.AsSpan(16, 13);
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        header[9] = 2; // RGB, ignoring the capture buffer's alpha.
        header[10..].Clear();
        FinishChunk(png.AsSpan(8), "IHDR"u8, 13);

        int pos = 41;
        const long mod = 65521;
        long a = 1, b = 0;
        foreach (var strip in strips)
        {
            strip.Data.AsSpan(strip.Offset, strip.Count).CopyTo(png.AsSpan(pos));
            pos += strip.Count;
            // Concatenating strips adds the preceding running sum to every byte of the next strip.
            b = (b + (strip.Adler >> 16) + strip.RawLength * (a + mod - 1)) % mod;
            a = (a + (strip.Adler & 65535) + mod - 1) % mod;
        }
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(pos), (uint)((b << 16) | a));
        FinishChunk(png.AsSpan(33), "IDAT"u8, payload);
        FinishChunk(png.AsSpan(pos + 8), "IEND"u8, 0);
        return png;
    }

    private static void FinishChunk(Span<byte> target, ReadOnlySpan<byte> type, int length)
    {
        BinaryPrimitives.WriteInt32BigEndian(target, length);
        type.CopyTo(target[4..]);
        BinaryPrimitives.WriteUInt32BigEndian(target[(8 + length)..], Crc32.HashToUInt32(target.Slice(4, 4 + length)));
    }

    private static Strip Compress(byte[] bgra, int width, int y, int rows, bool first, bool last)
    {
        int stride = width * 3 + 1;
        int length = stride * rows;
        var raw = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            for (int row = 0; row < rows; ++row)
                Filter(bgra.AsSpan((row + y) * width * 4, width * 4), raw.AsSpan(row * stride, stride));
            using var stream = new MemoryStream(length / 2);
            int boundary = 0;
            using (var z = new ZLibStream(stream, CompressionLevel.Fastest, true))
            {
                z.Write(raw, 0, length);
                if (!last)
                {
                    // Sync flush leaves a byte-aligned, non-final deflate block. Only the
                    // last strip contributes the final block, only the first the zlib header.
                    z.Flush();
                    boundary = (int)stream.Length;
                }
            }
            var data = stream.GetBuffer();
            int trailer = (int)stream.Length - 4;
            if (!last && (boundary < 6 || BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(boundary - 4)) != 0xffff))
                throw new InvalidDataException("Unexpected zlib flush boundary.");
            int offset = first ? 0 : 2;
            return new Strip(data, offset, (last ? trailer : boundary) - offset,
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(trailer)), length);
        }
        finally { ArrayPool<byte>.Shared.Return(raw, clearArray: true); }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void Filter(ReadOnlySpan<byte> src, Span<byte> dest)
    {
        dest[0] = 1; // PNG Sub: deltas from the previous pixel, independently decodable rows.
        dest[1] = src[2]; dest[2] = src[1]; dest[3] = src[0];
        int i = 4, j = 4;
        if (Vector128.IsHardwareAccelerated)
        {
            var rgb = Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 255, 255, 255, 255);
            for (; j <= dest.Length - 16; i += 16, j += 12)
            {
                var delta = Vector128.Create(src.Slice(i, 16)) - Vector128.Create(src.Slice(i - 4, 16));
                // The next group or scalar tail overwrites the four padding bytes.
                Vector128.Shuffle(delta, rgb).CopyTo(dest[j..]);
            }
        }
        for (; i < src.Length; i += 4)
        {
            dest[j++] = (byte)(src[i + 2] - src[i - 2]);
            dest[j++] = (byte)(src[i + 1] - src[i - 3]);
            dest[j++] = (byte)(src[i] - src[i - 4]);
        }
    }
}
