using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using BetterRPF7.Services;
using System.Windows.Media.Media3D;

namespace BetterRPF7.Views;

/// <summary>
/// Model / collision / nav-mesh viewer: geometry list with check boxes (hide or show each part), textured 3D view
/// using the diffuse texture of each geometry's shader and its UV set, flat shading, and a UV layout view.
/// </summary>
public sealed class ModelViewer : Grid
{
    private readonly Viewer3D _view = new();
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0, 0, 1, 0) };
    private readonly Grid _uvHost = new() { Visibility = Visibility.Collapsed, Background = new SolidColorBrush(Color.FromRgb(0x20, 0x26, 0x2E)) };
    private readonly Canvas _uvCanvas = new() { Width = 512, Height = 512, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioButton _textured = new() { Content = "Textured", IsChecked = true, Margin = new Thickness(8, 6, 0, 6) };
    private readonly RadioButton _flat = new() { Content = "Flat", Margin = new Thickness(8, 6, 0, 6) };
    private readonly RadioButton _uv = new() { Content = "UV map", Margin = new Thickness(8, 6, 0, 6) };
    private readonly System.Windows.Controls.Primitives.ToggleButton _boundsBtn = new() { Content = "Bounds", IsEnabled = false, Margin = new Thickness(14, 4, 0, 4), Padding = new Thickness(10, 0, 10, 0), ToolTip = "Show / hide the collision bounds stored in this model" };
    private List<GeoMesh> _bounds = new();
    private bool _quiet;
    private static readonly Material BoundsMaterial = MakeBoundsMaterial();
    private static Material MakeBoundsMaterial()
    {
        var g = new MaterialGroup();
        g.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromArgb(110, 255, 140, 40))));
        g.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(70, 255, 120, 20))));
        g.Freeze();
        return g;
    }
    private readonly TextBlock _note = new() { Margin = new Thickness(12, 6, 0, 6), Foreground = Brushes.DimGray };
    private List<GeoMesh> _geos = new();
    private Dictionary<string, BitmapSource> _textures = new();
    private bool _first = true;

    public ModelViewer()
    {
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(270) });
        ColumnDefinitions.Add(new ColumnDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition());

        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        bar.Children.Add(_textured); bar.Children.Add(_flat); bar.Children.Add(_uv); bar.Children.Add(_boundsBtn); bar.Children.Add(_note);
        SetRow(bar, 0); SetColumn(bar, 1);
        SetRow(_list, 0); SetRowSpan(_list, 2); SetColumn(_list, 0);
        SetRow(_view, 1); SetColumn(_view, 1);
        SetRow(_uvHost, 1); SetColumn(_uvHost, 1);
        _uvHost.Children.Add(new Viewbox { Child = _uvCanvas, Stretch = Stretch.Uniform, Margin = new Thickness(10) });
        Children.Add(bar); Children.Add(_list); Children.Add(_view); Children.Add(_uvHost);

        foreach (var rb in new[] { _textured, _flat, _uv }) rb.Checked += (_, _) => Refresh(false);
        _boundsBtn.Checked += (_, _) => { if (!_quiet) Refresh(false); };
        _boundsBtn.Unchecked += (_, _) => { if (!_quiet) Refresh(false); };
        _list.SelectionChanged += (_, _) => { if (_uv.IsChecked == true) DrawUv(); };
    }

    public IReadOnlyList<GeoMesh> Geometries => _geos;

    public void Clear(string message)
    {
        _geos = new(); _list.Items.Clear(); _view.Clear(message); _uvCanvas.Children.Clear(); _note.Text = "";
        SetBounds(null, false);
    }

    /// <summary>Collision bounds of the model currently shown (drawn as a translucent orange overlay while the Bounds button is on).</summary>
    public void SetBounds(IEnumerable<GeoMesh>? bounds, bool refresh = true)
    {
        _bounds = bounds?.ToList() ?? new();
        _boundsBtn.IsEnabled = _bounds.Count > 0;
        _boundsBtn.Content = _bounds.Count > 0 ? $"Bounds ({_bounds.Count})" : "Bounds";
        if (_bounds.Count == 0) { _quiet = true; _boundsBtn.IsChecked = false; _quiet = false; }
        if (refresh && _geos.Count > 0) Refresh(false);
    }

    /// <param name="textures">lower-case texture name → decoded image (embedded textures + sibling texture dictionary)</param>
    public void Show(IEnumerable<GeoMesh> geos, Dictionary<string, BitmapSource>? textures, string? note = null)
    {
        _geos = geos.ToList();
        _textures = textures ?? new();
        _first = true;
        _note.Text = note ?? $"{_textures.Count} texture(s) available";
        _list.Items.Clear();
        foreach (var g in _geos)
        {
            var cb = new CheckBox { Content = g.ToString(), IsChecked = true, Margin = new Thickness(2), ToolTip = g.ToString(), Tag = g };
            cb.Checked += (_, _) => { g.Visible = true; Refresh(false); };
            cb.Unchecked += (_, _) => { g.Visible = false; Refresh(false); };
            _list.Items.Add(cb);
        }
        if (_list.Items.Count > 0) _list.SelectedIndex = 0;
        Refresh(true);
    }

    private Material MaterialFor(GeoMesh g)
    {
        if (_textured.IsChecked == true && g.HasUv && g.DiffuseName != null && _textures.TryGetValue(g.DiffuseName.ToLowerInvariant(), out var bmp))
        {
            var brush = new ImageBrush(bmp) { TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 1, 1), Stretch = Stretch.Fill };
            brush.Freeze();
            return new DiffuseMaterial(brush);
        }
        return new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0xC8, 0xCD, 0xD6)));
    }

    private void Refresh(bool refit)
    {
        bool uvMode = _uv.IsChecked == true;
        _view.Visibility = uvMode ? Visibility.Collapsed : Visibility.Visible;
        _uvHost.Visibility = uvMode ? Visibility.Visible : Visibility.Collapsed;
        if (uvMode) { DrawUv(); return; }
        var vis = _geos.Where(g => g.Visible).Select(g => (g.Mesh, MaterialFor(g))).ToList();
        if (_boundsBtn.IsChecked == true) foreach (var b in _bounds) vis.Add((b.Mesh, BoundsMaterial));
        if (vis.Count == 0) { _view.Clear(_geos.Count == 0 ? "No geometry could be decoded." : "All parts hidden."); return; }
        _view.ShowGeos(vis, refit || _first);
        _first = false;
    }

    private void DrawUv()
    {
        _uvCanvas.Children.Clear();
        var g = (_list.SelectedItem as CheckBox)?.Tag as GeoMesh;
        if (g == null || !g.HasUv) { _note.Text = "This geometry has no UV set."; return; }
        _note.Text = g.DiffuseName != null ? $"UV layout over {g.DiffuseName}" : "UV layout";
        if (g.DiffuseName != null && _textures.TryGetValue(g.DiffuseName.ToLowerInvariant(), out var bmp))
            _uvCanvas.Children.Add(new Image { Source = bmp, Width = 512, Height = 512, Stretch = Stretch.Fill, Opacity = 0.65 });
        var sg = new StreamGeometry();
        using (var ctx = sg.Open())
        {
            var uv = g.Mesh.TextureCoordinates; var idx = g.Mesh.TriangleIndices;
            for (int i = 0; i + 2 < idx.Count; i += 3)
            {
                var a = uv[idx[i]]; var b = uv[idx[i + 1]]; var c = uv[idx[i + 2]];
                ctx.BeginFigure(new Point(a.X * 512, a.Y * 512), false, true);
                ctx.LineTo(new Point(b.X * 512, b.Y * 512), true, false);
                ctx.LineTo(new Point(c.X * 512, c.Y * 512), true, false);
            }
        }
        sg.Freeze();
        _uvCanvas.Children.Add(new Path { Data = sg, Stroke = Brushes.DeepSkyBlue, StrokeThickness = 0.6 });
        _uvCanvas.Children.Add(new Rectangle { Width = 512, Height = 512, Stroke = Brushes.White, StrokeThickness = 1, Opacity = 0.5 });
    }
}
