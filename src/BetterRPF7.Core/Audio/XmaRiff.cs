using System.Buffers.Binary;
using System.Text;

namespace BetterRPF7.Core.Audio;

/// <summary>Reads the RIFF/XMA2 file written by xma2encode.exe and wraps raw XMA2 data back into one.</summary>
public sealed class XmaRiff
{
    public int Channels, SampleRate, BlockSize;
    public uint SamplesEncoded;
    public byte[] Data = Array.Empty<byte>();
    public byte[]? SeekTable;                      // big-endian u32 per block: cumulative decoded samples

    public static XmaRiff Parse(byte[] d)
    {
        if (d.Length < 12 || Encoding.ASCII.GetString(d, 0, 4) != "RIFF") throw new InvalidDataException("Not a RIFF/XMA file.");
        var x = new XmaRiff();
        bool haveFmt = false;
        int p = 12;
        while (p + 8 <= d.Length)
        {
            string id = Encoding.ASCII.GetString(d, p, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(p + 4)), o = p + 8;
            if (size < 0 || o + size > d.Length) size = Math.Max(0, d.Length - o);
            switch (id)
            {
                case "fmt ":
                {
                    ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o));
                    if (tag != 0x0166) throw new NotSupportedException($"XMA format 0x{tag:X4} is not XMA2 (re-encode with xma2encode.exe).");
                    x.Channels = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 2));
                    x.SampleRate = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(o + 4));
                    x.SamplesEncoded = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 0x18));
                    x.BlockSize = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(o + 0x1C));
                    haveFmt = true; break;
                }
                case "XMA2":      // old chunk: always big endian
                    if (!haveFmt)
                    {
                        int ver = d[o], streams = d[o + 1];
                        x.SampleRate = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o + 0x0C));
                        int so = ver == 3 ? 0x14 : 0x1C;
                        x.SamplesEncoded = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o + so));
                        int co = ver == 3 ? 0x20 : 0x28; int ch = 0;
                        for (int i = 0; i < streams; i++) ch += d[o + co + i * 4];
                        x.Channels = ch; haveFmt = true;
                    }
                    break;
                case "seek": x.SeekTable = d.AsSpan(o, size).ToArray(); break;
                case "data": x.Data = d.AsSpan(o, size).ToArray(); break;
            }
            p = o + size + (size & 1);
        }
        if (!haveFmt || x.Data.Length == 0) throw new InvalidDataException("The XMA file has no format or no data chunk.");
        return x;
    }

    /// <summary>Wraps raw XMA2 data from an AWC back into a standard RIFF/XMA2 file (version 3 fmt chunk).</summary>
    public static byte[] Build(byte[] data, int channels, int sampleRate, uint samples, byte[]? seekTable, int blockSize = 32768)
    {
        var ms = new MemoryStream(); var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(0); w.Write(Encoding.ASCII.GetBytes("WAVE"));
        w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(0x34);
        w.Write((ushort)0x0166); w.Write((ushort)channels); w.Write(sampleRate); w.Write(sampleRate * 2 * channels); w.Write((ushort)(channels * 2)); w.Write((ushort)16);
        w.Write((ushort)0x22);                                       // cbSize
        w.Write((ushort)((channels + 1) / 2));                       // NumStreams
        w.Write(channels == 1 ? 4u : 3u);                            // ChannelMask
        w.Write(samples); w.Write(blockSize); w.Write(0); w.Write(samples); w.Write(0); w.Write(0);
        w.Write((byte)0); w.Write((byte)4); w.Write((ushort)((data.Length + blockSize - 1) / blockSize));   // LoopCount, EncoderVersion, BlockCount
        if (seekTable != null) { w.Write(Encoding.ASCII.GetBytes("seek")); w.Write(seekTable.Length); w.Write(seekTable); if ((seekTable.Length & 1) != 0) w.Write((byte)0); }
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(data.Length); w.Write(data); if ((data.Length & 1) != 0) w.Write((byte)0);
        var b = ms.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), b.Length - 8);
        return b;
    }
}
