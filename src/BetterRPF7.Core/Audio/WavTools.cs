using System.Buffers.Binary;
using System.Text;

namespace BetterRPF7.Core.Audio;

/// <summary>Small RIFF/WAVE helpers (16-bit PCM only), used to split a multichannel mix into one file per channel.</summary>
public static class WavTools
{
    public sealed record WavInfo(int Channels, int SampleRate, int Bits, int DataOffset, int DataLength);

    public static WavInfo? Probe(byte[] wav, long? fileLength = null)
    {
        long total = fileLength ?? wav.Length;
        if (wav.Length < 44 || Encoding.ASCII.GetString(wav, 0, 4) != "RIFF" || Encoding.ASCII.GetString(wav, 8, 4) != "WAVE") return null;
        int pos = 12, ch = 0, rate = 0, bits = 0, fmtTag = 0;
        while (pos + 8 <= wav.Length)
        {
            string id = Encoding.ASCII.GetString(wav, pos, 4);
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(pos + 4));
            int body = pos + 8;
            if (id == "fmt " && body + 16 <= wav.Length)
            {
                fmtTag = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(body));
                ch = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(body + 2));
                rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(body + 4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(body + 14));
            }
            else if (id == "data")
            {
                if (size < 0 || body + size > total) size = (int)(total - body);          // streamed WAVs may carry a bogus size
                bool pcm = fmtTag == 1 || fmtTag == 0xFFFE;
                return ch > 0 && pcm ? new WavInfo(ch, rate, bits, body, size) : null;
            }
            pos = body + size + (size & 1);
        }
        return null;
    }

    /// <summary>
    /// Writes a new 16-bit WAV whose channels are averages of channels of a (big) 16-bit PCM WAV, streaming so a 16-channel mix of minutes
    /// does not have to fit in memory. <paramref name="outputs"/>[i] lists the input channels that make output channel i.
    /// Used to play multichannel music (Windows cannot play 16 channels): a stereo downmix, or a single channel.
    /// </summary>
    public static void MixTo(string inPath, string outPath, int[][] outputs)
    {
        long len = new FileInfo(inPath).Length;
        var head = new byte[(int)Math.Min(65536, len)];
        using var input = File.OpenRead(inPath);
        input.ReadExactly(head);
        var info = Probe(head, len) ?? throw new InvalidDataException("Not a PCM WAV.");
        if (info.Bits != 16) throw new NotSupportedException("Only 16-bit WAV can be mixed.");
        foreach (var o in outputs) foreach (var ch in o) if (ch < 0 || ch >= info.Channels) throw new ArgumentOutOfRangeException(nameof(outputs));
        int och = outputs.Length;
        using var output = File.Create(outPath);
        output.Write(new byte[44]);
        input.Position = info.DataOffset;
        long frames = info.DataLength / (2L * info.Channels), done = 0;
        const int Chunk = 8192;
        var inBuf = new byte[Chunk * 2 * info.Channels]; var outBuf = new byte[Chunk * 2 * och];
        while (done < frames)
        {
            int n = (int)Math.Min(Chunk, frames - done);
            input.ReadExactly(inBuf, 0, n * 2 * info.Channels);
            for (int f = 0; f < n; f++)
                for (int o = 0; o < och; o++)
                {
                    int sum = 0; var list = outputs[o];
                    foreach (int ch in list) sum += BinaryPrimitives.ReadInt16LittleEndian(inBuf.AsSpan((f * info.Channels + ch) * 2));
                    BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan((f * och + o) * 2), (short)(list.Length == 0 ? 0 : sum / list.Length));
                }
            output.Write(outBuf, 0, n * 2 * och); done += n;
        }
        int dataBytes = (int)(frames * 2 * och);
        var h = new byte[44];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(h, 0); BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), (uint)(36 + dataBytes));
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(h, 8); BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(20), 1); BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(22), (ushort)och);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(24), (uint)info.SampleRate); BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(28), (uint)(info.SampleRate * 2 * och));
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), (ushort)(2 * och)); BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(h, 36); BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(40), (uint)dataBytes);
        output.Position = 0; output.Write(h);
    }

    /// <summary>Channel count of a WAV file (reads only its header); 0 when it is not a PCM WAV.</summary>
    public static int ChannelsOf(string path)
    {
        try
        {
            long len = new FileInfo(path).Length; var head = new byte[(int)Math.Min(65536, len)];
            using var f = File.OpenRead(path); f.ReadExactly(head);
            return Probe(head, len)?.Channels ?? 0;
        }
        catch (Exception) { return 0; }
    }

    /// <summary>One mono 16-bit WAV per channel of an interleaved 16-bit PCM WAV; null when the format is not 16-bit PCM.</summary>
    public static List<byte[]>? SplitChannels(byte[] wav)
    {
        var info = Probe(wav);
        if (info == null || info.Bits != 16 || info.Channels < 1) return null;
        int frames = info.DataLength / (2 * info.Channels);
        var res = new List<byte[]>();
        for (int c = 0; c < info.Channels; c++)
        {
            var pcm = new byte[frames * 2];
            for (int f = 0; f < frames; f++)
            {
                int src = info.DataOffset + (f * info.Channels + c) * 2;
                pcm[f * 2] = wav[src]; pcm[f * 2 + 1] = wav[src + 1];
            }
            res.Add(MakeMono16(pcm, info.SampleRate));
        }
        return res;
    }

    public static byte[] MakeMono16(byte[] pcm, int sampleRate)
    {
        var b = new byte[44 + pcm.Length];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), (uint)(36 + pcm.Length));
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(b, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(28), (uint)(sampleRate * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(34), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(b, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(40), (uint)pcm.Length);
        pcm.CopyTo(b, 44);
        return b;
    }
}
