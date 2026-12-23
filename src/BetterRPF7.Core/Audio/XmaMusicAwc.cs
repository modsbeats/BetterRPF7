using System.Buffers.Binary;
using System.Numerics;

namespace BetterRPF7.Core.Audio;

/// <summary>
/// Streamed music AWC with XMA2 channels (Xbox 360, big endian): the data chunk is a list of fixed-size blocks, every block holds
/// a few packets of EACH channel, so channels can be pulled out one by one and a channel can be replaced by another XMA2 stream.
///
/// Block layout (verified against a real file, see the tests):
///   [channels x 16-byte header: tableStart, packetCount, skipSamples, samples]
///   [packet tables: per packet the sample position of its first frame (u32, big endian)]
///   zero padding up to 0x800, then the 2048-byte packets of channel 0, channel 1, ... , then zero padding up to the block size.
/// Every packet is self-contained (frames never cross packets). A block starts at a common time position; the channel whose
/// packet straddles that position repeats that packet at the start of the block and skips its first <c>skipSamples</c> samples.
/// </summary>
public sealed class XmaMusicAwc
{
    public const int PacketSize = 0x800;
    private const int PacketBits = PacketSize * 8;
    private const int FrameSamples = 512;

    public sealed class Channel
    {
        public uint Hash { get; init; }
        public int Samples { get; init; }
        public int SampleRate { get; init; }
        /// <summary>Packets of the channel as one continuous stream (the packets repeated at block starts are removed).</summary>
        public List<byte[]> Packets { get; } = new();
        public List<int> FrameCounts { get; } = new();
        public int TotalFrames => FrameCounts.Sum();
    }

    /// <summary>A mono XMA2 stream ready to be put into an AWC (self-contained packets).</summary>
    public sealed class XmaStream
    {
        public int SampleRate { get; set; }
        public List<byte[]> Packets { get; } = new();
        public List<int> FrameCounts { get; } = new();
        public int TotalFrames => FrameCounts.Sum();
        /// <summary>What was found in the source file (for the log): packet layout, spanning frames, bitrate...</summary>
        public List<string> Info { get; } = new();
    }

    private readonly byte[] _file;
    private int _tag48Off, _tagA3Off, _tagA3Size, _tag55TagPos, _tagA3TagPos, _tag48Size, _dataOffset, _blockChunk, _blockCount;
    private List<(int pos, int offset, int size)> _tags = new();      // every tag of the container (table position, chunk offset, chunk size) for relocation
    public IReadOnlyList<Channel> Channels { get; private set; } = Array.Empty<Channel>();
    public int BlockCount => _blockCount;
    public int BlockSize => _blockChunk;
    public int PacketsPerBlockCapacity => (_blockChunk - 0x800) / PacketSize - 1;

    private XmaMusicAwc(byte[] file) { _file = file; }

    public static bool LooksLike(byte[] d) => d.Length > 0x40 && d[0] == 'T' && d[1] == 'A' && d[2] == 'D' && d[3] == 'A';

    /// <summary>Parses a big-endian streamed XMA2 music AWC; throws <see cref="NotSupportedException"/> when it is anything else.</summary>
    public static XmaMusicAwc Parse(byte[] d)
    {
        if (!LooksLike(d)) throw new NotSupportedException("Not a big-endian (Xbox 360) AWC.");
        var x = new XmaMusicAwc(d);
        uint count = U32(d, 8);
        int idsOff = 0x10; if ((U32(d, 4) & 0x10000) != 0) idsOff += 2 * (int)count;
        if (count == 0 || count > 64) throw new NotSupportedException("Unexpected stream count.");
        uint id0 = U32(d, idsOff);
        if ((id0 & 0x1FFFFFFF) != 0) throw new NotSupportedException("The first stream is not the multichannel container.");
        int tagsOff = idsOff + 4 * (int)count;

        // every tag of every stream, so that chunks can be relocated if the block count changes
        int p = tagsOff;
        for (int s = 0; s < count; s++)
        {
            int tc = (int)(U32(d, idsOff + 4 * s) >> 29);
            for (int t = 0; t < tc; t++, p += 8)
            {
                ulong raw = BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(p));
                int type = (int)(raw >> 56), size = (int)((raw >> 28) & 0xFFFFFFF), off = (int)(raw & 0xFFFFFFF);
                x._tags.Add((p, off, size));
                if (s != 0) continue;
                if (type == 0x48) { x._tag48Off = off; x._tag48Size = size; }
                else if (type == 0x55) { x._tag55TagPos = p; x._dataOffset = off; x._dataSize0 = size; }
                else if (type == 0xA3) { x._tagA3TagPos = p; x._tagA3Off = off; x._tagA3Size = size; }
            }
        }
        if (x._tag48Off == 0 || x._dataOffset == 0 || x._tagA3Off == 0) throw new NotSupportedException("Not a streamed music AWC (missing block chunks).");

