using System.Windows;
using System.Windows.Controls;
using BetterRPF7.Core.Model;
using BetterRPF7.Services;

namespace BetterRPF7.Views;

public enum CutAction { Open, Play, LoadModel, LoadAll }

/// <summary>Cutscene (.cut) browser: what the scene contains, which models / animations / audio it uses and where they are in the archive.</summary>
public sealed class CutscenePanel : Grid
{
    private readonly ListBox _assets = new() { FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"), BorderThickness = new Thickness(0, 0, 0, 1) };
    private readonly TextBox _details = new() { IsReadOnly = true, FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"), TextWrapping = TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(0) };
    private readonly TextBlock _summary = new() { Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
    private readonly Button _open = new() { Content = "Open file", Margin = new Thickness(8, 4, 0, 4), Padding = new Thickness(10, 2, 10, 2) };
    private readonly Button _play = new() { Content = "▶ Play audio", Margin = new Thickness(6, 4, 0, 4), Padding = new Thickness(10, 2, 10, 2) };
    private readonly Button _model = new() { Content = "Model → Animations", Margin = new Thickness(6, 4, 0, 4), Padding = new Thickness(10, 2, 10, 2) };
    private readonly Button _all = new() { Content = "All models + first animation → Animations", Margin = new Thickness(6, 4, 0, 4), Padding = new Thickness(10, 2, 10, 2) };

    /// <summary>Raised for the buttons; the asset is null for <see cref="CutAction.LoadAll"/>.</summary>
    public event Action<CutAction, CutAsset?>? ActionRequested;
    private CutsceneInfo? _info;

    public CutscenePanel()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(0.42, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(0.58, GridUnitType.Star) });

        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        bar.Children.Add(_open); bar.Children.Add(_play); bar.Children.Add(_model); bar.Children.Add(_all);
        SetRow(_summary, 0); SetRow(bar, 1); SetRow(_assets, 2); SetRow(_details, 3);
        Children.Add(_summary); Children.Add(bar); Children.Add(_assets); Children.Add(_details);

        _open.Click += (_, _) => Raise(CutAction.Open);
        _play.Click += (_, _) => Raise(CutAction.Play);
        _model.Click += (_, _) => Raise(CutAction.LoadModel);
        _all.Click += (_, _) => ActionRequested?.Invoke(CutAction.LoadAll, null);
        _assets.MouseDoubleClick += (_, _) => Raise(CutAction.Open);
        _assets.SelectionChanged += (_, _) => UpdateButtons();
        UpdateButtons();
    }

    private void Raise(CutAction a)
    {
        if (_assets.SelectedItem is CutAsset c) ActionRequested?.Invoke(a, c);
    }

    private void UpdateButtons()
    {
        var c = _assets.SelectedItem as CutAsset;
        bool found = c?.Node != null;
        _open.IsEnabled = found;
        _play.IsEnabled = found && c!.Kind == CutAssetKind.Audio;
        _model.IsEnabled = found && c!.Kind == CutAssetKind.Model;
        _all.IsEnabled = _info != null && _info.Assets.Any(a => a.Node != null && (a.Kind == CutAssetKind.Model || a.Kind == CutAssetKind.Animation));
    }

    public void Show(CutsceneInfo info)
    {
        _info = info;
        _summary.Text = info.Summary;
        _assets.ItemsSource = info.Assets;
        _details.Text = info.Details;
        UpdateButtons();
    }

    public void Message(string text) { _info = null; _summary.Text = text; _assets.ItemsSource = null; _details.Text = ""; UpdateButtons(); }

    public IReadOnlyList<CutAsset> Assets => _info?.Assets ?? new List<CutAsset>();
}
