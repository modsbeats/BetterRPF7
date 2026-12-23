using System.Buffers.Binary;
using System.Text;
using BetterRPF7.Core.Console;
using BetterRPF7.Core.Model;

namespace BetterRPF7.Core;

public enum RpfFormat { NotRpf, PcRpf7, ConsoleRpf7 }

public sealed record SniffResult(RpfFormat Format, GamePlatform Platform, string Detail);

/// <summary>Looks at the first 16 bytes of a file and tells whether it is a PC or console RPF7.</summary>
public static class RpfSniffer
{
    private static readonly uint[] KnownFlags = { 0x4E45504F, 0x0FFFFFF9, 0x0FEFFFFF };
    /// <summary>Console AES flags seen in real archives (big endian): Xbox 360 = 0x0FFFFFF7, PS3 = 0x0FFFFFF8.</summary>
    public const uint FlagXbox360 = 0x0FFFFFF7, FlagPs3 = 0x0FFFFFF8;

    public static SniffResult Sniff(string path)
    {
        using var fs = File.OpenRead(path);
        var h = new byte[16];
        if (fs.Read(h, 0, 16) < 16) return new(RpfFormat.NotRpf, GamePlatform.Unknown, "File too short");
        return Sniff(h);
    }

    /// <summary>
    /// The 4-byte magic is the uint 0x52504637 ("RPF7") in the platform's byte order:
    ///   PC (little endian)        bytes 37 46 50 52  "7FPR"
    ///   Xbox 360 / PS3 (big end.) bytes 52 50 46 37  "RPF7"
    /// </summary>
    public static SniffResult Sniff(ReadOnlySpan<byte> h)
    {
        if (h.Length < 16) return new(RpfFormat.NotRpf, GamePlatform.Unknown, "File too short");
        string magic = Encoding.ASCII.GetString(h[..4]);

        if (magic == "7FPR")                         // PC, little endian
        {
            uint flagLe = BinaryPrimitives.ReadUInt32LittleEndian(h[12..]);
            string enc = flagLe switch { 0x4E45504F => "OPEN", 0x0FFFFFF9 => "AES", 0x0FEFFFFF => "NG", _ => $"0x{flagLe:X8}" };
            return new(RpfFormat.PcRpf7, GamePlatform.PcLegacy, $"PC RPF7 (little endian, {enc})");
        }

        if (magic == "RPF7")                         // Xbox 360 / PS3, big endian
        {
            uint flagBe = BinaryPrimitives.ReadUInt32BigEndian(h[12..]);
            uint info = BinaryPrimitives.ReadUInt32BigEndian(h[8..]);
            var plat = flagBe == FlagXbox360 ? GamePlatform.Xbox360
                     : flagBe == FlagPs3 ? GamePlatform.PS3
                     : ((info >> 31) & 1) == 1 ? GamePlatform.Xbox360 : GamePlatform.PS3;   // hint only; confirmed against the key on open
            return new(RpfFormat.ConsoleRpf7, plat, $"Console RPF7 ({plat.DisplayName()}), flag 0x{flagBe:X8}");
        }

        return new(RpfFormat.NotRpf, GamePlatform.Unknown, $"Not an RPF7 archive (magic '{magic}'; expected '7FPR' on PC or 'RPF7' on Xbox 360 / PS3)");
    }
}
