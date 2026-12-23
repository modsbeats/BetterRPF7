using System.Buffers.Binary;
using System.Text;
using BetterRPF7.Core.Compression;
using BetterRPF7.Core.Crypto;
using BetterRPF7.Core.Model;

namespace BetterRPF7.Core.Console;

/// <summary>New or replaced content for a node. For resources <see cref="Content"/> is a complete RSC7 container
/// (16-byte header + payload exactly as it should be stored, i.e. already compressed for the target platform).</summary>
public sealed record PendingFile(byte[] Content);

/// <summary>
/// Rebuilds a console (Xbox 360 / PS3) RPF7 from an <see cref="RpfNode"/> tree. Unchanged files are copied
/// byte-for-byte in their stored (compressed/encrypted) form, so nothing is recompressed needlessly.
/// New plain files are deflated on PS3 and LZX-compressed on Xbox 360 through <see cref="XboxCompressor"/>
/// (stored uncompressed when that helper is not installed, which the game also accepts). Resources must arrive already compressed.
/// </summary>
public static class ConsoleRpfWriter
{
    private sealed class Entry
    {
        public RpfNode Node = null!;
        public string Name = "";
        public bool IsDir;
        public bool IsRes;
        public int FirstChild, ChildCount;
        public byte[]? Blob;
        public uint Size, F5, F6;
        public int NameOff;
        public long DataOffset;
    }

    /// <summary>A valid, empty RPF7 (root entry only). With the platform key this reproduces a real empty console archive byte for byte.</summary>
    public static byte[] CreateEmpty(GamePlatform platform, bool encrypt = true)
    {
        if (!platform.IsConsole()) throw new ArgumentException("Console platforms only.", nameof(platform));
        var root = new RpfNode { Name = "/", Kind = RpfNodeKind.Rpf, Platform = platform };
        return BuildArchive(root, platform, encrypt);
    }

    public static byte[] Build(RpfNode root)
    {
        var arch = root.Archive as ConsoleRpfArchive ?? throw new InvalidOperationException("Root does not belong to a console archive.");
        return BuildArchive(root, arch.Platform, arch.TableEncrypted);
    }

    private static byte[] BuildArchive(RpfNode root, GamePlatform plat, bool encrypt)
    {
        // ---- 1. flatten, children contiguous (BFS)
        var entries = new List<Entry> { new() { Node = root, Name = "/", IsDir = true } };
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (!e.IsDir) continue;
            var kids = e.Node.Children.OrderBy(c => c.Name, StringComparer.Ordinal).ToList();   // same order LibertyV writes (ordinal, case-sensitive)
            e.FirstChild = entries.Count;
            e.ChildCount = kids.Count;
            foreach (var k in kids)
            {
                var child = new Entry { Node = k, Name = k.Name, IsDir = k.Kind == RpfNodeKind.Directory };
                entries.Add(child);
            }
        }

        // ---- 2. produce blobs
        foreach (var e in entries.Where(x => !x.IsDir)) PrepareBlob(e, plat);

        // ---- 3. names table (aligned so offsets fit in 16 bits)
        int shift = 0; byte[] names = Array.Empty<byte>();
        for (; shift <= 7; shift++)
        {
            var ms = new MemoryStream(); var map = new Dictionary<string, int>();
            bool ok = true;
            foreach (var e in entries)
            {
                if (!map.TryGetValue(e.Name, out int off))
                {
                    while (ms.Length % (1 << shift) != 0) ms.WriteByte(0);
                    off = (int)ms.Length; map[e.Name] = off;
                    ms.Write(Encoding.ASCII.GetBytes(e.Name)); ms.WriteByte(0);
                }
                e.NameOff = off;
                if ((off >> shift) > 0xFFFF) { ok = false; break; }
            }
            if (!ok) continue;
            while (ms.Length % 16 != 0) ms.WriteByte(0);
            names = ms.ToArray();
            break;
        }
        if (names.Length == 0) throw new InvalidDataException("Name table too large.");

        // ---- 4. layout
        int tableLen = entries.Count * 16 + names.Length;
        long cursor = Align512(16 + tableLen);
        foreach (var e in entries.Where(x => x.Blob != null))
        {
            e.DataOffset = cursor;
            cursor = Align512(cursor + e.Blob!.Length);
        }
        if (cursor >> 9 >= 0x7FFFFF) throw new InvalidDataException("Archive exceeds the 4 GB RPF7 limit.");

