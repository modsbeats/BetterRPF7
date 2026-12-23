using BetterRPF7.Core.Model;

namespace BetterRPF7.Core;

/// <summary>Editing contract shared by the console writer (in-memory tree + SaveAs) and the PC writer (CodeWalker, in place).</summary>
public interface IRpfEditor
{
    /// <summary>True when every edit is written to the file on disk immediately (PC/CodeWalker).</summary>
    bool WritesInPlace { get; }
    bool IsModified { get; }
    void ReplaceFile(RpfNode node, byte[] content);
    RpfNode AddFile(RpfNode dir, string name, byte[] content);
    RpfNode AddFolder(RpfNode dir, string name);
    /// <summary>Creates an empty RPF archive inside a folder.</summary>
    RpfNode AddRpf(RpfNode dir, string name);
    void Delete(RpfNode node);
    void Rename(RpfNode node, string newName);
    /// <summary>Console: writes a new archive. PC: copies the already-edited file.</summary>
    void SaveAs(string path);
}
