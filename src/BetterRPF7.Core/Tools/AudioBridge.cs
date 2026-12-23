using BetterRPF7.Core.Model;

namespace BetterRPF7.Core.Tools;

/// <summary>vgmstream-cli wrapper: decodes game audio (AWC/XMA/ADPCM/MSADPCM/...) to WAV for playback.</summary>
public sealed class VgmstreamBridge
{
    public string ExePath { get; }
    public VgmstreamBridge(string exePath) => ExePath = exePath;

    public Task<ToolResult> ToWavAsync(string input, string outputWav, int? subsong = null, CancellationToken ct = default)
    {
        var a = new List<string> { "-o", outputWav };
        if (subsong is int s) { a.Add("-s"); a.Add(s.ToString()); }
        a.Add(input);
        return ExternalTool.RunAsync(ExePath, a, ct: ct);
    }

    /// <summary>Metadata (stream count, channels, sample rate) as text.</summary>
    public Task<ToolResult> InfoAsync(string input, CancellationToken ct = default) =>
        ExternalTool.RunAsync(ExePath, new[] { "-m", input }, ct: ct);
}

/// <summary>
/// xma2encode.exe (Xbox 360 XDK) wrapper. Options below were read from the tool's own usage text:
///   xma2encode &lt;pcm.wav&gt; /TargetFile &lt;out.xma&gt; /BlockSize &lt;Kb&gt; /Quality &lt;n&gt; /UseLoopPoints
///   xma2encode &lt;in.xma&gt; /DecodeToPCM &lt;out.wav&gt;
/// </summary>
public sealed class Xma2EncodeBridge
{
    public string ExePath { get; }
    public Xma2EncodeBridge(string exePath) => ExePath = exePath;

    /// <param name="quality">1..100 (the tool's default is used when null)</param>
    public Task<ToolResult> WavToXmaAsync(string inputWav, string outputXma, int blockSizeKb = 32, int? quality = 85, CancellationToken ct = default)
    {
        var a = new List<string> { inputWav, "/TargetFile", outputXma, "/BlockSize", blockSizeKb.ToString(), "/UseLoopPoints" };   // UseLoopPoints: do not loop the whole file
        if (quality is int q) { a.Add("/Quality"); a.Add(q.ToString()); }
        return ExternalTool.RunAsync(ExePath, a, ct: ct);
    }

    public Task<ToolResult> XmaToWavAsync(string inputXma, string outputWav, CancellationToken ct = default) =>
        ExternalTool.RunAsync(ExePath, new[] { inputXma, "/DecodeToPCM", outputWav }, ct: ct);
}

/// <summary>ffmpeg wrapper: anything -> mono MP3 (PS3) or mono 16-bit WAV (input of xma2encode / PC).</summary>
public sealed class FfmpegBridge
{
    public string ExePath { get; }
    public FfmpegBridge(string exePath) => ExePath = exePath;

    public Task<ToolResult> ToMonoMp3Async(string input, string outputMp3, int kbps = 96, CancellationToken ct = default) =>
        ExternalTool.RunAsync(ExePath, new[] { "-y", "-i", input, "-vn", "-ac", "1", "-codec:a", "libmp3lame", "-b:a", kbps + "k", "-write_xing", "0", "-id3v2_version", "0", outputMp3 }, ct: ct);

    /// <summary>Any audio to 16-bit PCM WAV keeping all its channels (so they can be split and encoded one by one).</summary>
    public Task<ToolResult> ToPcmWavKeepChannelsAsync(string input, string outputWav, int? sampleRate = null, CancellationToken ct = default)
    {
        var a = new List<string> { "-y", "-i", input, "-vn", "-c:a", "pcm_s16le" };
        if (sampleRate is int r) { a.Add("-ar"); a.Add(r.ToString()); }
        a.Add(outputWav);
        return ExternalTool.RunAsync(ExePath, a, ct: ct);
    }

    public Task<ToolResult> ToMonoWavAsync(string input, string outputWav, int? sampleRate = null, CancellationToken ct = default)
    {
        var a = new List<string> { "-y", "-i", input, "-vn", "-ac", "1", "-c:a", "pcm_s16le" };
        if (sampleRate is int r) { a.Add("-ar"); a.Add(r.ToString()); }
        a.Add(outputWav);
        return ExternalTool.RunAsync(ExePath, a, ct: ct);
    }
}

