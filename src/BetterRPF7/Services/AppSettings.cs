using System.Text.Json;
using System.IO;
using BetterRPF7.Core.Model;

namespace BetterRPF7.Services;

/// <summary>User settings persisted to %AppData%\BetterRPF7\settings.json.</summary>
public sealed class AppSettings
{
    public string GtaFolderLegacy { get; set; } = "";
    public string GtaFolderEnhanced { get; set; } = "";
    public string Xbox360KeyFile { get; set; } = "";
    public string Ps3KeyFile { get; set; } = "";
    public string GtaConverterExe { get; set; } = "";
    public string VgmstreamExe { get; set; } = "";
    public string Xma2EncodeExe { get; set; } = "";
    public string FfmpegExe { get; set; } = "";
    public bool AutoSave { get; set; } = true;
    public bool PcEnhanced { get; set; }
    public string Theme { get; set; } = "Light";
    public List<string> RecentFiles { get; set; } = new();
    public string LastRpfFolder { get; set; } = "";

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BetterRPF7", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { /* corrupt settings: start fresh */ }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public void AddRecent(string path)
    {
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > 12) RecentFiles.RemoveRange(12, RecentFiles.Count - 12);
    }

    public string ToolPath(string configured, string bundledName)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        var bundled = Path.Combine(AppContext.BaseDirectory, "tools", bundledName);
        return File.Exists(bundled) ? bundled : "";
    }

    public string GtaFolder(GamePlatform p) => p == GamePlatform.PcEnhanced ? GtaFolderEnhanced : GtaFolderLegacy;
}
