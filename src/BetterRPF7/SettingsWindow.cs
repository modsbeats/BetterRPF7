using System.Windows;
using System.Windows.Controls;
using BetterRPF7.Services;
using Microsoft.Win32;

namespace BetterRPF7;

/// <summary>Plain-code settings dialog: GTA folders (PC keys), console AES key files, external tools.</summary>
public sealed class SettingsWindow : Window
{
    private readonly AppSettings _s;
    private readonly Dictionary<string, TextBox> _boxes = new();

    public SettingsWindow(AppSettings s)
    {
        _s = s;
        Title = "Settings"; Width = 640; SizeToContent = SizeToContent.Height; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(14) };
        Row(panel, "GTA V Legacy folder (PC)", nameof(AppSettings.GtaFolderLegacy), s.GtaFolderLegacy, true);
        Row(panel, "GTA V Enhanced folder (PC)", nameof(AppSettings.GtaFolderEnhanced), s.GtaFolderEnhanced, true);
        Row(panel, "Xbox 360 AES key file", nameof(AppSettings.Xbox360KeyFile), s.Xbox360KeyFile, false);
        Row(panel, "PS3 AES key file", nameof(AppSettings.Ps3KeyFile), s.Ps3KeyFile, false);
        Row(panel, "GTAConverter.exe", nameof(AppSettings.GtaConverterExe), s.GtaConverterExe, false);
        Row(panel, "vgmstream-cli.exe", nameof(AppSettings.VgmstreamExe), s.VgmstreamExe, false);
        Row(panel, "xma2encode.exe", nameof(AppSettings.Xma2EncodeExe), s.Xma2EncodeExe, false);
        Row(panel, "ffmpeg.exe (plays .bik videos by converting them)", nameof(AppSettings.FfmpegExe), s.FfmpegExe, false);
        var ok = new Button { Content = "Save", Width = 90, Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        ok.Click += (_, _) => { Apply(); DialogResult = true; };
        panel.Children.Add(ok);
        Content = panel;
    }

    private void Row(StackPanel p, string label, string key, string value, bool folder)
    {
        p.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 6, 0, 2) });
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tb = new TextBox { Text = value, Padding = new Thickness(3) };
        var b = new Button { Content = "…", Width = 30, Margin = new Thickness(4, 0, 0, 0) };
        b.Click += (_, _) =>
        {
            if (folder) { var d = new OpenFolderDialog(); if (d.ShowDialog() == true) tb.Text = d.FolderName; }
            else { var d = new OpenFileDialog(); if (d.ShowDialog() == true) tb.Text = d.FileName; }
        };
        Grid.SetColumn(b, 1);
        g.Children.Add(tb); g.Children.Add(b);
        p.Children.Add(g);
        _boxes[key] = tb;
    }

    private void Apply()
    {
        foreach (var (k, tb) in _boxes) typeof(AppSettings).GetProperty(k)!.SetValue(_s, tb.Text);
        _s.Save();
    }
}
