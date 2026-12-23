using System.Buffers.Binary;

namespace BetterRPF7.Core.Audio;

/// <summary>Frame-level scan of an MP3 file: PS3 AWC streams carry raw MPEG frames plus a table of frame sizes.</summary>
public sealed class Mp3Info
{
    public int SampleRate, Channels, SamplesPerFrame;
    public List<int> FrameSizes { get; } = new();
    public byte[] Frames = Array.Empty<byte>();            // concatenated frames, tags and the Xing/Info frame removed
    public long TotalSamples => (long)FrameSizes.Count * SamplesPerFrame;

    private static readonly int[] BitrateV1L3 = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0 };
    private static readonly int[] BitrateV2L3 = { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0 };

    public static Mp3Info Parse(byte[] d)
    {
        int p = 0, end = d.Length;
        if (d.Length > 10 && d[0] == 'I' && d[1] == 'D' && d[2] == '3')        // ID3v2
            p = 10 + ((d[6] & 0x7F) << 21 | (d[7] & 0x7F) << 14 | (d[8] & 0x7F) << 7 | (d[9] & 0x7F));
        if (end >= 128 && d[end - 128] == 'T' && d[end - 127] == 'A' && d[end - 126] == 'G') end -= 128;   // ID3v1

        var info = new Mp3Info();
        var ms = new MemoryStream();
        bool first = true;
        while (p + 4 <= end)
        {
            if (d[p] != 0xFF || (d[p + 1] & 0xE0) != 0xE0) { p++; continue; }      // resync
            int version = (d[p + 1] >> 3) & 3, layer = (d[p + 1] >> 1) & 3;        // version 3 = MPEG1, 2 = MPEG2, 0 = MPEG2.5; layer 1 = Layer III
            int br = d[p + 2] >> 4, sr = (d[p + 2] >> 2) & 3, pad = (d[p + 2] >> 1) & 1, mode = d[p + 3] >> 6;
            if (version == 1 || layer != 1 || br == 0 || br == 15 || sr == 3) { p++; continue; }
            bool v1 = version == 3;
            int[] rates = version == 3 ? new[] { 44100, 48000, 32000 } : version == 2 ? new[] { 22050, 24000, 16000 } : new[] { 11025, 12000, 8000 };
            int rate = rates[sr], bitrate = (v1 ? BitrateV1L3[br] : BitrateV2L3[br]) * 1000;
            int len = (v1 ? 144 : 72) * bitrate / rate + pad;
            if (len < 4 || p + len > end) break;

            bool vbrHeader = false;
            if (first)
            {
                int side = v1 ? (mode == 3 ? 17 : 32) : (mode == 3 ? 9 : 17);
                int o = p + 4 + side;
                if (o + 4 <= end && ((d[o] == 'X' && d[o + 1] == 'i' && d[o + 2] == 'n' && d[o + 3] == 'g') || (d[o] == 'I' && d[o + 1] == 'n' && d[o + 2] == 'f' && d[o + 3] == 'o'))) vbrHeader = true;
                info.SampleRate = rate; info.Channels = mode == 3 ? 1 : 2; info.SamplesPerFrame = v1 ? 1152 : 576;
                first = false;
            }
            if (!vbrHeader) { ms.Write(d, p, len); info.FrameSizes.Add(len); }
            p += len;
        }
        if (info.FrameSizes.Count == 0) throw new InvalidDataException("No MPEG Layer III frames found: this is not an MP3 file.");
        info.Frames = ms.ToArray();
        return info;
    }

    /// <summary>Big-endian u16 frame size table (the seek-table chunk of PS3 sound streams).</summary>
    public byte[] FrameSizeTable()
    {
        var t = new byte[FrameSizes.Count * 2];
        for (int i = 0; i < FrameSizes.Count; i++) BinaryPrimitives.WriteUInt16BigEndian(t.AsSpan(i * 2), (ushort)FrameSizes[i]);
        return t;
    }
}