        // ---- 5. table
        var table = new byte[tableLen];
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i]; var s = table.AsSpan(i * 16, 16);
            uint off23 = e.IsDir ? 0x7FFFFF : (uint)(e.DataOffset >> 9);
            uint w0 = off23 | (e.IsRes ? 1u << 23 : 0);
            s[0] = (byte)(w0 >> 16); s[1] = (byte)(w0 >> 8); s[2] = (byte)w0;
            uint size = e.IsDir ? 0 : e.Size;
            if (size > 0xFFFFFF) throw new InvalidDataException($"'{e.Name}' is too large for an RPF7 entry (16 MB stored limit).");
            s[3] = (byte)(size >> 16); s[4] = (byte)(size >> 8); s[5] = (byte)size;
            int no = e.NameOff >> shift;
            s[6] = (byte)(no >> 8); s[7] = (byte)no;
            BinaryPrimitives.WriteUInt32BigEndian(s[8..], e.IsDir ? (uint)e.FirstChild : e.F5);
            BinaryPrimitives.WriteUInt32BigEndian(s[12..], e.IsDir ? (uint)e.ChildCount : e.F6);
        }
        names.CopyTo(table, entries.Count * 16);
        if (encrypt) RageAes.EncryptInPlace(table, 0, table.Length, KeyStore.Get(plat));

        // ---- 6. assemble
        var file = new byte[cursor];
        Encoding.ASCII.GetBytes("RPF7").CopyTo(file, 0);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(4), (uint)entries.Count);
        uint info = (uint)names.Length | ((uint)shift << 28);
        // Platform bit (bit 31 of this word): 1 = Xbox 360, 0 = PS3. LibertyV (and other RPF7 tools) check it on EVERY
        // archive, encrypted or not, and refuse an Xbox 360 RPF without it ("Invalid platform bit"). It used to be written
        // only for OPEN archives, so every saved encrypted Xbox 360 RPF failed to load.
        if (plat == GamePlatform.Xbox360) info |= 1u << 31;
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(8), info);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(12), !encrypt ? 0x4E45504Fu : plat == GamePlatform.Xbox360 ? 0x0FFFFFF7u : 0x0FFFFFF8u);
        table.CopyTo(file, 16);
        foreach (var e in entries.Where(x => x.Blob != null)) e.Blob!.CopyTo(file, e.DataOffset);
        return file;
    }

    private static long Align512(long v) => (v + 511) / 512 * 512;

    private static void PrepareBlob(Entry e, GamePlatform plat)
    {
        var n = e.Node;
        var pending = n.Tag as PendingFile;

        // nested archive: rebuild recursively and store raw
        if (n.Kind == RpfNodeKind.Rpf && pending == null)
        {
            bool enc = (n.Archive as ConsoleRpfArchive)?.TableEncrypted ?? true;
            e.Blob = BuildArchive(n, plat, enc);
            e.Size = 0; e.F5 = (uint)e.Blob.Length; e.F6 = 0;
            return;
        }

        if (n.Kind == RpfNodeKind.Resource)
        {
            e.IsRes = true;
            if (pending != null)
            {
                var (ver, sys, gfx, payload) = ParseContainer(pending.Content, n.Name);
                e.Blob = MakeResourceBlob(ver, sys, gfx, payload);
                e.Size = (uint)e.Blob.Length; e.F5 = sys; e.F6 = gfx;
            }
            else
            {
                var payload = ((ConsoleRpfArchive)n.Archive!).ReadStored(n);
                e.Blob = MakeResourceBlob(n.ResourceVersion, n.SystemFlags, n.GraphicsFlags, payload);
                e.Size = (uint)e.Blob.Length; e.F5 = n.SystemFlags; e.F6 = n.GraphicsFlags;
            }
            return;
        }

        // plain binary (also nested Rpf replaced wholesale)
        if (pending != null)
        {
            var raw = pending.Content;
            // The stored-size field has 24 bits (16 MB). Bigger files are stored uncompressed (the real size then goes in the 32-bit
            // field, which is how the game stores big audio). Audio containers are already compressed audio: never recompressed.
            bool tryCompress = raw.Length > 16 && raw.Length <= 0xFFFFFF && !e.Name.EndsWith(".awc", StringComparison.OrdinalIgnoreCase);
            if (!tryCompress) { }
            else if (plat == GamePlatform.PS3)
            {
                var z = Decompressor.DeflateCompress(raw);
                if (z.Length < raw.Length) { e.Blob = z; e.Size = (uint)z.Length; e.F5 = (uint)raw.Length; e.F6 = 0; return; }
            }
            else if (plat == GamePlatform.Xbox360)
            {
                var x = XboxCompressor.TryCompress(raw);          // xcompress.dll via the x86 helper
                if (x != null && x.Length < raw.Length) { e.Blob = x; e.Size = (uint)x.Length; e.F5 = (uint)raw.Length; e.F6 = 0; return; }
            }
            e.Blob = raw; e.Size = 0; e.F5 = (uint)raw.Length; e.F6 = 0;
        }
        else
        {
            var stored = ((ConsoleRpfArchive)n.Archive!).ReadStored(n);
            e.Blob = stored;
            if (n.IsCompressed) { e.Size = (uint)stored.Length; e.F5 = (uint)n.Size; e.F6 = n.IsEncrypted ? 1u : 0u; }
            else { e.Size = 0; e.F5 = (uint)stored.Length; e.F6 = 0; }
        }
    }

    private static byte[] MakeResourceBlob(uint version, uint sys, uint gfx, byte[] payload)
    {
        var b = new byte[16 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(0), 0x37435352);   // matches real archives: 37 43 53 52
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), version);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), sys);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(12), gfx);
        payload.CopyTo(b, 16);
        return b;
    }

    /// <summary>Reads a console RSC7 container: magic "RSC7" (or byte-swapped), then version, system and graphics flags (big endian).</summary>
    public static (uint version, uint sys, uint gfx, byte[] payload) ParseContainer(byte[] file, string nameForErrors)
    {
        if (file.Length < 16) throw new InvalidDataException($"'{nameForErrors}': too short to be an RSC7 container.");
        string magic = Encoding.ASCII.GetString(file, 0, 4);
        if (magic != "RSC7" && magic != "7CSR")
            throw new InvalidDataException($"'{nameForErrors}': not an RSC7 container (magic '{magic}').");
        uint version = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(4));
        uint sys = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(8));
        uint gfx = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(12));
        return (version, sys, gfx, file.AsSpan(16).ToArray());
    }
}
