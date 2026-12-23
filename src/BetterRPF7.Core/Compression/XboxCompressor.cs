using System.Diagnostics;

namespace BetterRPF7.Core.Compression;

/// <summary>
/// Xbox 360 LZX *encoder*. GTAConverter does this with Microsoft's xcompress.dll (XMemCompress, LZX, 64 KB window,
/// 256 KB partitions) through a 32-bit helper process: <c>LzxEncoderHelper.exe &lt;in&gt; &lt;out&gt;</c>; when it is missing or fails the managed <see cref="LzxEncoder"/> is used. The helper
/// output is the raw XMem chunk stream, byte-identical to what Rockstar shipped, and is exactly what
/// <see cref="Decompressor.XMem"/> reads. This class launches that same helper.
/// </summary>
public static class XboxCompressor
{
    /// <summary>Full path of LzxEncoderHelper.exe (xcompress.dll must sit next to it). Set at startup by the app.</summary>
    public static string? HelperPath { get; set; }

    /// <summary>Replace to plug another encoder (also used by tests).</summary>
    public static Func<byte[], byte[]?>? Override { get; set; }

    public static bool Available => true;   // the managed encoder is always there

    /// <summary>Returns the XMem/LZX stream, or null when no encoder is available or it failed.</summary>
    public static byte[]? TryCompress(byte[] data)
    {
        if (Override != null) return Override(data);
        if (data.Length == 0) return null;
        // 1. xcompress through the helper (byte-identical to Rockstar's streams), 2. managed encoder: never fails.
        var viaHelper = HelperPath != null && File.Exists(HelperPath) ? TryHelper(data) : null;
        if (viaHelper != null) return viaHelper;
        try { return LzxEncoder.Encode(data); } catch { return null; }
    }

    private static byte[]? TryHelper(byte[] data)
    {

        string dir = Path.Combine(Path.GetTempPath(), "BetterRPF7", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string inp = Path.Combine(dir, "in.bin"), outp = Path.Combine(dir, "out.lzx");
        try
        {
            File.WriteAllBytes(inp, data);
            var psi = new ProcessStartInfo(HelperPath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(HelperPath))!
            };
            psi.ArgumentList.Add(inp); psi.ArgumentList.Add(outp);
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            if (p.ExitCode != 0 || !File.Exists(outp)) return null;
            return File.ReadAllBytes(outp);
        }
        catch { return null; }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
