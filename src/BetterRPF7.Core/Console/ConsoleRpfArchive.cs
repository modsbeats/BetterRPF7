using System.Buffers.Binary;
using System.Text;
using BetterRPF7.Core.Compression;
using BetterRPF7.Core.Crypto;
using BetterRPF7.Core.Model;

namespace BetterRPF7.Core.Console;

/// <summary>
/// Reader for console (Xbox 360 / PS3) RPF7 archives. Header and entry table are big endian.
/// Entry layout (16 bytes, BE):  [res:1|offset/512:23] [size:24] [nameOff:16] [f5:32] [f6:32]
///   directory: offset == 0x7FFFFF, f5 = first child index, f6 = child count
///   file:      size==0 -> stored raw (f5 = size); else compressed (f5 = uncompressed, f6 = encrypted)
///   resource:  f5 = system flags, f6 = graphics flags, payload starts 0x10 after offset
/// Layout knowledge follows LibertyV (GPL-3.0).
/// </summary>
public sealed class ConsoleRpfArchive : IRpfArchive, IRpfEditor
{
    private const uint FlagOpen = 0x4E45504F;      // "OPEN" => entry table not encrypted

    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private readonly long _start;
    private readonly object _lock;

    public GamePlatform Platform { get; }
    public RpfNode Root { get; }
    public string FilePath { get; }
    public int EntryCount { get; }
    public bool TableEncrypted { get; }

    public ConsoleRpfArchive(string path) : this(File.OpenRead(path), 0, Path.GetFileName(path), path, true, new object()) { }

