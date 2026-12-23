using System.Diagnostics;
using System.Text;

namespace BetterRPF7.Core.Tools;

public sealed record ToolResult(int ExitCode, string Output)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>Runs a command line tool, captures stdout+stderr, supports cancellation and live output.</summary>
public static class ExternalTool
{
    public static async Task<ToolResult> RunAsync(string exe, IEnumerable<string> args, Action<string>? onLine = null,
        string? workingDir = null, CancellationToken ct = default)
    {
        if (!File.Exists(exe)) throw new FileNotFoundException($"Tool not found: {exe}", exe);

        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDir ?? Path.GetDirectoryName(Path.GetFullPath(exe)) ?? ""
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        var sb = new StringBuilder();
        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        void Line(string? l) { if (l == null) return; lock (sb) sb.AppendLine(l); onLine?.Invoke(l); }
        p.OutputDataReceived += (_, e) => Line(e.Data);
        p.ErrorDataReceived += (_, e) => Line(e.Data);
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using (ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } }))
            await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return new ToolResult(p.ExitCode, sb.ToString());
    }
}
