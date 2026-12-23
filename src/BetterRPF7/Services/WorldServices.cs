using System.Windows.Media.Media3D;
using CodeWalker.GameFiles;

namespace BetterRPF7.Services;

/// <summary>Collision (ybn/xbn/cbn) → triangle meshes. Every child of a composite becomes its own mesh so it can be toggled.</summary>
public static class BoundsService
{
    public static List<GeoMesh> Build(YbnFile? ybn)
    {
        var list = new List<GeoMesh>();
        if (ybn?.Bounds != null) Walk(ybn.Bounds, list, "bounds");
        return list;
    }

    /// <summary>Collision stored inside a model: ydr drawable bound, ydd drawable bounds, yft physics bound (falls back to the fragment drawable's).</summary>
    public static List<GeoMesh> Build(object? file)
    {
        var list = new List<GeoMesh>();
        switch (file)
        {
            case YbnFile ybn: return Build(ybn);
            case YbdFile ybd: return Build(ybd);
            case YdrFile ydr: if (ydr.Drawable?.Bound != null) Walk(ydr.Drawable.Bound, list, "drawable"); break;
            case YddFile ydd when ydd.Drawables != null:
                for (int i = 0; i < ydd.Drawables.Length; i++)
                    if (ydd.Drawables[i]?.Bound != null) Walk(ydd.Drawables[i].Bound, list, $"drawable {i}");
                break;
            case YftFile yft:
                var frag = yft.Fragment;
                var bound = frag?.PhysicsLODGroup?.PhysicsLOD1?.Archetype1?.Bound ?? frag?.Drawable?.Bound;
                if (bound != null) Walk(bound, list, "fragment");
                break;
        }
        return list;
    }

    /// <summary>Every bound of a bound dictionary (.ybd), named by its hash.</summary>
    public static List<GeoMesh> Build(YbdFile? ybd)
    {
        var list = new List<GeoMesh>();
        var bounds = ybd?.Dictionary?.Bounds?.data_items;
        var names = ybd?.Dictionary?.BoundNameHashes?.data_items;
        if (bounds == null) return list;
        for (int i = 0; i < bounds.Length; i++)
        {
            if (bounds[i] == null) continue;
            string nm = names != null && i < names.Length ? (JenkIndex.TryGetString(names[i]) ?? "0x" + names[i].ToString("X8")) : "bound " + i;
            Walk(bounds[i], list, nm);
        }
        return list;
    }

    private static void Walk(Bounds b, List<GeoMesh> list, string path)
    {
        switch (b)
        {
            case BoundComposite comp:
                var kids = comp.Children?.data_items;
                if (kids != null) for (int i = 0; i < kids.Length; i++) if (kids[i] != null) Walk(kids[i], list, $"{path}/child {i}");
                break;
            case BoundGeometry geo:      // BoundBVH derives from BoundGeometry
                var mesh = new MeshGeometry3D();
                var polys = geo.Polygons;
                if (polys != null)
                    foreach (var poly in polys)
                    {
                        if (poly is not BoundPolygonTriangle t) continue;
                        int i0 = mesh.Positions.Count;
                        foreach (var vi in new[] { t.vertIndex1, t.vertIndex2, t.vertIndex3 })
                        {
                            var p = geo.GetVertexPos(vi);
                            mesh.Positions.Add(new Point3D(p.X, p.Y, p.Z));
                        }
                        mesh.TriangleIndices.Add(i0); mesh.TriangleIndices.Add(i0 + 1); mesh.TriangleIndices.Add(i0 + 2);
                    }
                if (mesh.Positions.Count > 0) list.Add(new GeoMesh { Name = path, Shader = b.GetType().Name, Mesh = mesh });
                break;
            default:                     // box / sphere / capsule / cylinder: show the bounding box
                list.Add(new GeoMesh { Name = path, Shader = b.GetType().Name, Mesh = Box(b.BoxMin, b.BoxMax, b.Transform) });
                break;
        }
    }

    private static MeshGeometry3D Box(SharpDX.Vector3 min, SharpDX.Vector3 max, SharpDX.Matrix tr)
    {
        var m = new MeshGeometry3D();
        var c = new SharpDX.Vector3[8];
        for (int i = 0; i < 8; i++)
        {
            var v = new SharpDX.Vector3((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);
            var w = SharpDX.Vector3.TransformCoordinate(v, tr);
            m.Positions.Add(new Point3D(w.X, w.Y, w.Z));
        }
        int[] f = { 0, 2, 1, 1, 2, 3, 4, 5, 6, 5, 7, 6, 0, 1, 4, 1, 5, 4, 2, 6, 3, 3, 6, 7, 0, 4, 2, 2, 4, 6, 1, 3, 5, 3, 7, 5 };
        foreach (var i in f) m.TriangleIndices.Add(i);
        return m;
    }
}

public static class NavService
{
    /// <summary>Nav mesh polygons as one triangle fan mesh per poly group (single mesh; polygons are small).</summary>
    public static List<GeoMesh> Build(YnvFile? ynv)
    {
        var list = new List<GeoMesh>();
        if (ynv?.Polys == null) return list;
        var mesh = new MeshGeometry3D();
        foreach (var poly in ynv.Polys)
        {
            var v = poly?.Vertices;
            if (v == null || v.Length < 3) continue;
            int b = mesh.Positions.Count;
            foreach (var p in v) mesh.Positions.Add(new Point3D(p.X, p.Y, p.Z));
            for (int t = 0; t < v.Length - 2; t++) { mesh.TriangleIndices.Add(b); mesh.TriangleIndices.Add(b + t + 1); mesh.TriangleIndices.Add(b + t + 2); }
        }
        if (mesh.Positions.Count > 0) list.Add(new GeoMesh { Name = "navmesh", Shader = $"{ynv.Polys.Count:N0} polygons", Mesh = mesh });
        return list;
    }
}

public static class RecordService
{
    public static List<(float x, float y, string name)> Waypoints(YwrFile? ywr)
    {
        var res = new List<(float, float, string)>();
        var items = ywr?.Waypoints?.Entries;
        if (items == null) return res;
        int i = 0;
        foreach (var e in items) res.Add((e.Position.X, e.Position.Y, "waypoint " + i++));
        return res;
    }

    public static List<(float x, float y, string name)> VehiclePath(YvrFile? yvr)
    {
        var res = new List<(float, float, string)>();
        var items = yvr?.Records?.Entries?.data_items;
        if (items == null) return res;
        foreach (var e in items) res.Add((e.Position.X, e.Position.Y, $"t={e.Time} steer={e.SteeringAngle} gas={e.GasPedalPower}"));
        return res;
    }

    public static List<string> Expressions(YedFile? yed)
    {
        var res = new List<string>();
        var hashes = yed?.ExpressionDictionary?.ExpressionNameHashes?.data_items;
        if (hashes == null) return res;
        foreach (var h in hashes)
            res.Add(JenkIndex.TryGetString(h) ?? "0x" + h.Hex);
        return res;
    }
}
