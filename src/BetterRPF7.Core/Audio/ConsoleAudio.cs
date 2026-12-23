using BetterRPF7.Core.Model;

namespace BetterRPF7.Core.Audio;

public sealed record ConsoleAudioStream(AwcFormat Format, byte[] Data, byte[]? SeekTable);

/// <summary>
/// Turns encoded audio into the chunks of a console sound stream.
///   PS3      = MPEG Layer III (codec 0x07): raw MP3 frames + frame-size table.
///   Xbox 360 = XMA2 (codec 0x05): raw XMA2 data blocks + block-to-sample seek table.
///   PC       = WAV (handled by CodeWalker).
/// </summary>
public static class ConsoleAudio
{
    public static ConsoleAudioStream FromMp3(byte[] mp3)
    {
        var info = Mp3Info.Parse(mp3);
        if (info.Channels != 1) throw new NotSupportedException("Sound streams are mono: downmix the MP3 to one channel first.");
        var fmt = new AwcFormat
        {
            Samples = (uint)info.TotalSamples, LoopPoint = -1, SampleRate = (ushort)info.SampleRate,
            PlayEnd = 0, Codec = AwcCodec.Mpeg
        };
        return new ConsoleAudioStream(fmt, info.Frames, info.FrameSizeTable());
    }

    public static ConsoleAudioStream FromXma(byte[] xmaRiff)
    {
        var x = XmaRiff.Parse(xmaRiff);
        if (x.Channels != 1) throw new NotSupportedException("Sound streams are mono: encode a mono WAV with xma2encode.exe.");
        var fmt = new AwcFormat
        {
            Samples = x.SamplesEncoded, LoopPoint = -1, SampleRate = (ushort)x.SampleRate,
            PlayEnd = 0, Codec = AwcCodec.Xma2
        };
        return new ConsoleAudioStream(fmt, x.Data, x.SeekTable);
    }

    public static ConsoleAudioStream Build(GamePlatform platform, byte[] encoded) => platform switch
    {
        GamePlatform.PS3 => FromMp3(encoded),
        GamePlatform.Xbox360 => FromXma(encoded),
        _ => throw new NotSupportedException("PC sound streams use WAV (PCM / ADPCM) through CodeWalker.")
    };

    /// <summary>File extension of the raw audio a stream holds on the platform.</summary>
    public static string ExtensionFor(GamePlatform p) => p switch { GamePlatform.PS3 => ".mp3", GamePlatform.Xbox360 => ".xma", _ => ".wav" };

    /// <summary>Raw audio of a stream as a standalone file: .mp3 (PS3) or RIFF .xma (Xbox 360).</summary>
    public static byte[] ExportRaw(AwcContainer awc, AwcStreamEntry s)
    {
        var fmt = awc.FormatOf(s) ?? throw new InvalidDataException("Stream has no format chunk.");
        var data = s.Audio ?? throw new InvalidDataException("Stream has no data chunk.");
        return fmt.Codec switch
        {
            AwcCodec.Mpeg => data,
            AwcCodec.Xma2 => XmaRiff.Build(data, 1, fmt.SampleRate, fmt.Samples, s.Find(AwcChunk.SeekTable)?.Bytes),
            _ => throw new NotSupportedException($"Codec 0x{fmt.Codec:X2} has no raw export (use WAV export).")
        };
    }
}