        int blocks = (int)U32(d, x._tag48Off), chunk = (int)U32(d, x._tag48Off + 4), nch = (int)U32(d, x._tag48Off + 8);
        if (nch < 1 || nch > 32 || blocks < 1 || chunk < 0x1000 || chunk % PacketSize != 0) throw new NotSupportedException("Unsupported block geometry.");
        if ((long)x._dataOffset + (long)blocks * chunk > d.Length) throw new NotSupportedException("The data chunk is truncated.");
        x._blockChunk = chunk; x._blockCount = blocks;
        var chans = new List<Channel>();
        for (int c = 0; c < nch; c++)
        {
            int o = x._tag48Off + 12 + 16 * c;
            uint codec = U32(d, o + 12) >> 24;
            if (codec != 0x05) throw new NotSupportedException($"Channel {c} is not XMA2 (codec 0x{codec:X2}).");
            chans.Add(new Channel { Hash = U32(d, o), Samples = (int)U32(d, o + 4), SampleRate = (int)(U32(d, o + 8) & 0xFFFF) });
        }

        // split the blocks into per-channel packet streams
        var lastPacket = new byte[nch][];
        for (int b = 0; b < blocks; b++)
        {
            int bo = x._dataOffset + b * chunk;
            var n = new int[nch]; var skip = new int[nch]; int total = 0;
            for (int c = 0; c < nch; c++)
            {
                n[c] = (int)U32(d, bo + 16 * c + 4); skip[c] = (int)U32(d, bo + 16 * c + 8); total += n[c];
            }
            if (total > (chunk - 0x800) / PacketSize || 16 * nch + 4 * total > 0x800) throw new NotSupportedException($"Block {b}: too many packets.");
            int pk = bo + 0x800;
            for (int c = 0; c < nch; c++)
            {
                for (int i = 0; i < n[c]; i++, pk += PacketSize)
                {
                    var packet = d.AsSpan(pk, PacketSize).ToArray();
                    if (i == 0 && skip[c] != 0)
                    {
                        // priming repeat of the previous block's last packet
                        if (lastPacket[c] == null || !packet.AsSpan().SequenceEqual(lastPacket[c])) throw new NotSupportedException($"Block {b}, channel {c}: the repeated packet does not match.");
                    }
                    else
                    {
                        int fc = FrameCount(packet);
                        if (!IsSelfContained(packet, fc)) throw new NotSupportedException($"Block {b}, channel {c}: packets are not self-contained.");
                        chans[c].Packets.Add(packet); chans[c].FrameCounts.Add(fc);
                    }
                    if (i == n[c] - 1) lastPacket[c] = packet;
                }
            }
        }
        x.Channels = chans;
        return x;
    }
    private int _dataSize0;

    // ------------------------------------------------------------------ XMA2 packets
    private static uint U32(byte[] d, int o) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o));
    public static int FrameCount(byte[] packet) => (int)(BinaryPrimitives.ReadUInt32BigEndian(packet) >> 26);

    private static int Bits(ReadOnlySpan<byte> d, int pos, int n)
    {
        int v = 0;
        for (int i = 0; i < n; i++) { int p = pos + i; v = (v << 1) | ((d[p >> 3] >> (7 - (p & 7))) & 1); }
        return v;
    }

    /// <summary>Frames chain exactly from bit 32 and the rest of the packet is padding.</summary>
    public static bool IsSelfContained(byte[] packet, int fc)
    {
        int pos = 32;
        for (int f = 0; f < fc; f++)
        {
            if (pos + 15 > PacketBits) return false;
            int len = Bits(packet, pos, 15);
            if (len < 16 || len == 0x7FFF || pos + len > PacketBits) return false;
            pos += len;
        }
        // padding must be 1 bits (0x7FFF terminator and filler)
        for (int p = pos; p < PacketBits; p++) if (((packet[p >> 3] >> (7 - (p & 7))) & 1) == 0) return false;
        return true;
    }

    // ------------------------------------------------------------------ bit helpers for repacking
    private sealed class BitWriter
    {
        public readonly byte[] Buf = new byte[PacketSize]; public int Pos;
        public void Put(BigInteger value, int bits)
        {
            for (int i = bits - 1; i >= 0; i--, Pos++)
                if (!((value >> i) & BigInteger.One).IsZero) Buf[Pos >> 3] |= (byte)(0x80 >> (Pos & 7));
        }
        public void CopyBits(ReadOnlySpan<byte> src, int srcPos, int bits)
        {
            for (int i = 0; i < bits; i++, Pos++)
                if (((src[(srcPos + i) >> 3] >> (7 - ((srcPos + i) & 7))) & 1) != 0) Buf[Pos >> 3] |= (byte)(0x80 >> (Pos & 7));
        }
        public void SetBit(int pos, bool on)
        {
            byte m = (byte)(0x80 >> (pos & 7));
            if (on) Buf[pos >> 3] |= m; else Buf[pos >> 3] &= (byte)~m;
        }
        public void FillOnes() { for (; Pos < PacketBits; Pos++) Buf[Pos >> 3] |= (byte)(0x80 >> (Pos & 7)); }
    }

    private sealed class Frame { public byte[] Data = Array.Empty<byte>(); public int Bits; }

    private static byte[] MakePacket(List<Frame> frames)
    {
        var w = new BitWriter();
        w.Put((frames.Count << 26) | (1 << 8), 32);            // frame count, first frame offset 0, metadata 1, skip 0 (same as the game's packets)
        for (int i = 0; i < frames.Count; i++)
        {
            int start = w.Pos;
            w.CopyBits(frames[i].Data, 0, frames[i].Bits);
            // The last bit of every frame says whether another frame follows in the packet: 1 = yes, 0 = this is the last frame of the packet.
            // (True for every packet of the game's own files. Frames that were the last of a packet in the file they come from keep a 0 there,
            //  and a decoder stops reading the packet at that frame: that was the "chopped" audio.)
            w.SetBit(start + frames[i].Bits - 1, i < frames.Count - 1);
        }
        w.FillOnes();
        return w.Buf;
    }

    /// <summary>The packet with the end bit of every frame set as above; the same instance when it is already right.</summary>
    public static byte[] FixFrameEndBits(byte[] packet)
    {
        int fc = FrameCount(packet), pos = 32; byte[]? copy = null;
        for (int i = 0; i < fc; i++)
        {
            int len = Bits(packet, pos, 15); int end = pos + len - 1;
            bool want = i < fc - 1, has = ((packet[end >> 3] >> (7 - (end & 7))) & 1) != 0;
            if (want != has)
            {
                copy ??= (byte[])packet.Clone();
                byte m = (byte)(0x80 >> (end & 7));
                if (want) copy[end >> 3] |= m; else copy[end >> 3] &= (byte)~m;
            }
            pos += len;
        }
        return copy ?? packet;
    }

    private static List<Frame> FramesOf(byte[] packet, int fc)
    {
        var res = new List<Frame>(); int pos = 32;
        for (int i = 0; i < fc; i++)
        {
            int len = Bits(packet, pos, 15);
            var f = new Frame { Bits = len, Data = new byte[(len + 7) / 8] };
            for (int b = 0; b < len; b++) if (((packet[(pos + b) >> 3] >> (7 - ((pos + b) & 7))) & 1) != 0) f.Data[b >> 3] |= (byte)(0x80 >> (b & 7));
            res.Add(f); pos += len;
        }
        return res;
    }

    /// <summary>Greedy packing of frames into self-contained packets (exactly how the original packets are filled).</summary>
    private static XmaStream Pack(List<Frame> frames, int sampleRate)
    {
        var s = new XmaStream { SampleRate = sampleRate };
        int i = 0;
        while (i < frames.Count)
        {
            var cur = new List<Frame>(); int used = 32;
            while (i < frames.Count && cur.Count < 63 && used + frames[i].Bits <= PacketBits) { used += frames[i].Bits; cur.Add(frames[i]); i++; }
            if (cur.Count == 0) throw new InvalidDataException("A frame is larger than a packet.");
            s.Packets.Add(MakePacket(cur)); s.FrameCounts.Add(cur.Count);
        }
        return s;
    }

    // ------------------------------------------------------------------ channel export / import (.xma = RIFF XMA2)
    public byte[] ExportChannelXma(int channel)
    {
        var ch = Channels[channel];
        return BuildRiff(ch.Packets, ch.SampleRate, ch.Samples);
    }

    public static byte[] BuildRiff(IReadOnlyList<byte[]> packets, int sampleRate, int samples)
    {
        int dataLen = packets.Count * PacketSize;
        var fmt = new byte[0x34];
        void W16(int o, int v) => BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(o), (ushort)v);
        void W32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(o), v);
        W16(0, 0x166); W16(2, 1); W32(4, (uint)sampleRate); W32(8, (uint)(sampleRate * 2)); W16(12, PacketSize); W16(14, 16); W16(16, 34);
        W16(18, 1); W32(20, 1); W32(24, (uint)samples); W32(28, (uint)dataLen); W32(32, 0); W32(36, (uint)samples); W32(40, 0); W32(44, 0);
        fmt[48] = 0; fmt[49] = 4; W16(50, 1);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8.ToArray()); bw.Write((uint)(4 + 8 + fmt.Length + 8 + dataLen)); bw.Write("WAVE"u8.ToArray());
        bw.Write("fmt "u8.ToArray()); bw.Write((uint)fmt.Length); bw.Write(fmt);
        bw.Write("data"u8.ToArray()); bw.Write((uint)dataLen);
        foreach (var p in packets) bw.Write(p);
        return ms.ToArray();
    }

    /// <summary>
    /// Reads a mono XMA2 file (RIFF .xma, or raw 2048-byte packets) and repacks its frames into self-contained packets.
    /// Streams whose frames cross packet boundaries are supported; the layout is validated, anything inconsistent is rejected.
    /// </summary>
    public static XmaStream ReadXma(byte[] file, int defaultSampleRate)
    {
        int rate = defaultSampleRate; ReadOnlySpan<byte> data = file;
        if (file.Length > 12 && file[0] == 'R' && file[1] == 'I' && file[2] == 'F' && (file[3] == 'F' || file[3] == 'X'))
        {
            bool le = file[3] == 'F';
            ushort R16(int o) => le ? BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(o)) : BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(o));
            uint R32(int o) => le ? BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(o)) : BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(o));
            int pos = 12; bool haveData = false;
            while (pos + 8 <= file.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(file, pos, 4); int size = (int)R32(pos + 4); int body = pos + 8;
                if (id == "fmt ")
                {
                    int tag = R16(body);
                    if (tag != 0x166) throw new InvalidDataException($"Not an XMA2 file (format tag 0x{tag:X}). XMA1 is not supported.");
                    int channels = R16(body + 2); rate = (int)R32(body + 4);
                    if (channels != 1) throw new InvalidDataException($"The file has {channels} channels. Each AWC channel is a separate MONO XMA2 stream: use the WAV (left and right are encoded separately) or two mono files.");
                }
                else if (id == "data")
                {
                    if (size < 0 || body + size > file.Length) size = file.Length - body;
                    data = file.AsSpan(body, size); haveData = true; break;
                }
                pos = body + size + (size & 1);
            }
            if (!haveData) throw new InvalidDataException("The XMA file has no data chunk.");
        }
        if (data.Length == 0 || data.Length % PacketSize != 0) throw new InvalidDataException("The XMA2 data is not made of 2048-byte packets.");

        var frames = new List<Frame>();
        int spanning = 0, split15 = 0, emptyPk = 0; var metas = new SortedSet<int>(); var skips = new SortedSet<int>(); var offs = new SortedSet<int>();
        List<bool>? pend = null;                       // bits of a frame that started in an earlier packet
        static bool BitAt(ReadOnlySpan<byte> d, int p) => ((d[p >> 3] >> (7 - (p & 7))) & 1) != 0;
        static Frame FromBits(List<bool> bits)
        {
            var f = new Frame { Bits = bits.Count, Data = new byte[(bits.Count + 7) / 8] };
            for (int i = 0; i < bits.Count; i++) if (bits[i]) f.Data[i >> 3] |= (byte)(0x80 >> (i & 7));
            return f;
        }
        static int LenOf(List<bool> bits) { int v = 0; for (int i = 0; i < 15; i++) v = (v << 1) | (bits[i] ? 1 : 0); return v; }

        for (int off = 0; off < data.Length; off += PacketSize)
        {
            var pk = data.Slice(off, PacketSize); int pn = off / PacketSize;
            uint hdr = BinaryPrimitives.ReadUInt32BigEndian(pk);
            int fc = (int)(hdr >> 26), fo = (int)((hdr >> 11) & 0x7FFF);
            metas.Add((int)((hdr >> 8) & 7)); skips.Add((int)(hdr & 0xFF)); if (offs.Count < 8) offs.Add(fo);
            if (fc == 0) emptyPk++;
            int pos = 32;
            if (pend != null)
            {
                int take = fc > 0 ? fo : PacketBits - 32;               // bits of this packet that finish the frame
                if (take > PacketBits - 32) throw new InvalidDataException($"Packet {pn}: unsupported XMA2 layout (continuation of {take} bits).");
                for (int i = 0; i < take; i++) pend.Add(BitAt(pk, 32 + i));
                pos = 32 + take;
                if (pend.Count >= 15)
                {
                    int len = LenOf(pend);
                    if (len < 16 || pend.Count > len) throw new InvalidDataException($"Packet {pn}: unsupported XMA2 layout (frame of {len} bits, {pend.Count} found).");
                    if (pend.Count == len) { frames.Add(FromBits(pend)); pend = null; }
                    else if (fc > 0) throw new InvalidDataException($"Packet {pn}: unsupported XMA2 layout (frame is not finished where the next one starts).");
                }
                else if (fc > 0) throw new InvalidDataException($"Packet {pn}: unsupported XMA2 layout.");
                if (pend != null) continue;
                spanning++;
            }
            else if (fo != 0 && fo != 0x7FFF) pos += fo;                // frames start after the first `fo` bits (not used by the game's own files)

            while (pos < PacketBits)
            {
                if (!BitAt(pk, pos)) { }                                  // a frame length never has its top bit set: a 1 here is padding
                else break;
                if (PacketBits - pos < 15)
                {
                    split15++;
                    pend = new List<bool>();                              // the length field itself is split between two packets
                    for (int p = pos; p < PacketBits; p++) pend.Add(BitAt(pk, p));
                    pos = PacketBits; break;
                }
                int len = Bits(pk, pos, 15);
                if (len == 0x7FFF) break;
                if (len < 16) throw new InvalidDataException($"Packet {pn}: invalid frame length {len}.");
                if (pos + len <= PacketBits) { var f = new Frame { Bits = len, Data = new byte[(len + 7) / 8] }; CopyInto(f, 0, pk, pos, len); frames.Add(f); pos += len; }
                else
                {
                    pend = new List<bool>(len);
                    for (int p = pos; p < PacketBits; p++) pend.Add(BitAt(pk, p));
                    pos = PacketBits; break;
                }
            }
            if (pend == null && pos < PacketBits)
                for (int p = pos; p < PacketBits; p++)
                    if (!BitAt(pk, p)) throw new InvalidDataException($"Packet {pn}: the frame chain does not end cleanly (not a supported XMA2 layout).");
        }
        if (pend != null) throw new InvalidDataException("The stream ends in the middle of a frame.");
        if (frames.Count == 0) throw new InvalidDataException("The XMA file contains no audio frames.");
        var result = Pack(frames, rate);
        result.Info.Add($"source: {data.Length / PacketSize} packets, {frames.Count} frames ({frames.Count * FrameSamples / (double)Math.Max(1, rate):F1} s at {rate} Hz), " +
                        $"{data.Length * 8.0 / Math.Max(1.0, frames.Count * FrameSamples / (double)Math.Max(1, rate)) / 1000:F0} kbps");
        result.Info.Add($"source layout: frames crossing packets {spanning}, split length fields {split15}, empty packets {emptyPk}; header fields: first-frame offsets {{{string.Join(",", offs)}}}, metadata {{{string.Join(",", metas)}}}, skip {{{string.Join(",", skips)}}}");
        result.Info.Add($"rebuilt as {result.Packets.Count} self-contained packets (like the game's own)");
        return result;
    }

    /// <summary>
    /// The channels of an .xma as separate mono streams: a mono file gives one; a stereo file made of two mono streams (XMA2 with 2 streams,
    /// packets alternating) gives two. A single joint-stereo stream cannot be split without decoding it, so that is refused with an explanation.
    /// </summary>
    public static List<XmaStream> ReadXmaChannels(byte[] file, int defaultSampleRate)
    {
        int channels = 1, streams = 1;
        if (file.Length > 12 && file[0] == 'R' && file[1] == 'I' && file[2] == 'F' && file[3] == 'F')
        {
            int pos = 12; int dataOff = -1, dataLen = 0;
            while (pos + 8 <= file.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(file, pos, 4); int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(pos + 4)); int body = pos + 8;
                if (id == "fmt " && size >= 22 + 2 && body + 20 <= file.Length)
                {
                    channels = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(body + 2));
                    streams = size >= 20 ? BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(body + 18)) : 1;
                }
                else if (id == "data") { if (size < 0 || body + size > file.Length) size = file.Length - body; dataOff = body; dataLen = size; break; }
                pos = body + size + (size & 1);
            }
            if (channels >= 2)
            {
                if (streams != channels || channels != 2)
                    throw new InvalidDataException($"This XMA2 file has {channels} channels in {streams} stream(s): joint stereo cannot be split into the two mono streams an AWC needs. Give the WAV (the program encodes left and right separately) or two mono .xma files.");
                if (dataOff < 0 || dataLen % (2 * PacketSize) != 0) throw new InvalidDataException("The stereo XMA2 data is not made of alternating 2048-byte packets.");
                var left = new List<byte>(); var right = new List<byte>();
                for (int o = 0; o < dataLen; o += PacketSize) (((o / PacketSize) & 1) == 0 ? left : right).AddRange(file.AsSpan(dataOff + o, PacketSize).ToArray());
                int rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(12 + 8 + 4));
                return new List<XmaStream> { ReadXma(left.ToArray(), rate > 0 ? rate : defaultSampleRate), ReadXma(right.ToArray(), rate > 0 ? rate : defaultSampleRate) };
            }
        }
        return new List<XmaStream> { ReadXma(file, defaultSampleRate) };
    }

    private static void CopyInto(Frame f, int dstPos, ReadOnlySpan<byte> src, int srcPos, int bits)
    {
        for (int i = 0; i < bits; i++)
            if (((src[(srcPos + i) >> 3] >> (7 - ((srcPos + i) & 7))) & 1) != 0) f.Data[(dstPos + i) >> 3] |= (byte)(0x80 >> ((dstPos + i) & 7));
    }

    /// <summary>The first <paramref name="frames"/> frames of a stream (the last packet is shortened at a frame boundary).</summary>
    private static XmaStream Truncate(XmaStream s, int frames)
    {
        var r = new XmaStream { SampleRate = s.SampleRate }; int acc = 0;
        for (int i = 0; i < s.Packets.Count && acc < frames; i++)
        {
            int fc = s.FrameCounts[i];
            if (acc + fc <= frames) { r.Packets.Add(s.Packets[i]); r.FrameCounts.Add(fc); acc += fc; continue; }
            var keep = FramesOf(s.Packets[i], fc).Take(frames - acc).ToList();
            r.Packets.Add(MakePacket(keep)); r.FrameCounts.Add(keep.Count); acc += keep.Count;
        }
        return r;
    }

    // ------------------------------------------------------------------ rebuilding
    /// <summary>
    /// Safety check before editing: re-cuts the untouched channels and compares with the original blocks. Edits are only allowed when this
    /// reproduces the file (apart from the one header field that some blocks of real files have off by one), because that proves the block
    /// rules used here are the ones this file was made with.
    /// </summary>
    public bool RebuildReproducesOriginal(out int blocksDifferent)
    {
        blocksDifferent = 0;
        var rebuilt = Rebuild(new XmaStream?[Channels.Count], out _);
        if (rebuilt.Length != _file.Length) { blocksDifferent = -1; return false; }
        if (!rebuilt.AsSpan(0, _dataOffset).SequenceEqual(_file.AsSpan(0, _dataOffset))) { blocksDifferent = -1; return false; }
        for (int b = 0; b < _blockCount; b++)
        {
            int o = _dataOffset + b * _blockChunk; bool diff = false;
            for (int i = 0; i < _blockChunk && !diff; i++)
            {
                if (rebuilt[o + i] == _file[o + i]) continue;
                bool inTableStart = i < 16 * Channels.Count && (i & 15) < 4;      // "table start" field of a channel header
                if (!inTableStart) { blocksDifferent = -1; return false; }
                diff = true;
            }
            if (diff) blocksDifferent++;
        }
        return blocksDifferent <= Math.Max(3, _blockCount / 20);
    }

    /// <summary>The stream of a channel as an <see cref="XmaStream"/> (used for the channels that are kept).</summary>
    public XmaStream StreamOf(int channel)
    {
        var s = new XmaStream { SampleRate = Channels[channel].SampleRate };
        s.Packets.AddRange(Channels[channel].Packets); s.FrameCounts.AddRange(Channels[channel].FrameCounts);
        return s;
    }

    /// <summary>
    /// Rebuilds the AWC with new channel streams (null = keep the channel). Blocks are re-cut with the same rule the original uses:
    /// a block ends at the last packet boundary that keeps the block within its packet budget.
    /// </summary>
    public byte[] Rebuild(IReadOnlyList<XmaStream?> replacements, out string[] notes)
    {
        var nl = new List<string>();
        int nch = Channels.Count;
        if (replacements.Count != nch) throw new ArgumentException("One entry per channel is required.");
        var streams = new XmaStream[nch];
        for (int c = 0; c < nch; c++) streams[c] = replacements[c] ?? StreamOf(c);
        int fixedPackets = 0;
        for (int c = 0; c < nch; c++)
        {
            var src = streams[c]; var norm = new XmaStream { SampleRate = src.SampleRate };
            for (int i = 0; i < src.Packets.Count; i++)
            {
                var pk = FixFrameEndBits(src.Packets[i]);
                if (!ReferenceEquals(pk, src.Packets[i])) fixedPackets++;
                norm.Packets.Add(pk); norm.FrameCounts.Add(src.FrameCounts[i]);
            }
            streams[c] = norm;
        }
        if (fixedPackets > 0) nl.Add($"{fixedPackets} packet(s) had frames whose end bit was wrong (this made decoders stop reading the packet, i.e. chopped audio); they were corrected.");

        int minFrames = streams.Min(s => s.TotalFrames);
        if (streams.Max(s => s.TotalFrames) != minFrames)
        {
            nl.Add($"The channels had different lengths ({string.Join(" / ", streams.Select(s => s.TotalFrames * FrameSamples))} samples): all were cut to the shortest ({minFrames * FrameSamples} samples), because every block must hold the same time span of every channel.");
            for (int c = 0; c < nch; c++) if (streams[c].TotalFrames > minFrames) streams[c] = Truncate(streams[c], minFrames);
        }
        int totalFrames = minFrames;
        var starts = new int[nch][];
        for (int c = 0; c < nch; c++)
        {
            starts[c] = new int[streams[c].Packets.Count]; int acc = 0;
            for (int i = 0; i < starts[c].Length; i++) { starts[c][i] = acc; acc += streams[c].FrameCounts[i]; }
        }
        int cap = PacketsPerBlockCapacity;

        int Index(int c, int frame) // packet of channel c containing a frame position (clamped to the last packet)
        {
            int idx = Array.BinarySearch(starts[c], frame); if (idx < 0) idx = ~idx - 1;
            return Math.Clamp(idx, 0, starts[c].Length - 1);
        }

        var cuts = new List<int> { 0 };
        while (cuts[^1] < totalFrames)
        {
            int pa = cuts[^1];
            var cands = new SortedSet<int> { totalFrames };
            foreach (var st in starts) foreach (var s in st) if (s > pa) cands.Add(s);
            int best = -1;
            foreach (int cp in cands)
            {
                int n = 0;
                for (int c = 0; c < nch; c++)
                {
                    n += Index(c, cp - 1) - Index(c, pa) + 1;
                }
                if (n <= cap) best = cp; else break;
            }
            if (best <= pa) throw new InvalidDataException("A block cannot hold even one packet of each channel.");
            cuts.Add(best);
        }
        int blocks = cuts.Count - 1;

        using var data = new MemoryStream();
        for (int b = 0; b < blocks; b++)
        {
            int pa = cuts[b], pb = cuts[b + 1];
            var hdr = new byte[0x800]; var pk = new List<byte[]>();
            int tablePos = 16 * nch, tableIdx = 0;
            var ranges = new (int i0, int i1)[nch];
            for (int c = 0; c < nch; c++) ranges[c] = (Index(c, pa), Index(c, pb - 1));
            for (int c = 0; c < nch; c++)
            {
                var (i0, i1) = ranges[c]; int n = i1 - i0 + 1;
                int skip = (pa - starts[c][i0]) * FrameSamples;
                int samples = (pb - starts[c][i0]) * FrameSamples;          // from the first packet's start up to the end of the block
                BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(16 * c), (uint)tableIdx);
                BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(16 * c + 4), (uint)n);
                BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(16 * c + 8), (uint)skip);
                BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(16 * c + 12), (uint)samples);
                for (int i = i0; i <= i1; i++, tableIdx++)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(tablePos + 4 * tableIdx), (uint)(starts[c][i] * FrameSamples));
                    pk.Add(streams[c].Packets[i]);
                }
            }
            if (16 * nch + 4 * tableIdx > 0x800) throw new InvalidDataException("Block header overflow.");
            data.Write(hdr);
            foreach (var p in pk) data.Write(p);
            long pad = _blockChunk - 0x800 - (long)pk.Count * PacketSize;
            if (pad < 0) throw new InvalidDataException("Block overflow.");
            data.Write(new byte[pad]);
        }

        // ---- container header: keep it, patch what depends on the data
        var headerBytes = _file.AsSpan(0, _dataOffset).ToArray();
        int oldA3Size = _tagA3Size, newA3Size = 4 * blocks;
        int delta = newA3Size - oldA3Size;
        if (delta != 0)
        {
            int a3End = _tagA3Off + oldA3Size;
            int newEnd = Math.Max(a3End, headerEnd()) + delta;
            if (newEnd > _dataOffset) throw new InvalidDataException("The new block table does not fit in the container header.");
            // shift every chunk that follows the seek table (into a clean buffer, so nothing of the old table survives)
            var moved = new byte[headerBytes.Length];
            int hEnd = headerEnd();
            Array.Copy(headerBytes, 0, moved, 0, _tagA3Off);                                           // everything before the table
            Array.Copy(headerBytes, a3End, moved, a3End + delta, Math.Max(0, hEnd - a3End));          // chunks after the table, moved
            int tailFrom = Math.Max(hEnd, hEnd + delta);
            if (tailFrom < _dataOffset) Array.Copy(headerBytes, tailFrom, moved, tailFrom, _dataOffset - tailFrom);
            headerBytes = moved;
            foreach (var (pos, off, size) in _tags)
                if (off >= a3End && off < _dataOffset)          // chunks after the seek table; the data chunk stays where it is
                {
                    ulong raw = BinaryPrimitives.ReadUInt64BigEndian(headerBytes.AsSpan(pos));
                    raw = (raw & ~0xFFFFFFFUL) | (uint)(off + delta);
                    BinaryPrimitives.WriteUInt64BigEndian(headerBytes.AsSpan(pos), raw);
                }
        }
        // seek table: start sample of every block
        for (int b = 0; b < blocks; b++) BinaryPrimitives.WriteUInt32BigEndian(headerBytes.AsSpan(_tagA3Off + 4 * b), (uint)(cuts[b] * FrameSamples));
        PatchTagSize(headerBytes, _tagA3TagPos, newA3Size);
        PatchTagSize(headerBytes, _tag55TagPos, blocks * _blockChunk);
        // block count and per-channel sample counts / rate
        BinaryPrimitives.WriteUInt32BigEndian(headerBytes.AsSpan(_tag48Off), (uint)blocks);
        for (int c = 0; c < nch; c++)
        {
            int o = _tag48Off + 12 + 16 * c;
            int trim = Channels[c].TotalFrames * FrameSamples - Channels[c].Samples;       // same encoder delay the original had
            int samples = streams[c].TotalFrames * FrameSamples - trim;
            if (replacements[c] == null) samples = Channels[c].Samples;
            BinaryPrimitives.WriteUInt32BigEndian(headerBytes.AsSpan(o + 4), (uint)samples);
            uint w = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.AsSpan(o + 8));
            if (replacements[c] != null && streams[c].SampleRate > 0 && streams[c].SampleRate != Channels[c].SampleRate)
            {
                BinaryPrimitives.WriteUInt32BigEndian(headerBytes.AsSpan(o + 8), (w & 0xFFFF0000) | (uint)(streams[c].SampleRate & 0xFFFF));
                nl.Add($"Channel {c}: sample rate changed from {Channels[c].SampleRate} to {streams[c].SampleRate} Hz.");
            }
        }

        using var result = new MemoryStream();
        result.Write(headerBytes);
        data.Position = 0; data.CopyTo(result);
        int oldDataEnd = _dataOffset + _dataSize0;
        if (oldDataEnd < _file.Length) result.Write(_file, oldDataEnd, _file.Length - oldDataEnd);   // anything after the data chunk
        notes = nl.ToArray();
        return result.ToArray();
    }

    /// <summary>End of the last chunk that lives in the container header (the data chunk is not part of it).</summary>
    private int headerEnd() { int e = _tagA3Off + _tagA3Size; foreach (var (_, off, size) in _tags) if (off < _dataOffset) e = Math.Max(e, off + size); return e; }

    private static void PatchTagSize(byte[] h, int tagPos, int size)
    {
        ulong raw = BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(tagPos));
        raw = (raw & ~(0xFFFFFFFUL << 28)) | ((ulong)size << 28);
        BinaryPrimitives.WriteUInt64BigEndian(h.AsSpan(tagPos), raw);
    }
}
