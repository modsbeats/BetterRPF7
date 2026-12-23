using CodeWalker.GameFiles;
using System.IO;

namespace BetterRPF7.Services;

/// <summary>Bound dictionary (.ybd): a set of collision bounds addressed by name hash. CodeWalker has the data structure but no file wrapper.</summary>
public sealed class YbdFile : PackedFile
{
    public BoundsDictionary? Dictionary { get; private set; }

    public void Load(byte[] data, RpfFileEntry entry)
    {
        if (entry is not RpfResourceFileEntry res) throw new InvalidDataException("A bound dictionary must be a resource file.");
        var rd = new ResourceDataReader(res, data);
        Dictionary = rd.ReadBlock<BoundsDictionary>();
    }
}
