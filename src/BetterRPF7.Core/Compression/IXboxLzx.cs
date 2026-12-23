using System.Runtime.InteropServices;

namespace BetterRPF7.Core.Compression;

/// <summary>Raw LZX frame decoder used for Xbox 360 (XMemCompress) payloads, window = 2^16.</summary>
public interface ILzxFrameDecoder : IDisposable
{
    /// <summary>Decodes one compressed frame into <paramref name="dst"/>[0..dstSize).</summary>
    void DecodeFrame(byte[] src, int srcSize, byte[] dst, int dstSize);
}

/// <summary>
/// Native bridge to lzx.dll built from LibertyV's lzx project (see native/lzx). Exports:
/// LZXinit(int windowBits), LZXdecompress(state, src, dst, srcSize, dstSize), LZXteardown(state).
/// A managed decoder can replace this by implementing <see cref="ILzxFrameDecoder"/>.
/// </summary>
public sealed class NativeLzxDecoder : ILzxFrameDecoder
{
    [DllImport("lzx", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr LZXinit(int windowSize);
    [DllImport("lzx", CallingConvention = CallingConvention.Cdecl)] private static extern int LZXdecompress(IntPtr s, byte[] src, byte[] dst, int srcSize, int dstSize);
    [DllImport("lzx", CallingConvention = CallingConvention.Cdecl)] private static extern int LZXteardown(IntPtr s);

    private IntPtr _state;

    public NativeLzxDecoder(int windowBits = 16)
    {
        _state = LZXinit(windowBits);
        if (_state == IntPtr.Zero) throw new InvalidOperationException("LZXinit failed");
    }

    public void DecodeFrame(byte[] src, int srcSize, byte[] dst, int dstSize)
    {
        if (LZXdecompress(_state, src, dst, srcSize, dstSize) != 0)
            throw new InvalidDataException("LZX frame decode failed");
    }

    public void Dispose()
    {
        if (_state != IntPtr.Zero) { LZXteardown(_state); _state = IntPtr.Zero; }
    }
}
