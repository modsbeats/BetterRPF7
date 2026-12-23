using BetterRPF7.Core.Tools;
using System.IO;

namespace BetterRPF7.Services;

public sealed class AudioService
{
    private readonly AppSettings _settings;
    public AudioService(AppSettings s) => _settings = s;

    public bool Available => _settings.ToolPath(_settings.VgmstreamExe, Path.Combine("vgmstream", "vgmstream-cli.exe")) != "";

    /// <summary>Decodes any vgmstream-supported audio (AWC, XMA, ADPCM, …) to a temporary WAV and returns its path.</summary>
    public async Task<(string wav, string info)> DecodeAsync(string fileName, byte[] data, int? subsong = null, CancellationToken ct = default)
    {
        var exe = _settings.ToolPath(_settings.VgmstreamExe, Path.Combine("vgmstream", "vgmstream-cli.exe"));
        if (exe == "") throw new FileNotFoundException("vgmstream-cli.exe not found (Settings → Tools).");
        var dir = Path.Combine(Path.GetTempPath(), "BetterRPF7", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var src = Path.Combine(dir, fileName);
        var wav = Path.Combine(dir, Path.GetFileNameWithoutExtension(fileName) + ".wav");
        await File.WriteAllBytesAsync(src, data, ct);
        var vg = new VgmstreamBridge(exe);
        var info = await vg.InfoAsync(src, ct);
        var r = await vg.ToWavAsync(src, wav, subsong, ct);
        if (!r.Ok || !File.Exists(wav)) throw new InvalidOperationException("vgmstream could not decode this file:\n" + r.Output);
        return (wav, info.Output);
    }
}
