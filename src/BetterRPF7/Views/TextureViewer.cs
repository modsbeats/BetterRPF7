using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BetterRPF7.Services;

namespace BetterRPF7.Views;

/// <summary>Texture dictionary viewer: list on the left, checkerboard preview with zoom on the right.</summary>
public sealed class TextureViewer : Grid
{
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0, 0, 1, 0), MinWidth = 150 };
    private readonly Image _image = new() { Stretch = Stretch.None, SnapsToDevicePixels = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _info = new() { Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
    private readonly Slider _zoom = new() { Minimum = 0.1, Maximum = 8, Value = 1, Width = 140 };
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly Brush _checker;

    public TextureViewer()
    {
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        ColumnDefinitions.Add(new ColumnDefinition());

        var dg = new DrawingGroup();
        dg.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6)), null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        dg.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC)), null,
            new GeometryGroup { Children = { new RectangleGeometry(new Rect(0, 0, 8, 8)), new RectangleGeometry(new Rect(8, 8, 8, 8)) } }));
        _checker = new DrawingBrush(dg) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 16, 16), ViewportUnits = BrushMappingMode.Absolute };

        SetColumn(_list, 0);
        var right = new DockPanel();
        var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 4, 8, 4) };
        top.Children.Add(new TextBlock { Text = "Zoom ", VerticalAlignment = VerticalAlignment.Center });
        top.Children.Add(_zoom);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(_info, Dock.Bottom);
        var scroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = _checker, Content = _image };
        right.Children.Add(top); right.Children.Add(_info); right.Children.Add(scroll);
        SetColumn(right, 1);
        Children.Add(_list); Children.Add(right);

        _image.LayoutTransform = _scale;
        _zoom.ValueChanged += (_, _) => { _scale.ScaleX = _scale.ScaleY = _zoom.Value; };
        _list.SelectionChanged += (_, _) => ShowSelected();
    }

    public int SelectedIndex => _list.SelectedIndex;

    public void Show(IReadOnlyList<TexInfo> textures, string? warning = null)
    {
        _list.ItemsSource = textures;
        _image.Source = null;
        _info.Text = warning ?? (textures.Count == 0 ? "No textures." : $"{textures.Count} textures");
        if (textures.Count > 0) _list.SelectedIndex = 0;
    }

    private void ShowSelected()
    {
        if (_list.SelectedItem is not TexInfo t) return;
        _image.Source = t.Image;
        _info.Text = t.Error != null ? $"{t.Name}: {t.Error}" : $"{t.Name} — {t.Width}×{t.Height}, {t.Format}, {t.Mips} mip(s)";
    }
}
