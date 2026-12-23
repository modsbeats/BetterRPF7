using System.Windows;
using System.Windows.Controls;
using CodeWalker.GameFiles;

namespace BetterRPF7.Views;

public sealed record AudioItem(string Name, int SampleRate, int Samples, string Format, int Index)
{
    public double Seconds => SampleRate > 0 ? (double)Samples / SampleRate : 0;
    public override string ToString() => $"{Name,-34} {SampleRate,6} Hz  {Seconds,6:F2}s  {Format}";
}

/// <summary>Stream list of an AWC with raw info text underneath; the commands live in the ribbon.</summary>
public sealed class AudioPanel : DockPanel
{
    private readonly ListBox _list = new() { FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"), BorderThickness = new Thickness(0) };
    private readonly TextBox _info = new() { IsReadOnly = true, Height = 110, FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"), TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

    public AudioPanel()
    {
        SetDock(_info, Dock.Bottom);
        Children.Add(_info); Children.Add(_list);
    }

    public int SelectedIndex => (_list.SelectedItem as AudioItem)?.Index ?? -1;

    public void Show(AwcFile awc, string? note = null)
    {
        var items = new List<AudioItem>();
        if (awc.Streams != null)
            for (int i = 0; i < awc.Streams.Length; i++)
            {
                var st = awc.Streams[i];
                items.Add(new AudioItem(st.Name, st.SamplesPerSecond, st.SampleCount, st.Type ?? "", i));
            }
        _list.ItemsSource = items;
        _info.Text = note ?? $"{items.Count} stream(s)" + (awc.MultiChannelFlag ? " (multichannel container)" : "");
        if (items.Count > 0) _list.SelectedIndex = 0;
    }

    public void ShowItems(IReadOnlyList<AudioItem> items, string note)
    {
        _list.ItemsSource = items;
        _info.Text = note;
        if (items.Count > 0) _list.SelectedIndex = 0;
    }

    public void SetInfo(string text) => _info.Text = text;

    public void Message(string text) { _list.ItemsSource = null; _info.Text = text; }
}
