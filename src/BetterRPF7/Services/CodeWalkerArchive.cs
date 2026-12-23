using BetterRPF7.Core;
using System.IO;
using BetterRPF7.Core.Model;
using CodeWalker.GameFiles;

namespace BetterRPF7.Services;

/// <summary>
/// PC (Legacy + Enhanced) archives through CodeWalker.Core. Produces the same RpfNode tree as the
/// console reader so the UI does not care where the data came from.
/// </summary>
public sealed class CodeWalkerArchive : IRpfArchive, IRpfEditor
{
    private static bool _keysLoaded;
    private static bool _keysGen9;

    private readonly RpfFile _rpf;
    private readonly bool _enhanced;
    private readonly Action<string>? _log;
    /// <summary>Where the GTA V folder of each edition is configured (Settings); used to load the keys the moment an encrypted entry is read.</summary>
    public static Func<bool, string>? GtaFolderProvider { get; set; }
    public GamePlatform Platform { get; }
    public RpfNode Root { get; private set; }
    public string FilePath { get; }

    /// <summary>Loads AES/NG keys by scanning the user's gta5.exe / gta5_enhanced.exe (same approach as CodeWalker).</summary>
    public static void EnsureKeys(string gtaFolder, bool enhanced, Action<string>? log = null)
    {
        if (_keysLoaded && _keysGen9 == enhanced) return;
        if (string.IsNullOrWhiteSpace(gtaFolder) || !Directory.Exists(gtaFolder))
            throw new InvalidOperationException(
                $"Set the {(enhanced ? "GTA V Enhanced" : "GTA V Legacy")} folder in Settings first (keys are read from the game executable).");
        log?.Invoke("Loading PC keys from game executable…");
        GTA5Keys.LoadFromPath(gtaFolder, enhanced, null);
        _keysLoaded = true; _keysGen9 = enhanced;
    }

    public CodeWalkerArchive(string path, bool enhanced, Action<string>? log = null)
    {
        FilePath = path;
        _enhanced = enhanced; _log = log;
        Platform = enhanced ? GamePlatform.PcEnhanced : GamePlatform.PcLegacy;
        _rpf = new RpfFile(path, Path.GetFileName(path));
        string? err = null;
        _rpf.ScanStructure(s => log?.Invoke(s), e => err = e);
        if (_rpf.Root == null) throw new InvalidDataException(err ?? "Failed to read RPF (wrong keys / edition?).");
        Root = Build(_rpf);
    }

    private RpfNode Build(RpfFile rpf)
    {
        var root = new RpfNode { Name = rpf.Name, Kind = RpfNodeKind.Rpf, Platform = Platform, Archive = this, Tag = rpf };
        AddDirectory(root, rpf.Root, rpf);
        return root;
    }

    private void AddDirectory(RpfNode parent, RpfDirectoryEntry dir, RpfFile owner)
    {
        foreach (var d in dir.Directories)
        {
            var n = new RpfNode { Name = d.Name, Kind = RpfNodeKind.Directory, Parent = parent, Platform = Platform, Archive = this, Tag = d };
            parent.Children.Add(n);
            AddDirectory(n, d, owner);
        }
        foreach (var f in dir.Files)
        {
            RpfNode n;
            if (f is RpfResourceFileEntry rf)
            {
                n = new RpfNode
                {
                    Name = f.Name, Kind = RpfNodeKind.Resource, Parent = parent, Platform = Platform, Archive = this, Tag = (owner, f),
                    Offset = (long)f.FileOffset * 512, CompressedSize = f.FileSize, IsCompressed = true,
                    Size = rf.GetFileSize(), IsEncrypted = f.IsEncrypted,
                    SystemFlags = rf.SystemFlags.Value, GraphicsFlags = rf.GraphicsFlags.Value,
                    ResourceVersion = (uint)rf.Version
                };
            }
            else
            {
                var bf = (RpfBinaryFileEntry)f;
                var isRpf = f.NameLower.EndsWith(".rpf");
                var child = isRpf ? owner.Children?.FirstOrDefault(c => c.ParentFileEntry == f) : null;
                n = new RpfNode
                {
                    Name = f.Name, Kind = child != null ? RpfNodeKind.Rpf : RpfNodeKind.Binary, Parent = parent,
                    Platform = Platform, Archive = this, Tag = (owner, f),
                    Offset = (long)f.FileOffset * 512, CompressedSize = f.FileSize,
                    Size = bf.FileUncompressedSize > 0 ? bf.FileUncompressedSize : f.FileSize,
                    IsCompressed = bf.FileUncompressedSize > 0, IsEncrypted = f.IsEncrypted
                };
                if (child != null) { var sub = Build(child); foreach (var c in sub.Children) { c.Parent = n; n.Children.Add(c); } }
            }
            parent.Children.Add(n);
        }
    }

