using BetterRPF7.Core.Model;

namespace BetterRPF7.Core.Tools;

public sealed record ConvertResult(byte[] Bytes, string FileName, GamePlatform Platform, List<string> Warnings);

/// <summary>
/// Converts whole resource files between PC (Gen8), Xbox 360 and PS3 by running GTAConverter in its normal
/// mode (<c>GTAConverter.exe in pc|xenon|cell out</c>). In that mode GTAConverter picks the structural converter
/// from the file extension: drawables, drawable dictionaries, fragments, texture dictionaries, bounds, clip
/// dictionaries, cloth, expressions, nav meshes, path nodes, meta/PSO (ymap/ytyp/ymt/ymf), vehicle/waypoint
/// records and scripts. It refuses (exit code 4, no file written) when a type has no converter in the requested
/// direction, instead of writing a corrupt file; that message is surfaced here unchanged.
/// </summary>
public sealed class ResourceConverter
{
    private readonly GtaConverterBridge _bridge;
    private readonly Action<string>? _log;

    public ResourceConverter(GtaConverterBridge bridge, Action<string>? log = null) { _bridge = bridge; _log = log; }

    public static GamePlatform PlatformOfName(string fileName) => GamePlatformExtensions.FromResourceExtension(fileName) switch
    {
        GamePlatform.PcLegacy => GamePlatform.PcLegacy,
        var p => p
    };

    /// <summary>x?? / c?? / y?? file name for the given platform.</summary>
    public static string NameFor(string fileName, GamePlatform target)
    {
        var ext = Path.GetExtension(fileName);
        if (ext.Length < 3) throw new NotSupportedException($"'{fileName}' is not a resource file name (.y?? / .x?? / .c??).");
        char letter = target switch { GamePlatform.Xbox360 => 'x', GamePlatform.PS3 => 'c', _ => 'y' };
        return Path.ChangeExtension(fileName, "." + letter + ext.Substring(2));
    }

    public static ConverterTarget TargetOf(GamePlatform p) => p switch
    {
        GamePlatform.Xbox360 => ConverterTarget.Xenon,
        GamePlatform.PS3 => ConverterTarget.Cell,
        _ => ConverterTarget.Pc
    };

    /// <summary>
    /// GTAConverter checks the magic in the platform's native byte order: PC (little endian) bytes 52 53 43 37 "RSC7";
    /// Xbox 360 / PS3 (big endian) bytes 37 43 53 52 "7CSR", with version and flags big endian too. Files produced by
    /// older builds of this tool (or by other tools) can have the wrong order for their extension; fix the header here
    /// so GTAConverter never fails with "RSC7 magic not found".
    /// </summary>
    public static byte[] NormalizeHeader(byte[] container, GamePlatform platform)
    {
        if (container.Length < 16) return container;
        uint m = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(container);
        const uint LeMagic = 0x37435352;   // bytes 52 53 43 37 "RSC7"
        const uint BeMagic = 0x52534337;   // bytes 37 43 53 52 "7CSR" when read as little endian
        bool console = platform.IsConsole();
        if (console && m == LeMagic)
        {
            // "RSC7" with big-endian fields (legacy output of this tool): only the magic order is wrong.
            var c = (byte[])container.Clone();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(0), 0x37435352);
            return c;
        }
        if (!console && m == BeMagic)
        {
            // big-endian header found on a PC file name: swap the four header words to little endian
            var c = (byte[])container.Clone();
            for (int i = 0; i < 16; i += 4) Array.Reverse(c, i, 4);
            return c;
        }
        return container;
    }

    /// <summary>Converts a complete resource container held in memory. <paramref name="fileName"/> must carry the SOURCE extension.</summary>
    public async Task<ConvertResult> ConvertAsync(byte[] container, string fileName, GamePlatform target, CancellationToken ct = default)
    {
        var source = PlatformOfName(fileName);
        if (source == GamePlatform.Unknown) throw new NotSupportedException($"'{fileName}': cannot tell the platform from the extension.");
        if (target == GamePlatform.PcEnhanced) target = GamePlatform.PcLegacy;   // Gen9 is produced from Gen8 by the app layer (CodeWalker.Core)
        string outName = NameFor(fileName, target);
        if (source == target) return new ConvertResult(container, outName, target, new List<string>());

        string dir = Path.Combine(Path.GetTempPath(), "BetterRPF7", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string inPath = Path.Combine(dir, "in_" + Path.GetFileName(fileName));
        string outPath = Path.Combine(dir, outName);
        try
        {
            await File.WriteAllBytesAsync(inPath, NormalizeHeader(container, source), ct);
            var lines = new List<string>();
            var r = await _bridge.ConvertAsync(inPath, TargetOf(target), outPath, l => { lines.Add(l); _log?.Invoke(l); }, ct);

            var warnings = lines.Where(l => l.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase) || l.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase)
                                          || l.StartsWith("INFO", StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
            if (!r.Ok || !File.Exists(outPath))
            {
                var err = lines.Where(l => l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) || l.StartsWith("Error", StringComparison.Ordinal) || l.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase)).ToList();
                throw new InvalidOperationException($"GTAConverter could not convert {fileName} ({source.DisplayName()} → {target.DisplayName()}):\n" +
                    (err.Count > 0 ? string.Join("\n", err) : r.Output));
            }
            return new ConvertResult(await File.ReadAllBytesAsync(outPath, ct), outName, target, warnings);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    /// <summary>Converts a resource node of an opened console archive.</summary>
    public Task<ConvertResult> ConvertNodeAsync(RpfNode node, GamePlatform target, CancellationToken ct = default)
    {
        if (node.Kind != RpfNodeKind.Resource) throw new NotSupportedException($"'{node.Name}' is not a resource file.");
        return ConvertAsync(node.Archive!.ExtractRaw(node), node.Name, target, ct);
    }
}
