using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace BetterRPF7.Views;

/// <summary>Minimal orbit viewer (left drag = orbit, wheel = zoom, right drag = pan) using plain WPF 3D, no extra packages.</summary>
public sealed class Viewer3D : Grid
{
    private readonly Viewport3D _vp = new() { ClipToBounds = true };
    private readonly PerspectiveCamera _cam = new() { FieldOfView = 50, UpDirection = new Vector3D(0, 0, 1) };
    private readonly ModelVisual3D _content = new();
    private readonly TextBlock _info = new() { Margin = new Thickness(8), Foreground = Brushes.DimGray, VerticalAlignment = VerticalAlignment.Top };
    private double _yaw = 0.8, _pitch = 0.5, _dist = 5;
    private Point3D _target;
    private Point _last;
    public bool Wireframe { get; set; }

    public Viewer3D()
    {
        Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x2F, 0x36));
        _vp.Camera = _cam;
        _vp.Children.Add(new ModelVisual3D { Content = new AmbientLight(Color.FromRgb(90, 90, 90)) });
        _vp.Children.Add(new ModelVisual3D { Content = new DirectionalLight(Colors.White, new Vector3D(-1, -1, -1.5)) });
        _vp.Children.Add(new ModelVisual3D { Content = new DirectionalLight(Color.FromRgb(120, 120, 140), new Vector3D(1, 1, 0.5)) });
        _vp.Children.Add(_content);
        Children.Add(_vp);
        Children.Add(_info);
        MouseDown += (_, e) => { _last = e.GetPosition(this); CaptureMouse(); };
        MouseUp += (_, _) => ReleaseMouseCapture();
        MouseMove += OnMove;
        MouseWheel += (_, e) => { _dist *= e.Delta > 0 ? 0.88 : 1.14; UpdateCamera(); };
        UpdateCamera();
    }

    public void Show(IEnumerable<(string name, MeshGeometry3D mesh)> meshes, bool refit = true)
    {
        var group = new Model3DGroup();
        var bounds = Rect3D.Empty;
        int tris = 0, n = 0;
        var mat = new MaterialGroup();
        mat.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0xC8, 0xCD, 0xD6))));
        foreach (var (_, mesh) in meshes)
        {
            mesh.Normals = ComputeNormals(mesh);
            var gm = new GeometryModel3D(mesh, mat) { BackMaterial = new DiffuseMaterial(Brushes.SlateGray) };
            group.Children.Add(gm);
            bounds.Union(mesh.Bounds);
            tris += mesh.TriangleIndices.Count / 3; n++;
        }
        _content.Content = group;
        if (refit && !bounds.IsEmpty)
        {
            _target = new Point3D(bounds.X + bounds.SizeX / 2, bounds.Y + bounds.SizeY / 2, bounds.Z + bounds.SizeZ / 2);
            _dist = Math.Max(0.1, Math.Max(bounds.SizeX, Math.Max(bounds.SizeY, bounds.SizeZ)) * 1.8);
        }
        _info.Text = $"{n} mesh(es), {tris:N0} triangles";
        UpdateCamera();
    }

    /// <summary>Shows geometries with an individual material each (textured / flat), keeping or refitting the camera.</summary>
    public void ShowGeos(IEnumerable<(MeshGeometry3D mesh, Material material)> geos, bool refit)
    {
        var group = new Model3DGroup();
        var bounds = Rect3D.Empty;
        int tris = 0, n = 0;
        foreach (var (mesh, material) in geos)
        {
            if (mesh.Normals.Count != mesh.Positions.Count) mesh.Normals = ComputeNormals(mesh);
            group.Children.Add(new GeometryModel3D(mesh, material) { BackMaterial = new DiffuseMaterial(Brushes.SlateGray) });
            bounds.Union(mesh.Bounds);
            tris += mesh.TriangleIndices.Count / 3; n++;
        }
        _content.Content = group;
        if (refit && !bounds.IsEmpty)
        {
            _target = new Point3D(bounds.X + bounds.SizeX / 2, bounds.Y + bounds.SizeY / 2, bounds.Z + bounds.SizeZ / 2);
            _dist = Math.Max(0.1, Math.Max(bounds.SizeX, Math.Max(bounds.SizeY, bounds.SizeZ)) * 1.8);
        }
        _info.Text = $"{n} mesh(es), {tris:N0} triangles";
        UpdateCamera();
    }

    public void Clear(string message) { _content.Content = null; _info.Text = message; }

    private static Vector3DCollection ComputeNormals(MeshGeometry3D m)
    {
        var normals = new Vector3D[m.Positions.Count];
        for (int i = 0; i + 2 < m.TriangleIndices.Count; i += 3)
        {
            int a = m.TriangleIndices[i], b = m.TriangleIndices[i + 1], c = m.TriangleIndices[i + 2];
            var nrm = Vector3D.CrossProduct(m.Positions[b] - m.Positions[a], m.Positions[c] - m.Positions[a]);
            normals[a] += nrm; normals[b] += nrm; normals[c] += nrm;
        }
        var res = new Vector3DCollection(normals.Length);
        foreach (var v in normals) { var t = v; if (t.LengthSquared > 0) t.Normalize(); res.Add(t); }
        return res;
    }

    private void OnMove(object s, MouseEventArgs e)
    {
        if (!IsMouseCaptured) return;
        var p = e.GetPosition(this);
        double dx = p.X - _last.X, dy = p.Y - _last.Y;
        _last = p;
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            _yaw -= dx * 0.01;
            _pitch = Math.Clamp(_pitch + dy * 0.01, -1.5, 1.5);
        }
        else if (e.RightButton == MouseButtonState.Pressed)
        {
            double k = _dist * 0.0016;
            var right = new Vector3D(-Math.Sin(_yaw), Math.Cos(_yaw), 0);
            _target += right * (-dx * k) + new Vector3D(0, 0, 1) * (dy * k);
        }
        UpdateCamera();
    }

    private void UpdateCamera()
    {
        var off = new Vector3D(Math.Cos(_yaw) * Math.Cos(_pitch), Math.Sin(_yaw) * Math.Cos(_pitch), Math.Sin(_pitch)) * _dist;
        _cam.Position = _target + off;
        _cam.LookDirection = -off;
        _cam.NearPlaneDistance = Math.Max(0.001, _dist / 500);
        _cam.FarPlaneDistance = _dist * 500;
    }
}
