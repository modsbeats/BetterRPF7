namespace BetterRPF7.Core.Model;

/// <summary>Platform / generation of a GTA V archive or resource.</summary>
public enum GamePlatform
{
    Unknown = 0,
    PcLegacy,     // GTA V PC (Gen8 resources, RSC7 little endian)
    PcEnhanced,   // GTA V Enhanced PC (Gen9 resources)
    Xbox360,      // Xenon, big endian, LZX
    PS3           // Cell, big endian, zlib/deflate
}

public static class GamePlatformExtensions
{
    public static bool IsConsole(this GamePlatform p) => p is GamePlatform.Xbox360 or GamePlatform.PS3;
    public static bool IsBigEndian(this GamePlatform p) => p.IsConsole();

    public static string DisplayName(this GamePlatform p) => p switch
    {
        GamePlatform.PcLegacy => "PC (Legacy)",
        GamePlatform.PcEnhanced => "PC (Enhanced)",
        GamePlatform.Xbox360 => "Xbox 360",
        GamePlatform.PS3 => "PlayStation 3",
        _ => "Unknown"
    };

    /// <summary>Resource extension platform letter: w = windows, x = xenon, c = cell.</summary>
    public static GamePlatform FromResourceExtension(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (ext.Length < 3) return GamePlatform.Unknown;
        return char.ToLowerInvariant(ext[1]) switch
        {
            'x' => GamePlatform.Xbox360,
            'c' => GamePlatform.PS3,
            'y' => GamePlatform.PcLegacy,
            _ => GamePlatform.Unknown
        };
    }
}
