using System.Buffers.Binary;
using System.Text;

namespace BetterRPF7.Core.Audio;

/// <summary>Codec byte of an AWC format chunk (values from the console and PC files; see vgmstream's awc.c).</summary>
public static class AwcCodec
{
    public const byte Pcm = 0x01, Ima = 0x04, Xma2 = 0x05, Mpeg = 0x07;
}

/// <summary>One chunk ("tag") of a stream: format 0xFA, data 0x55, seek table 0xA3, markers 0xBD ... Kept as raw bytes.</summary>
public sealed class AwcChunk
{
    public const byte Data = 0x55, Format = 0xFA, SeekTable = 0xA3, Mid = 0x68;
    public byte Type;
    public byte[] Bytes = Array.Empty<byte>();

    /// <summary>Same alignment rules CodeWalker uses when it writes PC archives.</summary>
    public int Align => Type is Data or Mid ? 16 : Type is 0xBD or 0x5A or 0xD9 ? 4 : 0;
    /// <summary>Same ordering CodeWalker uses: headers, seek tables, markers, then audio data last.</summary>
    public int SortOrder => Type switch { Data or Mid => 3, 0xBD or 0x5A or 0xD9 or 0x5C or 0x2B => 2, SeekTable => 1, _ => 0 };
}

/// <summary>The 20 (PC / Xbox 360) or 24 (PS3) byte format chunk of a single sound.</summary>
public sealed class AwcFormat
{
    public uint Samples; public int LoopPoint = -1; public ushort SampleRate; public short Headroom;
    public ushort LoopBegin, LoopEnd, PlayEnd; public byte PlayBegin; public byte Codec;
    public uint? Peak;                                     // present when the chunk is 24 bytes long

    public static AwcFormat Parse(byte[] b, bool bigEndian)
    {
        if (b.Length < 20) throw new InvalidDataException("Format chunk too short.");
        ushort U16(int o) => bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o)) : BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o));
        uint U32(int o) => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o)) : BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
        return new AwcFormat
        {
            Samples = U32(0), LoopPoint = (int)U32(4), SampleRate = U16(8), Headroom = (short)U16(10),
            LoopBegin = U16(12), LoopEnd = U16(14), PlayEnd = U16(16), PlayBegin = b[18], Codec = b[19],
            Peak = b.Length >= 24 ? U32(20) : null
        };
    }

    public byte[] ToBytes(bool bigEndian)
    {
        var b = new byte[Peak.HasValue ? 24 : 20];
        void W16(int o, ushort v) { if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(o), v); else BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), v); }
        void W32(int o, uint v) { if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o), v); else BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v); }
        W32(0, Samples); W32(4, (uint)LoopPoint); W16(8, SampleRate); W16(10, (ushort)Headroom);
        W16(12, LoopBegin); W16(14, LoopEnd); W16(16, PlayEnd); b[18] = PlayBegin; b[19] = Codec;
        if (Peak.HasValue) W32(20, Peak.Value);
        return b;
    }
}

public sealed class AwcStreamEntry
{
    public uint Id;                                        // 29-bit name hash
    public List<AwcChunk> Chunks = new();
    public AwcChunk? Find(byte type) => Chunks.FirstOrDefault(c => c.Type == type);
    public byte[]? Audio => Find(AwcChunk.Data)?.Bytes;
}

/// <summary>
/// Reader and writer for AWC (Audio Wave Container) sound packs in either byte order: PC (little endian, "ADAT"),
/// Xbox 360 / PS3 (big endian, "TADA"). Layout, as documented by vgmstream and CodeWalker:
///   header: magic, u32 flags|version, u32 stream count, u32 data offset
///   [u16 first-chunk index per stream when flag 0x00010000]
///   u32 per stream: 29-bit name hash + 3-bit chunk count
///   u64 per chunk:  8-bit type, 28-bit size, 28-bit absolute offset
///   chunk data (data chunks 16-byte aligned).
/// Only sound packs (sfx) are editable; music containers (first id 0) and encrypted files are rejected.
/// </summary>
public sealed class AwcContainer
{
    public bool BigEndian { get; private set; }
    public uint Flags32 { get; private set; } = 0xFF010001;
    public List<AwcStreamEntry> Streams { get; } = new();

