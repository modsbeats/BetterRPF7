using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using BetterRPF7.Services;
using CodeWalker.GameFiles;
using Microsoft.Win32;

namespace BetterRPF7.Views;

/// <summary>
/// Clip list + playback of a clip on a SKINNED MODEL (peds, props, vehicles with a skeleton). Parts can be added one by one
/// (a ped's .yft and its .ydd components share the skeleton of the .yft). Bones can be shown as bars on top of / instead of the model.
/// The skeleton comes from the last model opened in the 3D tab, or from “Skeleton from file…”.
/// </summary>
public sealed class AnimationViewer : Grid
{
    private sealed class Part
    {
        public string Name = "";
        public List<GeoMesh> Geos = new();
        public Dictionary<string, BitmapSource> Textures = new();
        public Dictionary<GeoMesh, MeshGeometry3D> Posed = new();
    }

    private readonly ListBox _clips = new() { BorderThickness = new Thickness(0, 0, 1, 0) };
    private readonly Viewer3D _view = new();
    private readonly Slider _time = new() { Minimum = 0, Maximum = 1, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _status = new() { Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
    private readonly Button _play = new() { Content = "▶ Play", Width = 78, Margin = new Thickness(8, 4, 0, 4) };
    private readonly CheckBox _showModel = new() { Content = "Model", IsChecked = true, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _showBones = new() { Content = "Bones", IsChecked = true, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _textured = new() { Content = "Textures", IsChecked = true, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _speed = new() { Width = 64, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly List<Part> _parts = new();
    private readonly Dictionary<GeoMesh, Material> _materials = new();
    private Skeleton? _skeleton;
    private string _skeletonName = "";
    private ClipItem? _current;
    private DateTime _last;
    private bool _first = true, _scrubbing;
    private int _clipCount;

    public AnimationViewer()
    {
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
        ColumnDefinitions.Add(new ColumnDefinition());
        SetColumn(_clips, 0);

        foreach (var sp in new[] { "0.25x", "0.5x", "1x", "2x" }) _speed.Items.Add(sp);
        _speed.SelectedIndex = 2;

        var right = new DockPanel();

        var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var load = new Button { Content = "Skeleton from file…", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(8, 2, 8, 2) };
        var clear = new Button { Content = "Clear model", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(8, 2, 8, 2) };
        load.Click += (_, _) => LoadSkeletonFromFile();
        clear.Click += (_, _) => ClearModels();
        top.Children.Add(load); top.Children.Add(clear);
        top.Children.Add(_showModel); top.Children.Add(_showBones); top.Children.Add(_textured);
        top.Children.Add(new TextBlock { Text = "Speed", Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        top.Children.Add(_speed);

        var bar = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        DockPanel.SetDock(_play, Dock.Left);
        bar.Children.Add(_play); bar.Children.Add(_time);

        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(_status, Dock.Top); DockPanel.SetDock(bar, Dock.Bottom);
        right.Children.Add(top); right.Children.Add(_status); right.Children.Add(bar); right.Children.Add(_view);
        SetColumn(right, 1);
        Children.Add(_clips); Children.Add(right);

        _clips.SelectionChanged += (_, _) =>
        {
            _current = _clips.SelectedItem as ClipItem;
            _time.Value = 0; _time.Maximum = Math.Max(0.01, _current?.Duration ?? 1);
            Render(0);
        };
        _time.PreviewMouseDown += (_, _) => _scrubbing = true;
        _time.PreviewMouseUp += (_, _) => _scrubbing = false;
        _time.ValueChanged += (_, _) => { if (!_timer.IsEnabled || _scrubbing) Render(_time.Value); };
        _play.Click += (_, _) => Toggle();
        foreach (var cb in new[] { _showModel, _showBones, _textured })
        {
            cb.Checked += (_, _) => { _materials.Clear(); Render(_time.Value); };
            cb.Unchecked += (_, _) => { _materials.Clear(); Render(_time.Value); };
        }
        _timer.Tick += (_, _) =>
        {
            if (_current == null || _scrubbing) return;
            var now = DateTime.UtcNow; double dt = (now - _last).TotalSeconds * SpeedFactor(); _last = now;
            double t = _time.Value + dt;
            if (t > _time.Maximum) t = 0;
            _time.Value = t;
            Render(t);
        };
        Unloaded += (_, _) => _timer.Stop();
    }

    private double SpeedFactor() => _speed.SelectedIndex switch { 0 => 0.25, 1 => 0.5, 3 => 2.0, _ => 1.0 };

    /// <summary>Number of model parts currently loaded.</summary>
    public int PartCount => _parts.Count;

    public void SetSkeleton(Skeleton? skeleton, string name)
    {
        if (skeleton != null && _skeleton != null && !ReferenceEquals(skeleton, _skeleton))
        {
            // a different skeleton: parts built for the old one no longer apply
            _parts.Clear(); _materials.Clear();
        }
        _skeleton = skeleton; _skeletonName = name; _first = true;
        UpdateStatus(); Render(_time.Value);
    }

    /// <summary>Adds (or replaces, by name) a model that is drawn with the playing animation.</summary>
    public void AddModel(string name, IEnumerable<GeoMesh> geos, Dictionary<string, BitmapSource>? textures)
    {
        _parts.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        _parts.Add(new Part { Name = name, Geos = geos.ToList(), Textures = textures ?? new() });
        _first = true;
        UpdateStatus(); Render(_time.Value);
    }

    public void ClearModels() { _parts.Clear(); _materials.Clear(); _first = true; UpdateStatus(); Render(_time.Value); }

    public void SetClips(IReadOnlyList<ClipItem> clips)
    {
        _timer.Stop(); _play.Content = "▶ Play";
        _clips.ItemsSource = clips;
        _clipCount = clips.Count;
        _current = null;
        UpdateStatus();
        if (clips.Count > 0) _clips.SelectedIndex = 0;
    }

    private void UpdateStatus()
    {
        int geos = _parts.Sum(p => p.Geos.Count);
        int skinned = _parts.Sum(p => p.Geos.Count(g => g.Skin != null));
        _status.Text = $"{_clipCount} clips. " +
            (_skeleton == null ? "No skeleton: open a ped/prop model (.yft/.ydd/.ydr) first, or use “Skeleton from file…”."
                               : $"Skeleton: {_skeletonName} ({_skeleton.Bones?.Items?.Length ?? 0} bones). ") +
            (_skeleton != null && _parts.Count == 0 ? "No model loaded: bones only — open a model to see it animated (a ped's .ydd parts are added to the same skeleton). " : "") +
            (_parts.Count > 0 ? $"Model: {string.Join(", ", _parts.Select(p => p.Name))} ({geos} geometries, {skinned} animatable)." : "");
    }

    private void Toggle()
    {
        if (_timer.IsEnabled) { _timer.Stop(); _play.Content = "▶ Play"; }
        else { _last = DateTime.UtcNow; _timer.Start(); _play.Content = "❚❚ Pause"; }
    }

    private Material MaterialFor(Part part, GeoMesh g)
    {
        if (_materials.TryGetValue(g, out var cached)) return cached;
        Material m;
        if (_textured.IsChecked == true && g.HasUv && g.DiffuseName != null && part.Textures.TryGetValue(g.DiffuseName.ToLowerInvariant(), out var bmp))
        {
            var brush = new ImageBrush(bmp) { TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 1, 1), Stretch = Stretch.Fill };
            brush.Freeze();
            m = new DiffuseMaterial(brush);
        }
        else m = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0xC8, 0xCD, 0xD6)));
        _materials[g] = m;
        return m;
    }

    private void Render(double t)
    {
        if (_skeleton == null) { _view.Clear(""); return; }
        try
        {
            if (_current?.Entry.Clip != null) AnimationService.Pose(_skeleton, _current.Entry.Clip, t);
            else AnimationService.PoseBind(_skeleton);

            var geos = new List<(MeshGeometry3D mesh, Material material)>();
            if (_showModel.IsChecked == true)
                foreach (var part in _parts)
                    foreach (var g in part.Geos)
                    {
                        if (!g.Visible) continue;
                        part.Posed.TryGetValue(g, out var target);
                        var posed = AnimationService.PoseMesh(g, _skeleton, target);
                        if (!ReferenceEquals(posed, g.Mesh)) part.Posed[g] = posed;
                        geos.Add((posed, MaterialFor(part, g)));
                    }

            bool bones = _showBones.IsChecked == true || geos.Count == 0;
            if (bones)
            {
                var segs = AnimationService.Segments(_skeleton);
                if (segs.Count > 0)
                {
                    double size = 0;
                    foreach (var (a, b) in segs) size = Math.Max(size, Math.Abs(a.X) + Math.Abs(a.Y) + Math.Abs(a.Z));
                    var mesh = AnimationService.BuildBoneMesh(segs, Math.Max(0.004, size * 0.004));
                    geos.Add((mesh, new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0xFF, 0x9A, 0x3C)))));
                }
            }
            if (geos.Count == 0) { _view.Clear("Skeleton has no bone hierarchy and no model is shown."); return; }
            _view.ShowGeos(geos, _first);
            _first = false;
        }
        catch (Exception ex) { _timer.Stop(); _play.Content = "▶ Play"; _status.Text = "Playback error: " + ex.Message; }
    }

    private void LoadSkeletonFromFile()
    {
        var dlg = new OpenFileDialog { Filter = "PC drawables (*.ydd;*.ydr;*.yft)|*.ydd;*.ydr;*.yft" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var data = File.ReadAllBytes(dlg.FileName);
            var entry = RpfFile.CreateResourceFileEntry(ref data, 0);
            var name = Path.GetFileName(dlg.FileName);
            entry.Name = name; entry.NameLower = name.ToLowerInvariant();
            var payload = ResourceBuilder.Decompress(data);
            object? file = Path.GetExtension(name).ToLowerInvariant() switch
            {
                ".ydd" => RpfFile.GetFile<YddFile>(entry, payload),
                ".ydr" => RpfFile.GetFile<YdrFile>(entry, payload),
                ".yft" => RpfFile.GetFile<YftFile>(entry, payload),
                _ => null
            };
            var sk = AnimationService.SkeletonOf(file);
            if (sk == null) { MessageBox.Show("That file has no skeleton."); return; }
            SetSkeleton(sk, name);
            if (file != null) AddModel(name, ModelService.Build(file), ModelService.EmbeddedTextures(file));
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Skeleton"); }
    }
}
