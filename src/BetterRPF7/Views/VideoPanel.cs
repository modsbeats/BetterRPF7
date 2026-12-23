using System.Diagnostics;
using System.IO;
using BetterRPF7.Core.Tools;
using System.Windows;
using System.Windows.Controls;

namespace BetterRPF7.Views;

/// <summary>
/// Video preview. WPF's MediaElement plays what Windows Media Foundation can decode (mp4/wmv/avi/mov…).
/// GTA's own .bik (Bink) is not decodable by Windows, so it is handed to the default player instead.
/// </summary>
public sealed class VideoPanel : DockPanel
{
    private readonly MediaElement _media = new() { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, Stretch = System.Windows.Media.Stretch.Uniform };
    private readonly TextBlock _msg = new() { Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
    private string? _file;

    public VideoPanel()
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8) };
        foreach (var (text, act) in new (string, Action)[]
        {
            ("▶ Play", () => _media.Play()), ("❚❚ Pause", () => _media.Pause()), ("■ Stop", () => _media.Stop()),
            ("Open externally", OpenExternal)
        })
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 3, 10, 3) };
            b.Click += (_, _) => act();
            bar.Children.Add(b);
        }
        SetDock(bar, Dock.Top); SetDock(_msg, Dock.Bottom);
        Children.Add(bar); Children.Add(_msg); Children.Add(_media);
        _media.MediaFailed += (_, e) => _msg.Text = "Windows cannot play this video: " + e.ErrorException?.Message + "\nUse “Open externally”.";
    }

    /// <param name="ffmpeg">Path of ffmpeg.exe: Bink (.bik/.bk2) videos are converted to MP4 with it so they play here.</param>
    public async Task LoadAsync(string name, byte[] data, string? ffmpeg)
    {
        _media.Stop();
        var dir = Path.Combine(Path.GetTempPath(), "BetterRPF7", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _file = Path.Combine(dir, name);
        await File.WriteAllBytesAsync(_file, data);
        bool bink = name.EndsWith(".bik", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".bk2", StringComparison.OrdinalIgnoreCase);
        _msg.Text = $"{name} — {data.Length:N0} bytes";

        if (!bink) { _media.Source = new Uri(_file); _media.Play(); return; }

        if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg))
        {
            _media.Source = null;
            _msg.Text += "\nBink video: set ffmpeg.exe in Settings to play it here, or use “Open externally”.";
            return;
        }
        _msg.Text += "\nConverting with ffmpeg…";
        string mp4 = Path.Combine(dir, Path.GetFileNameWithoutExtension(name) + ".mp4");
        var r = await ExternalTool.RunAsync(ffmpeg, new[] { "-y", "-i", _file, "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", mp4 });
        if (!r.Ok || !File.Exists(mp4)) { _media.Source = null; _msg.Text = $"{name}: ffmpeg could not convert this video.\n" + string.Join("\n", r.Output.Split('\n').TakeLast(4)); return; }
        _file = mp4;
        _msg.Text = $"{name} converted to MP4 for playback";
        _media.Source = new Uri(mp4); _media.Play();
    }

    private void OpenExternal()
    {
        if (_file != null) Process.Start(new ProcessStartInfo(_file) { UseShellExecute = true });
    }
}
