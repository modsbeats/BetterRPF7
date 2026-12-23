using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace BetterRPF7.Views;

/// <summary>Top-down plot of YMAP entities (X right, Y up). Wheel = zoom, drag = pan. Hover shows the archetype name.</summary>
public sealed class MapView : Grid
{
    private readonly Canvas _canvas = new() { ClipToBounds = false };
    private readonly TextBlock _label = new() { Margin = new Thickness(8), Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Top };
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TranslateTransform _move = new();
    private Point _last;

    public MapView()
    {
        Background = new SolidColorBrush(Color.FromRgb(0x20, 0x26, 0x2E));
        ClipToBounds = true;
        var tg = new TransformGroup(); tg.Children.Add(_scale); tg.Children.Add(_move);
        _canvas.RenderTransform = tg;
        Children.Add(_canvas); Children.Add(_label);
        MouseWheel += (_, e) =>
        {
            double f = e.Delta > 0 ? 1.2 : 1 / 1.2;
            var p = e.GetPosition(this);
            _move.X = p.X - (p.X - _move.X) * f; _move.Y = p.Y - (p.Y - _move.Y) * f;
            _scale.ScaleX *= f; _scale.ScaleY *= f;
        };
        MouseDown += (_, e) => { _last = e.GetPosition(this); CaptureMouse(); };
        MouseUp += (_, _) => ReleaseMouseCapture();
        MouseMove += (_, e) =>
        {
            if (!IsMouseCaptured) return;
            var p = e.GetPosition(this);
            _move.X += p.X - _last.X; _move.Y += p.Y - _last.Y; _last = p;
        };
    }

    public void Show(IReadOnlyList<(float x, float y, string name)> pts)
    {
        _canvas.Children.Clear();
        _scale.ScaleX = _scale.ScaleY = 1; _move.X = _move.Y = 0;
        if (pts.Count == 0) { _label.Text = "No entities in this map."; return; }
        float minX = pts.Min(p => p.x), maxX = pts.Max(p => p.x), minY = pts.Min(p => p.y), maxY = pts.Max(p => p.y);
        double w = Math.Max(ActualWidth, 600), h = Math.Max(ActualHeight, 400);
        double k = Math.Min((w - 40) / Math.Max(1, maxX - minX), (h - 40) / Math.Max(1, maxY - minY));
        foreach (var (x, y, name) in pts)
        {
            var dot = new Ellipse { Width = 5, Height = 5, Fill = Brushes.DeepSkyBlue, ToolTip = name };
            dot.MouseEnter += (_, _) => _label.Text = name;
            Canvas.SetLeft(dot, 20 + (x - minX) * k - 2.5);
            Canvas.SetTop(dot, h - 20 - (y - minY) * k - 2.5);
            _canvas.Children.Add(dot);
        }
        _label.Text = $"{pts.Count:N0} entities   X {minX:F0}…{maxX:F0}   Y {minY:F0}…{maxY:F0}";
    }
}