    /// <summary>
    /// Archives that are not encrypted themselves ("OPEN", e.g. ones created here or rebuilt by a tool) are opened without keys, but the entries
    /// inside can still be NG-encrypted game files. Their keys are loaded here, when such an entry is first read.
    /// </summary>
    private void NeedKeys(RpfFileEntry e)
    {
        if (!e.IsEncrypted || (GTA5Keys.PC_LUT != null && GTA5Keys.PC_NG_KEYS != null && GTA5Keys.PC_NG_DECRYPT_TABLES != null)) return;
        _keysLoaded = false;
        EnsureKeys(GtaFolderProvider?.Invoke(_enhanced) ?? "", _enhanced, _log);
    }

    public byte[] Extract(RpfNode node)
    {
        if (node.Tag is ValueTuple<RpfFile, RpfFileEntry> t)
        {
            NeedKeys(t.Item2);
            return t.Item1.ExtractFile(t.Item2) ?? throw new InvalidDataException($"Could not extract {node.Name}: {t.Item1.LastError}");
        }
        throw new InvalidOperationException("Not a file node.");
    }

    public byte[] ExtractRaw(RpfNode node) => Extract(node); // CodeWalker returns decompressed data; raw page data is not exposed.

    /// <summary>The CodeWalker entry + data for XML/3D/audio services.</summary>
    public (RpfFileEntry entry, byte[] data)? GetEntryAndData(RpfNode node)
    {
        if (node.Tag is ValueTuple<RpfFile, RpfFileEntry> t)
        {
            NeedKeys(t.Item2);
            var d = t.Item1.ExtractFile(t.Item2);
            return d == null ? null : (t.Item2, d);
        }
        return null;
    }

    // ---------------------------------------------------------------- editing (CodeWalker writes to the RPF on disk immediately)

    public bool WritesInPlace => true;
    public bool IsModified { get; private set; }

    private RpfDirectoryEntry DirOf(RpfNode n) => n.Tag switch
    {
        RpfDirectoryEntry d => d,
        RpfFile f => f.Root,
        ValueTuple<RpfFile, RpfFileEntry> t when n.Kind == RpfNodeKind.Rpf =>
            t.Item1.Children?.FirstOrDefault(c => c.ParentFileEntry == t.Item2)?.Root
            ?? throw new InvalidOperationException("Nested RPF was not scanned."),
        _ => throw new InvalidOperationException($"'{n.Name}' is not a folder.")
    };

    private RpfEntry EntryOf(RpfNode n) => n.Tag switch
    {
        RpfDirectoryEntry d => d,
        ValueTuple<RpfFile, RpfFileEntry> t => t.Item2,
        _ => throw new InvalidOperationException($"'{n.Name}' cannot be modified.")
    };

    /// <summary>Rebuilds <see cref="Root"/> from CodeWalker's in-memory structure after an edit.</summary>
    public void Refresh() => Root = Build(_rpf);

    /// <summary>Content for resources must carry a PC RSC7 header; anything else is imported as a (compressed) binary.</summary>
    public void ReplaceFile(RpfNode node, byte[] content)
    {
        if (node.Parent == null) throw new InvalidOperationException("Cannot replace the archive root.");
        RpfFile.CreateFile(DirOf(node.Parent), node.Name, content, true);
        IsModified = true; Refresh();
    }

    public RpfNode AddFile(RpfNode dir, string name, byte[] content)
    {
        RpfFile.CreateFile(DirOf(dir), name, content, false);
        IsModified = true; Refresh();
        return Root.FindByPath(dir.FullPath)?.Children.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException("File was written but could not be found again.");
    }

    /// <summary>Creates a new empty PC RPF (OPEN = unencrypted, readable without keys) on disk.</summary>
    public static void CreateNewFile(string path)
    {
        var full = Path.GetFullPath(path);
        RpfFile.CreateNew(Path.GetDirectoryName(full)!, full, RpfEncryption.OPEN);
    }

    public RpfNode AddRpf(RpfNode dir, string name)
    {
        if (!name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) name += ".rpf";
        RpfFile.CreateNew(DirOf(dir), name, RpfEncryption.OPEN);
        IsModified = true; Refresh();
        return Root.FindByPath(dir.FullPath)?.Children.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException("RPF was created but could not be found again.");
    }

    public RpfNode AddFolder(RpfNode dir, string name)
    {
        RpfFile.CreateDirectory(DirOf(dir), name);
        IsModified = true; Refresh();
        return Root.FindByPath(dir.FullPath)?.Children.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException("Folder was created but could not be found again.");
    }

    public void Delete(RpfNode node)
    {
        if (node.Parent == null) throw new InvalidOperationException("Cannot delete the archive root.");
        RpfFile.DeleteEntry(EntryOf(node));
        IsModified = true; Refresh();
    }

    public void Rename(RpfNode node, string newName)
    {
        RpfFile.RenameEntry(EntryOf(node), newName);
        IsModified = true; Refresh();
    }

    public void SaveAs(string path)
    {
        if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(FilePath), StringComparison.OrdinalIgnoreCase))
            File.Copy(FilePath, path, true);
    }

    public void Dispose() { }
}