/// <summary>Picks the right pipeline per platform: PS3 = MP3, Xbox 360 = XMA2, PC = WAV.</summary>
public static class AudioEncoders
{
    public static bool IsExt(string path, params string[] exts) => exts.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns the encoded bytes (.mp3 for PS3, RIFF .xma for Xbox 360) for any input audio file.</summary>
    public static async Task<byte[]> EncodeForPlatformAsync(string input, GamePlatform platform, string? ffmpegExe, string? xma2encodeExe, Action<string>? log = null, CancellationToken ct = default)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "BetterRPF7", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            bool haveFfmpeg = !string.IsNullOrWhiteSpace(ffmpegExe) && File.Exists(ffmpegExe);
            if (platform == GamePlatform.PS3)
            {
                if (IsExt(input, ".mp3")) return await File.ReadAllBytesAsync(input, ct);          // already MP3: used as is
                if (!haveFfmpeg) throw new FileNotFoundException("PS3 sound streams are MP3: give an .mp3 file, or set ffmpeg.exe in Settings to convert other audio.");
                string mp3 = Path.Combine(tmp, "out.mp3");
                var r = await new FfmpegBridge(ffmpegExe!).ToMonoMp3Async(input, mp3, 96, ct);
                if (!r.Ok || !File.Exists(mp3)) throw new InvalidOperationException("ffmpeg could not encode MP3:\n" + Tail(r.Output));
                return await File.ReadAllBytesAsync(mp3, ct);
            }
            if (platform == GamePlatform.Xbox360)
            {
                if (IsExt(input, ".xma", ".xma2")) return await File.ReadAllBytesAsync(input, ct);  // already XMA2: used as is
                if (string.IsNullOrWhiteSpace(xma2encodeExe) || !File.Exists(xma2encodeExe))
                    throw new FileNotFoundException("Xbox 360 sound streams are XMA2: give an .xma file, or set xma2encode.exe in Settings to encode a WAV.");
                string wav = input;
                if (!IsExt(input, ".wav"))
                {
                    if (!haveFfmpeg) throw new FileNotFoundException("xma2encode needs a .wav: give a WAV, or set ffmpeg.exe in Settings to convert other audio.");
                    wav = Path.Combine(tmp, "in.wav");
                    var rw = await new FfmpegBridge(ffmpegExe!).ToMonoWavAsync(input, wav, null, ct);
                    if (!rw.Ok || !File.Exists(wav)) throw new InvalidOperationException("ffmpeg could not convert to WAV:\n" + Tail(rw.Output));
                }
                string xma = Path.Combine(tmp, "out.xma");
                var rx = await new Xma2EncodeBridge(xma2encodeExe).WavToXmaAsync(wav, xma, 32, 85, ct);
                if (!rx.Ok || !File.Exists(xma)) throw new InvalidOperationException("xma2encode failed:\n" + Tail(rx.Output));
                return await File.ReadAllBytesAsync(xma, ct);
            }
            throw new NotSupportedException("PC sound streams are WAV (handled by CodeWalker).");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    /// <summary>
    /// Every channel of an audio file as its own mono 16-bit WAV (a 16-bit PCM .wav is split directly; anything else goes through ffmpeg first).
    /// Streamed music AWCs hold one MONO stream per channel, so a stereo file has to be encoded as two mono files.
    /// </summary>
    public static async Task<List<byte[]>> SplitToMonoWavsAsync(string input, string? ffmpegExe, int? sampleRate, int maxChannels = 8, CancellationToken ct = default)
    {
        byte[]? wav = null;
        if (IsExt(input, ".wav")) wav = await File.ReadAllBytesAsync(input, ct);
        var parts = wav == null ? null : Audio.WavTools.SplitChannels(wav);
        if (parts == null)
        {
            if (string.IsNullOrWhiteSpace(ffmpegExe) || !File.Exists(ffmpegExe))
                throw new FileNotFoundException("This audio is not a 16-bit PCM .wav: set ffmpeg.exe in Settings so its channels can be separated, or give a 16-bit WAV.");
            string tmp = Path.Combine(Path.GetTempPath(), "BetterRPF7", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
            try
            {
                string outWav = Path.Combine(tmp, "all.wav");
                var r = await new FfmpegBridge(ffmpegExe).ToPcmWavKeepChannelsAsync(input, outWav, sampleRate, ct);
                if (!r.Ok || !File.Exists(outWav)) throw new InvalidOperationException("ffmpeg could not convert the audio:\n" + Tail(r.Output));
                parts = Audio.WavTools.SplitChannels(await File.ReadAllBytesAsync(outWav, ct));
            }
            finally { try { Directory.Delete(tmp, true); } catch { } }
        }
        if (parts == null || parts.Count == 0) throw new InvalidDataException("The audio could not be read as 16-bit PCM.");
        return parts.Take(maxChannels).ToList();
    }

    /// <summary>One mono RIFF .xma per channel of the audio file (xma2encode needs the Xbox 360 XDK tool set in Settings).</summary>
    public static async Task<List<byte[]>> EncodeChannelsToXmaAsync(string input, string? ffmpegExe, string? xma2encodeExe, int? sampleRate, int maxChannels, Action<string>? log = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(xma2encodeExe) || !File.Exists(xma2encodeExe))
            throw new FileNotFoundException("To encode audio as XMA2 set xma2encode.exe in Settings, or give an already encoded mono .xma per channel.");
        var monos = await SplitToMonoWavsAsync(input, ffmpegExe, sampleRate, maxChannels, ct);
        log?.Invoke($"{Path.GetFileName(input)}: {monos.Count} channel(s) found, each is encoded as its own mono XMA2.");
        string tmp = Path.Combine(Path.GetTempPath(), "BetterRPF7", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
        try
        {
            var res = new List<byte[]>();
            for (int i = 0; i < monos.Count; i++)
            {
                string wav = Path.Combine(tmp, $"ch{i}.wav"), xma = Path.Combine(tmp, $"ch{i}.xma");
                await File.WriteAllBytesAsync(wav, monos[i], ct);
                var rx = await new Xma2EncodeBridge(xma2encodeExe).WavToXmaAsync(wav, xma, 32, 85, ct);
                if (!rx.Ok || !File.Exists(xma)) throw new InvalidOperationException($"xma2encode failed on channel {i}:\n" + Tail(rx.Output));
                res.Add(await File.ReadAllBytesAsync(xma, ct));
            }
            return res;
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    private static string Tail(string s) => string.Join("\n", s.Split('\n').TakeLast(6));
}
