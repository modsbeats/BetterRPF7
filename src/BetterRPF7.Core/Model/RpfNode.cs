namespace BetterRPF7.Core.Model;

public enum RpfNodeKind { Directory, Rpf, Binary, Resource }

/// <summary>
/// Platform-independent node of an RPF tree. Both the console reader (this assembly)
/// and the CodeWalker-backed PC reader (WPF project) produce these, so the UI only
/// ever deals with one model.
/// </summary>
public sealed class RpfNode
{
    public required string Name { get; init; }
    public RpfNodeKind Kind { get; init; }
    public RpfNode? Parent { get; set; }
    public List<RpfNode> Children { get; } = new();

    /// <summary>Uncompressed size (for resources: virtual + physical size).</summary>
    public long Size { get; set; }
    public long CompressedSize { get; set; }
    public long Offset { get; set; }
    public bool IsCompressed { get; set; }
    public bool IsEncrypted { get; set; }

    /// <summary>RSC7 data (resources only).</summary>
    public uint ResourceVersion { get; set; }
    public uint SystemFlags { get; set; }
    public uint GraphicsFlags { get; set; }

    public GamePlatform Platform { get; set; }

    /// <summary>Opaque handle used by the owning archive to extract this node.</summary>
    public object? Tag { get; set; }
    /// <summary>The archive that owns this node.</summary>
    public IRpfArchive? Archive { get; set; }

    public string Extension => Path.GetExtension(Name).ToLowerInvariant();
    public IEnumerable<RpfNode> Folders => Children.Where(c => c.IsDirectoryLike);
    public bool IsDirectoryLike => Kind is RpfNodeKind.Directory or RpfNodeKind.Rpf;

    public string FullPath => Parent == null ? Name : Parent.FullPath + "\\" + Name;

    public IEnumerable<RpfNode> Descendants()
    {
        foreach (var c in Children)
        {
            yield return c;
            foreach (var d in c.Descendants()) yield return d;
        }
    }

    /// <summary>Finds a node by the FullPath of a node of an older tree (used to re-select after a refresh).</summary>
    public RpfNode? FindByPath(string fullPath)
    {
        if (string.Equals(FullPath, fullPath, StringComparison.OrdinalIgnoreCase)) return this;
        foreach (var c in Children)
        {
            var f = c.FindByPath(fullPath);
            if (f != null) return f;
        }
        return null;
    }

    public override string ToString() => Name;
}

public interface IRpfArchive : IDisposable
{
    GamePlatform Platform { get; }
    RpfNode Root { get; }
    string FilePath { get; }

    /// <summary>Returns the fully decompressed (and decrypted) bytes. For resources this is the
    /// RSC7 payload WITHOUT the 16-byte header (system pages followed by graphics pages).</summary>
    byte[] Extract(RpfNode node);

    /// <summary>Returns a complete standalone file: for resources, a 16 byte RSC7 header (native
    /// endianness of the platform) followed by the *compressed* payload exactly as stored.</summary>
    byte[] ExtractRaw(RpfNode node);
}
