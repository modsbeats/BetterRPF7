namespace BetterRPF7.Core;

/// <summary>Replaces a file without leaving backups behind: writes next to it, then swaps.</summary>
public static class AtomicFile
{
    public static void Write(string path, byte[] bytes)
    {
        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        try { File.Move(tmp, path, overwrite: true); }
        catch { try { File.Delete(tmp); } catch { } throw; }
    }

    /// <summary>Deletes BetterRPF7's temporary working folder (conversions, previews). Never throws.</summary>
    public static void CleanTemp()
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "BetterRPF7");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch { }
    }
}
