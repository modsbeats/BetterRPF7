using System.Buffers.Binary;
using System.Text;

namespace BetterRPF7.Core.Audio;

public sealed record AwcMusicChannel(uint Hash, uint Samples, int SampleRate, byte Codec)
{
    public string CodecName => Codec switch { 0x00 or AwcCodec.Pcm => "PCM", AwcCodec.Ima => "IMA ADPCM", AwcCodec.Xma2 => "XMA2", AwcCodec.Mpeg => "MP3", 0x08 => "Vorbis", _ => $"0x{Codec:X2}" };
}

/// <summary>
/// Read-only view of a streamed (music) AWC: the first stream has id 0 and carries a "music header" (tag 0x48) with the
/// block size and one 16-byte description per channel, plus one blocked data chunk holding all channels interleaved.
/// Layout follows vgmstream's awc.c.
/// </summary>
public sealed class AwcMusicInfo
{
    public bool BigEndian;
    public bool Encrypted;
    public int Entries, BlockCount, BlockChunk;
    public long DataSize;
    public List<AwcMusicChannel> Channels { get; } = new();
    public uint MaxSamples => Channels.Count == 0 ? 0 : Channels.Max(c => c.Samples);
    public int SampleRate => Channels.Count == 0 ? 0 : Channels[0].SampleRate;

    /// <summary>Returns null when the file is not a music AWC (e.g. a normal sound pack).</summary>
    public static AwcMusicInfo? TryRead(byte[] d)
    {
        if (d.Length < 0x20) return null;
        string magic = Encoding.ASCII.GetString(d, 0, 4);
        bool be = magic == "TADA";
        if (!be && magic != "ADAT") return null;

        uint U32(int o) => be ? BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o)) : BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o));
        ulong U64(int o) => be ? BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(o)) : BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(o));
        ushort U16(int o) => be ? BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(o)) : BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o));

        uint flags = U32(4); int entries = (int)U32(8);
        if (entries < 1 || entries > 4096) return null;
        int off = 0x10 + ((flags & 0x00010000) != 0 ? 2 * entries : 0);
        if (off + 4 > d.Length || (U32(off) & 0x1FFFFFFF) != 0) return null;             // first id 0 = music

        var info = new AwcMusicInfo { BigEndian = be, Entries = entries, Encrypted = (flags & 0x00080000) != 0 };
        uint first = U32(off); int tags = (int)(first >> 29);
        int tagOff = off + 4 * entries;                                                    // tags of stream 0 come first
        for (int t = 0; t < tags; t++)
        {
            if (tagOff + 8 > d.Length) return null;
            ulong raw = U64(tagOff); tagOff += 8;
            byte type = (byte)(raw >> 56); int size = (int)((raw >> 28) & 0x0FFFFFFF), o = (int)(raw & 0x0FFFFFFF);
            if (type == 0x55) info.DataSize = size;
            else if (type == 0x48 && o + 12 <= d.Length)
            {
                info.BlockCount = (int)U32(o); info.BlockChunk = (int)U32(o + 4);
                int ch = (int)U32(o + 8);
                if (ch < 0 || ch > 64) return null;
                for (int c = 0; c < ch; c++)
                {
                    int co = o + 0x0C + 0x10 * c;
                    if (co + 0x10 > d.Length) break;
                    info.Channels.Add(new AwcMusicChannel(U32(co), U32(co + 4), U16(co + 0x0A), d[co + 0x0C]));
                }
            }
        }
        return info.Channels.Count == 0 ? null : info;
    }
}