    private ConsoleRpfArchive(Stream stream, long start, string name, string path, bool owns, object sync)
    {
        _stream = stream; _start = start; _ownsStream = owns; _lock = sync; FilePath = path;

        var hdr = ReadAt(0, 16);
        if (Encoding.ASCII.GetString(hdr, 0, 4) != "RPF7")
            throw new InvalidDataException("Not an RPF7 archive (bad magic).");

        EntryCount = (int)BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(4));
        uint info = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(8));
        uint flag = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(12));

        int shift = (int)((info >> 28) & 7);
        int namesLen = (int)(info & 0x0FFFFFFF);
        if (EntryCount <= 0 || EntryCount > 0x400000) throw new InvalidDataException($"Implausible entry count {EntryCount}.");

        TableEncrypted = flag != FlagOpen;
        int rounds = (flag >> 28) == 0xF ? 16 : 1;

        var table = ReadAt(16, EntryCount * 16 + namesLen);
        if (TableEncrypted)
        {
            Platform = DetectPlatform(flag, info, table, rounds);
            RageAes.DecryptInPlace(table, 0, table.Length, KeyStore.Get(Platform), rounds);
        }
        else
        {
            Platform = ((info >> 31) & 1) == 1 ? GamePlatform.Xbox360 : GamePlatform.PS3;
        }

        var names = new ReadOnlyMemory<byte>(table, EntryCount * 16, namesLen);
        var visited = new bool[EntryCount];
        Root = ParseEntry(table, names, shift, 0, null, visited, name);
        if (Root.Kind != RpfNodeKind.Directory)
            throw new InvalidDataException("Root entry is not a directory (wrong AES key?).");
        // The root of an archive is shown as an RPF node.
        Root = Retag(Root, name);
    }

    /// <summary>
    /// Real archives do not reliably carry the platform bit (both samples have it clear), so the platform is
    /// taken from the flag hint and then CONFIRMED by decrypting the root entry with that platform's key:
    /// a correct key yields the directory marker 7F FF FF.
    /// </summary>
    private static GamePlatform DetectPlatform(uint flag, uint info, byte[] table, int rounds)
    {
        var order = new List<GamePlatform>();
        if (flag == RpfSniffer.FlagXbox360) order.Add(GamePlatform.Xbox360);
        else if (flag == RpfSniffer.FlagPs3) order.Add(GamePlatform.PS3);
        order.Add(((info >> 31) & 1) == 1 ? GamePlatform.Xbox360 : GamePlatform.PS3);
        order.Add(GamePlatform.Xbox360); order.Add(GamePlatform.PS3);

        GamePlatform? firstWithKey = null;
        foreach (var p in order.Distinct())
        {
            if (!KeyStore.Has(p)) continue;
            firstWithKey ??= p;
            var probe = table.AsSpan(0, 16).ToArray();
            RageAes.DecryptInPlace(probe, 0, 16, KeyStore.Get(p), rounds);
            if (probe[0] == 0x7F && probe[1] == 0xFF && probe[2] == 0xFF) return p;
        }
        if (firstWithKey == null) throw new MissingKeyException(order[0]);
        throw new InvalidDataException("Entry table does not decrypt with the loaded Xbox 360 / PS3 keys (wrong key or unsupported archive).");
    }

    private static RpfNode Retag(RpfNode dir, string name)
    {
        var r = new RpfNode { Name = name, Kind = RpfNodeKind.Rpf, Platform = dir.Platform, Archive = dir.Archive, Size = dir.Size };
        foreach (var c in dir.Children) { c.Parent = r; r.Children.Add(c); }
        return r;
    }

    private byte[] ReadAt(long relative, int count)
    {
        var buf = new byte[count];
        lock (_lock)
        {
            _stream.Position = _start + relative;
            _stream.ReadExactly(buf, 0, count);
        }
        return buf;
    }

    private RpfNode ParseEntry(byte[] table, ReadOnlyMemory<byte> names, int shift, int index, RpfNode? parent, bool[] visited, string? forcedName = null)
    {
        if ((uint)index >= (uint)EntryCount) throw new InvalidDataException($"Entry index {index} out of range.");
        if (visited[index]) throw new InvalidDataException("Entry referenced twice (corrupt table or wrong key).");
        visited[index] = true;

        var e = table.AsSpan(index * 16, 16);
        uint w0 = (uint)(e[0] << 16 | e[1] << 8 | e[2]);
        bool isRes = (w0 >> 23 & 1) == 1;
        uint off23 = w0 & 0x7FFFFF;
        uint size = (uint)(e[3] << 16 | e[4] << 8 | e[5]);
        int nameOff = (e[6] << 8 | e[7]) << shift;
        uint f5 = BinaryPrimitives.ReadUInt32BigEndian(e.Slice(8));
        uint f6 = BinaryPrimitives.ReadUInt32BigEndian(e.Slice(12));

        string name = forcedName ?? ReadName(names.Span, nameOff);

        if (off23 == 0x7FFFFF)
        {
            var dir = new RpfNode { Name = name, Kind = RpfNodeKind.Directory, Parent = parent, Platform = Platform, Archive = this };
            if (f5 > int.MaxValue || f6 > int.MaxValue || (long)f5 + f6 > EntryCount)
                throw new InvalidDataException("Invalid directory range.");
            for (int i = 0; i < (int)f6; i++)
                dir.Children.Add(ParseEntry(table, names, shift, (int)f5 + i, dir, visited));
            return dir;
        }

        long offset = (long)off23 << 9;
        if (isRes)
        {
            var n = new RpfNode
            {
                Name = name, Kind = RpfNodeKind.Resource, Parent = parent, Platform = Platform, Archive = this,
                Offset = offset, CompressedSize = size, IsCompressed = true,
                SystemFlags = f5, GraphicsFlags = f6,
                ResourceVersion = ResourceFlags.Version(f5, f6),
                Size = ResourceFlags.SystemSize(f5, Platform) + (long)ResourceFlags.GraphicsSize(f6, Platform),
                IsEncrypted = IsEncryptedResource(name)
            };
            return n;
        }

        bool compressed = size != 0;
        var file = new RpfNode
        {
            Name = name, Kind = RpfNodeKind.Binary, Parent = parent, Platform = Platform, Archive = this,
            Offset = offset, IsCompressed = compressed,
            CompressedSize = compressed ? size : f5,
            Size = f5,
            IsEncrypted = compressed && f6 != 0
        };

        if (name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) && !compressed)
            return TryAttachNested(file) ?? file;
        return file;
    }

    private RpfNode? TryAttachNested(RpfNode file)
    {
        try
        {
            var child = new ConsoleRpfArchive(_stream, _start + file.Offset, file.Name, FilePath, false, _lock);
            var sub = child.Root;
            // Re-home the nested root contents under this file node (turn it into an RPF node).
            var rpfNode = new RpfNode
            {
                Name = file.Name, Kind = RpfNodeKind.Rpf, Parent = file.Parent, Platform = child.Platform,
                Archive = child, Offset = file.Offset, Size = file.Size, CompressedSize = file.CompressedSize
            };
            foreach (var c in sub.Children) { c.Parent = rpfNode; rpfNode.Children.Add(c); }
            return rpfNode;
        }
        catch
        {
            // keep as a plain binary; the user can still extract it
            return null;
        }
    }

    private static string ReadName(ReadOnlySpan<byte> names, int off)
    {
        if ((uint)off >= (uint)names.Length) throw new InvalidDataException("Name offset out of range.");
        int end = names.Slice(off).IndexOf((byte)0);
        if (end < 0) end = names.Length - off;
        return Encoding.ASCII.GetString(names.Slice(off, end));
    }

    // Only scripts (xsc/csc) carry an extra AES layer on top of compression.
    private static bool IsEncryptedResource(string name)
    {
        var ext = Path.GetExtension(name);
        return ext.Length >= 4 && ext.AsSpan(2).Equals("sc", StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- extraction

    /// <summary>The bytes exactly as stored in the archive (no decrypt, no decompress, resource header excluded).</summary>
    internal byte[] ReadStored(RpfNode node) => node.Kind switch
    {
        RpfNodeKind.Resource => ReadAt(node.Offset + 0x10, (int)node.CompressedSize - 0x10),
        RpfNodeKind.Rpf => ReadAt(node.Offset, (int)node.Size),
        _ => ReadAt(node.Offset, (int)node.CompressedSize)
    };

    // ---------------------------------------------------------------- editing (in-memory tree, then Save)

    public bool WritesInPlace => false;
    public bool IsModified { get; private set; }

    /// <summary>Replaces the content of a file. Resources take a full RSC7 container; plain files take raw bytes.</summary>
    public void ReplaceFile(RpfNode node, byte[] content)
    {
        if (node.IsDirectoryLike && node.Kind == RpfNodeKind.Directory) throw new InvalidOperationException("Cannot replace a folder with a file.");
        if (node.Kind == RpfNodeKind.Resource)
        {
            var (ver, sys, gfx, payload) = ConsoleRpfWriter.ParseContainer(content, node.Name);
            node.ResourceVersion = ver; node.SystemFlags = sys; node.GraphicsFlags = gfx;
            node.CompressedSize = payload.Length + 16;
            node.Size = ResourceFlags.SystemSize(sys, node.Platform) + (long)ResourceFlags.GraphicsSize(gfx, node.Platform);
        }
        else
        {
            node.Size = content.Length; node.CompressedSize = content.Length; node.IsCompressed = false; node.IsEncrypted = false;
            if (node.Kind == RpfNodeKind.Rpf) node.Children.Clear();   // replaced wholesale as raw bytes
        }
        node.Tag = new PendingFile(content);
        IsModified = true;
    }

    /// <summary>Adds a file. A name that looks like a console resource (.x?? / .c??) with an RSC7 header becomes a resource.</summary>
    public RpfNode AddFile(RpfNode dir, string name, byte[] content)
    {
        if (!dir.IsDirectoryLike) throw new InvalidOperationException("Target is not a folder.");
        if (dir.Children.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"'{name}' already exists in {dir.Name}. Use Replace instead.");
        var plat = dir.Platform != GamePlatform.Unknown ? dir.Platform : Platform;
        bool res = IsConsoleResourceName(name) && content.Length >= 16 && Encoding.ASCII.GetString(content, 0, 4) is "RSC7" or "7CSR";
        var node = new RpfNode { Name = name, Kind = res ? RpfNodeKind.Resource : RpfNodeKind.Binary, Parent = dir, Platform = plat, Archive = dir.Archive ?? this };
        dir.Children.Add(node);
        ReplaceFile(node, content);
        return node;
    }

    /// <summary>Creates a new empty archive file for Xbox 360 or PS3 and opens it.</summary>
    public static ConsoleRpfArchive CreateNew(string path, GamePlatform platform, bool encrypt = true)
    {
        if (File.Exists(path)) throw new IOException($"'{path}' already exists.");
        File.WriteAllBytes(path, ConsoleRpfWriter.CreateEmpty(platform, encrypt));
        return new ConsoleRpfArchive(path);
    }

    public RpfNode AddRpf(RpfNode dir, string name)
    {
        if (!dir.IsDirectoryLike) throw new InvalidOperationException("Target is not a folder.");
        if (!name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) name += ".rpf";
        if (dir.Children.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"'{name}' already exists.");
        var node = new RpfNode { Name = name, Kind = RpfNodeKind.Rpf, Parent = dir, Platform = Platform, Archive = this };
        dir.Children.Add(node);
        IsModified = true;
        return node;
    }

    public RpfNode AddFolder(RpfNode dir, string name)
    {
        if (!dir.IsDirectoryLike) throw new InvalidOperationException("Target is not a folder.");
        if (dir.Children.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"'{name}' already exists.");
        var node = new RpfNode { Name = name, Kind = RpfNodeKind.Directory, Parent = dir, Platform = dir.Platform, Archive = dir.Archive ?? this };
        dir.Children.Add(node);
        IsModified = true;
        return node;
    }

    public void Delete(RpfNode node)
    {
        if (node.Parent == null) throw new InvalidOperationException("Cannot delete the archive root.");
        node.Parent.Children.Remove(node);
        node.Parent = null;
        IsModified = true;
    }

    public void Rename(RpfNode node, string newName)
    {
        if (node.Parent != null && node.Parent.Children.Any(c => c != node && string.Equals(c.Name, newName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"'{newName}' already exists.");
        // Name is init-only on purpose elsewhere; renaming swaps in an equivalent node.
        var clone = new RpfNode
        {
            Name = newName, Kind = node.Kind, Parent = node.Parent, Platform = node.Platform, Archive = node.Archive, Tag = node.Tag,
            Size = node.Size, CompressedSize = node.CompressedSize, Offset = node.Offset, IsCompressed = node.IsCompressed,
            IsEncrypted = node.IsEncrypted, ResourceVersion = node.ResourceVersion, SystemFlags = node.SystemFlags, GraphicsFlags = node.GraphicsFlags
        };
        foreach (var c in node.Children) { c.Parent = clone; clone.Children.Add(c); }
        if (node.Parent != null) { int i = node.Parent.Children.IndexOf(node); node.Parent.Children[i] = clone; }
        IsModified = true;
    }

    private static bool IsConsoleResourceName(string name)
    {
        var ext = Path.GetExtension(name);
        return ext.Length >= 4 && (char.ToLowerInvariant(ext[1]) is 'x' or 'c');
    }

    /// <summary>Writes the (edited) archive to a NEW file. The source stays open and untouched.</summary>
    public void SaveAs(string path)
    {
        if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(FilePath), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Save to a different file; the source archive is still open.");
        var bytes = ConsoleRpfWriter.Build(Root);
        File.WriteAllBytes(path, bytes);
    }

    public byte[] ExtractRaw(RpfNode node)
    {
        if (node.Kind == RpfNodeKind.Resource)
        {
            var payload = ReadAt(node.Offset + 0x10, (int)node.CompressedSize - 0x10);
            var hdr = new byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(0), 0x37435352);   // real console files store the magic big endian: 37 43 53 52
            BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(4), node.ResourceVersion);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(8), node.SystemFlags);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(12), node.GraphicsFlags);
            return hdr.Concat(payload).ToArray();
        }
        return ReadAt(node.Offset, (int)node.CompressedSize);
    }

    public byte[] Extract(RpfNode node)
    {
        switch (node.Kind)
        {
            case RpfNodeKind.Resource:
            {
                var raw = ReadAt(node.Offset + 0x10, (int)node.CompressedSize - 0x10);
                if (node.IsEncrypted) RageAes.DecryptInPlace(raw, 0, raw.Length, KeyStore.Get(Platform));
                return Inflate(raw, (int)node.Size);
            }
            case RpfNodeKind.Binary:
            {
                var raw = ReadAt(node.Offset, (int)node.CompressedSize);
                if (!node.IsCompressed) return raw;
                if (node.IsEncrypted) RageAes.DecryptInPlace(raw, 0, raw.Length, KeyStore.Get(Platform));
                return Inflate(raw, (int)node.Size);
            }
            case RpfNodeKind.Rpf:
                return ReadAt(node.Offset, (int)node.Size);
            default:
                throw new InvalidOperationException("Directories cannot be extracted as a single file.");
        }
    }

    private byte[] Inflate(byte[] raw, int expected) =>
        Platform == GamePlatform.PS3
            ? Decompressor.Deflate(raw, 0, raw.Length, expected)
            : Decompressor.XMem(raw, 0, raw.Length, expected);

    public void Dispose()
    {
        if (_ownsStream) _stream.Dispose();
    }
}

public static class ResourceFlags
{
    public static uint Version(uint sys, uint gfx) => ((gfx >> 28) & 0xF) | (((sys >> 28) & 0xF) << 4);

    public static int SizeFromFlag(uint flag, int baseSize)
    {
        baseSize <<= (int)(flag & 0xF);
        int size = (int)((((flag >> 17) & 0x7F) + (((flag >> 11) & 0x3F) << 1) + (((flag >> 7) & 0xF) << 2)
                         + (((flag >> 5) & 0x3) << 3) + (((flag >> 4) & 0x1) << 4)) * baseSize);
        for (int i = 0; i < 4; i++)
            if (((flag >> (24 + i)) & 1) == 1) size += baseSize >> (1 + i);
        return size;
    }

    public static int SystemSize(uint flag, GamePlatform p) => SizeFromFlag(flag, p == GamePlatform.PS3 ? 0x1000 : 0x2000);
    public static int GraphicsSize(uint flag, GamePlatform p) => SizeFromFlag(flag, p == GamePlatform.PS3 ? 0x1580 : 0x2000);
}