    public static AwcContainer Parse(byte[] d)
    {
        if (d.Length < 16) throw new InvalidDataException("AWC too short.");
        string magic = Encoding.ASCII.GetString(d, 0, 4);
        bool be = magic == "TADA";
        if (!be && magic != "ADAT") throw new InvalidDataException($"Not an AWC (magic '{magic}').");

        uint U32(int o) => be ? BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o)) : BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o));
        ulong U64(int o) => be ? BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(o)) : BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(o));

        var awc = new AwcContainer { BigEndian = be, Flags32 = U32(4) };
        uint flags = awc.Flags32;
        if ((flags & 0xFF00FFFF) != 0xFF000001) throw new NotSupportedException($"Unknown AWC flags 0x{flags:X8}.");
        if ((flags & 0x00080000) != 0 || (flags & 0x00040000) != 0)
            throw new NotSupportedException("Encrypted or multichannel (music) AWC files cannot be edited.");

        int count = (int)U32(8);
        if (count < 0 || count > 100000) throw new InvalidDataException("Implausible stream count.");
        int off = 0x10;
        if ((flags & 0x00010000) != 0) off += 2 * count;

        var infos = new List<(uint id, int tags)>();
        for (int i = 0; i < count; i++) { uint v = U32(off); infos.Add((v & 0x1FFFFFFF, (int)(v >> 29))); off += 4; }
        if (count > 0 && infos[0].id == 0) throw new NotSupportedException("This is a music (multichannel) AWC; only sound packs can be edited.");

        foreach (var (id, tags) in infos)
        {
            var s = new AwcStreamEntry { Id = id };
            for (int t = 0; t < tags; t++)
            {
                ulong raw = U64(off); off += 8;
                byte type = (byte)(raw >> 56); int size = (int)((raw >> 28) & 0x0FFFFFFF), offset = (int)(raw & 0x0FFFFFFF);
                if (offset < 0 || size < 0 || (long)offset + size > d.Length) throw new InvalidDataException("Chunk points outside the file.");
                s.Chunks.Add(new AwcChunk { Type = type, Bytes = d.AsSpan(offset, size).ToArray() });
            }
            awc.Streams.Add(s);
        }
        return awc;
    }

    public static AwcContainer CreateEmpty(bool bigEndian) => new() { BigEndian = bigEndian, Flags32 = 0xFF010001 };

    public byte[] ToBytes()
    {
        bool be = BigEndian;
        var streams = Streams.OrderBy(s => s.Id).ToList();               // streams are ordered by hash
        bool indices = (Flags32 & 0x00010000) != 0;
        int count = streams.Count;
        int headerEnd = 16 + (indices ? 2 * count : 0) + 4 * count + 8 * streams.Sum(s => s.Chunks.Count);

        // lay out chunk data: sorted by type group, aligned
        var all = streams.SelectMany(s => s.Chunks.Select(c => (s, c))).ToList();
        var order = all.Select((x, i) => (x.s, x.c, i)).OrderBy(x => x.c.SortOrder).ThenBy(x => x.i).ToList();
        var offsets = new Dictionary<AwcChunk, int>();
        int pos = headerEnd;
        foreach (var (_, c, _) in order)
        {
            if (c.Align > 0) pos = (pos + c.Align - 1) / c.Align * c.Align;
            offsets[c] = pos; pos += c.Bytes.Length;
        }
        if (pos > 0x0FFFFFFF) throw new InvalidDataException("AWC exceeds the 256 MB chunk offset limit.");

        var buf = new byte[pos];
        void W16(int o, ushort v) { if (be) BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(o), v); else BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(o), v); }
        void W32(int o, uint v) { if (be) BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(o), v); else BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(o), v); }
        void W64(int o, ulong v) { if (be) BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(o), v); else BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(o), v); }

        Encoding.ASCII.GetBytes(be ? "TADA" : "ADAT").CopyTo(buf, 0);
        W32(4, Flags32); W32(8, (uint)count); W32(12, (uint)headerEnd);
        int p = 16;
        if (indices) { int first = 0; foreach (var s in streams) { W16(p, (ushort)first); first += s.Chunks.Count; p += 2; } }
        foreach (var s in streams) { if (s.Chunks.Count > 7) throw new InvalidDataException("A stream can have at most 7 chunks."); W32(p, (s.Id & 0x1FFFFFFF) | ((uint)s.Chunks.Count << 29)); p += 4; }
        foreach (var s in streams)
            foreach (var c in s.Chunks)
            {
                if (c.Bytes.Length > 0x0FFFFFFF) throw new InvalidDataException("Chunk too large.");
                W64(p, ((ulong)c.Type << 56) | ((ulong)c.Bytes.Length << 28) | (uint)offsets[c]); p += 8;
            }
        foreach (var (_, c, _) in order) c.Bytes.CopyTo(buf, offsets[c]);
        return buf;
    }

    // ------------------------------------------------------------------ high level helpers

    /// <summary>Joaat hash of the lower-case name, masked to the 29 bits an AWC stream id has (the usual way streams are named).</summary>
    public static uint HashName(string name)
    {
        uint h = 0;
        foreach (char ch in name.ToLowerInvariant()) { h += (byte)ch; h += h << 10; h ^= h >> 6; }
        h += h << 3; h ^= h >> 11; h += h << 15;
        return h & 0x1FFFFFFF;
    }

    public AwcFormat? FormatOf(AwcStreamEntry s) => s.Find(AwcChunk.Format) is { } c ? AwcFormat.Parse(c.Bytes, BigEndian) : null;

    /// <summary>Replaces (or creates) the audio of a stream: format + data (+ seek table), keeping its other chunks.</summary>
    public void SetAudio(AwcStreamEntry s, AwcFormat fmt, byte[] data, byte[]? seekTable)
    {
        void Put(byte type, byte[] bytes)
        {
            var c = s.Find(type);
            if (c == null) { s.Chunks.Add(new AwcChunk { Type = type, Bytes = bytes }); } else c.Bytes = bytes;
        }
        if (s.Find(AwcChunk.Format) is { } old && old.Bytes.Length >= 24 && !fmt.Peak.HasValue) fmt.Peak = 0;    // keep the template's chunk size
        Put(AwcChunk.Format, fmt.ToBytes(BigEndian));
        Put(AwcChunk.Data, data);
        if (seekTable != null) Put(AwcChunk.SeekTable, seekTable);
        else s.Chunks.RemoveAll(c => c.Type == AwcChunk.SeekTable);
    }

    public AwcStreamEntry AddStream(uint id, AwcFormat fmt, byte[] data, byte[]? seekTable)
    {
        id &= 0x1FFFFFFF;
        if (id == 0) throw new ArgumentException("Stream id 0 is reserved for music containers.");
        if (Streams.Any(s => s.Id == id)) throw new InvalidOperationException($"A stream with id 0x{id:X8} already exists.");
        var tmpl = Streams.Select(s => s.Find(AwcChunk.Format)).FirstOrDefault(c => c != null);
        if (tmpl != null && tmpl.Bytes.Length >= 24 && !fmt.Peak.HasValue) fmt.Peak = 0;          // same format-chunk size as the rest of the file
        var e = new AwcStreamEntry { Id = id };
        SetAudio(e, fmt, data, seekTable);
        Streams.Add(e);
        Streams.Sort((a, b) => a.Id.CompareTo(b.Id));
        return e;
    }
}
