namespace BetterRPF7.Core.Tools;

public enum ConverterTarget { Pc, Xenon, Cell }

/// <summary>
/// Wraps GTAConverter.exe (RSC7 container + Gen7/Gen8 structural converters).
/// CLI (from GTAConverter's main.cpp):
///   GTAConverter.exe &lt;input&gt; &lt;pc|xenon|cell&gt; [output]            container conversion
///   GTAConverter.exe --to-gen8 &lt;input&gt; &lt;pc|xenon|cell&gt; &lt;out.ydr&gt;   Gen7 (2013) drawable -> Gen8
///   GTAConverter.exe --to-gen7 &lt;in.ydr&gt; &lt;xenon|pc&gt; &lt;output&gt;         Gen8 drawable -> Gen7
/// Gen9 (Enhanced) is NOT handled by GTAConverter; the WPF project converts Gen8 -> Gen9 through CodeWalker.Core's Gen9Converter.TryConvert.
/// </summary>
public sealed class GtaConverterBridge
{
    public string ExePath { get; }
    /// <summary>Folder holding LzxEncoderHelper.exe + xcompress.dll to copy next to GTAConverter.exe when missing.</summary>
    public string? HelperSourceDir { get; set; }

    public GtaConverterBridge(string exePath) => ExePath = exePath;

    /// <summary>GTAConverter writes Xbox 360 files through LzxEncoderHelper.exe, which must sit next to it.</summary>
    public void EnsureLzxHelper()
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(ExePath));
        if (dir == null || HelperSourceDir == null) return;
        foreach (var f in new[] { "LzxEncoderHelper.exe", "xcompress.dll" })
        {
            var src = Path.Combine(HelperSourceDir, f); var dst = Path.Combine(dir, f);
            if (File.Exists(src) && !File.Exists(dst))
                try { File.Copy(src, dst); } catch { /* read-only folder: GTAConverter will report it */ }
        }
    }

    private static string T(ConverterTarget t) => t switch
    {
        ConverterTarget.Pc => "pc", ConverterTarget.Xenon => "xenon", _ => "cell"
    };

    public Task<ToolResult> ConvertAsync(string input, ConverterTarget target, string? output = null,
        Action<string>? log = null, CancellationToken ct = default)
    {
        if (target == ConverterTarget.Xenon) EnsureLzxHelper();
        var a = new List<string> { input, T(target) };
        if (output != null) a.Add(output);
        return ExternalTool.RunAsync(ExePath, a, log, ct: ct);
    }

    /// <param name="sourcePlatform">Platform of the 2013 (Gen7) input file.</param>
    public Task<ToolResult> ToGen8Async(string input, ConverterTarget sourcePlatform, string outputYdr,
        Action<string>? log = null, CancellationToken ct = default) =>
        ExternalTool.RunAsync(ExePath, new[] { "--to-gen8", input, T(sourcePlatform), outputYdr }, log, ct: ct);

    public Task<ToolResult> ToGen7Async(string inputYdr, ConverterTarget targetPlatform, string output,
        Action<string>? log = null, CancellationToken ct = default)
    {
        if (targetPlatform == ConverterTarget.Cell)
            throw new NotSupportedException("GTAConverter --to-gen7 only targets xenon or pc.");
        return ExternalTool.RunAsync(ExePath, new[] { "--to-gen7", inputYdr, T(targetPlatform), output }, log, ct: ct);
    }

    public Task<ToolResult> RepairAsync(string inputYdr, string outputYdr, Action<string>? log = null, CancellationToken ct = default) =>
        ExternalTool.RunAsync(ExePath, new[] { "--repair", inputYdr, outputYdr }, log, ct: ct);

    public Task<ToolResult> DumpAsync(string input, ConverterTarget platform, string prefix, Action<string>? log = null, CancellationToken ct = default) =>
        ExternalTool.RunAsync(ExePath, new[] { "--dump", input, T(platform), prefix }, log, ct: ct);
}
