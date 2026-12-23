using System.IO.Compression;

namespace BetterRPF7.Core.Compression;

public static class Decompressor
{
    /// <summary>Factory for the Xbox LZX engine; replace to plug a managed decoder.</summary>
    public static Func<ILzxFrameDecoder> LzxFactory { get; set; } = () => new NativeLzxDecoder(16);

    public static byte[] DeflateCompress(byte[] src)
    {
        using var ms = new MemoryStream();
        using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, true)) ds.Write(src, 0, src.Length);
        return ms.ToArray();
    }

    /// <summary>PS3 / PC: raw deflate. <paramref name="expectedSize"/> is used to pre-size the buffer.</summary>
    public static byte[] Deflate(byte[] src, int offset, int count, int expectedSize)
    {
        using var ms = new MemoryStream(src, offset, count);
        using var ds = new DeflateStream(ms, CompressionMode.Decompress);
        using var outMs = new MemoryStream(expectedSize > 0 ? expectedSize : 0);
        ds.CopyTo(outMs);
        return outMs.ToArray();
    }

    /// <summary>
    /// Xbox 360 XMemCompress framing: repeated chunks of
    ///   [u16 BE inSize]                       -> output is 0x8000 bytes
    ///   [0xFF][u16 BE outSize][u16 BE inSize] -> explicit output size
    /// terminated by inSize == 0. Each chunk is one LZX frame sharing the decoder state.
    /// </summary>
    public static byte[] XMem(byte[] src, int offset, int count, int expectedSize)
    {
        using var lzx = LzxFactory();
        var result = new MemoryStream(expectedSize > 0 ? expectedSize : count * 3);
        var outBuf = new byte[0x8000];
        var inBuf = new byte[0x8100];
        int p = offset, end = offset + count;

        while (p < end)
        {
            int first = src[p++];
            int outSize, inSize;
            if (first == 0xFF)
            {
                if (p + 4 > end) throw new InvalidDataException("Truncated XMem chunk header");
                outSize = (src[p] << 8) | src[p + 1];
                inSize = (src[p + 2] << 8) | src[p + 3];
                p += 4;
            }
            else
            {
                if (p >= end) break;
                inSize = (first << 8) | src[p++];
                if (inSize == 0) break;
                outSize = 0x8000;
            }
            if (inSize > end - p) throw new InvalidDataException("XMem chunk exceeds input");
            if (inSize > inBuf.Length) inBuf = new byte[inSize];
            if (outSize > outBuf.Length) outBuf = new byte[outSize];
            Buffer.BlockCopy(src, p, inBuf, 0, inSize);
            p += inSize;
            lzx.DecodeFrame(inBuf, inSize, outBuf, outSize);
            result.Write(outBuf, 0, outSize);
        }
        return result.ToArray();
    }
}
