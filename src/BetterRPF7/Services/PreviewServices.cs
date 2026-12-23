using System.Text;
using System.Windows.Media.Media3D;
using CodeWalker.GameFiles;

namespace BetterRPF7.Services;

public static class HexDump
{
    public static string Make(byte[] data, int maxBytes = 256 * 1024)
    {
        int n = Math.Min(data.Length, maxBytes);
        var sb = new StringBuilder(n * 4);
        for (int i = 0; i < n; i += 16)
        {
            sb.Append(i.ToString("X8")).Append("  ");
            for (int j = 0; j < 16; j++)
            {
                sb.Append(i + j < n ? data[i + j].ToString("X2") : "  ").Append(' ');
                if (j == 7) sb.Append(' ');
            }
            sb.Append(' ');
            for (int j = 0; j < 16 && i + j < n; j++)
            {
                byte b = data[i + j];
                sb.Append(b >= 32 && b < 127 ? (char)b : '.');
            }
            sb.AppendLine();
        }
        if (n < data.Length) sb.AppendLine($"… {data.Length - n:N0} more bytes not shown");
        return sb.ToString();
    }

    public static bool LooksLikeText(byte[] d)
    {
        int n = Math.Min(d.Length, 4096);
        if (n == 0) return true;
        int bad = 0;
        for (int i = 0; i < n; i++) if (d[i] == 0 || (d[i] < 9) || (d[i] > 13 && d[i] < 32)) bad++;
        return bad * 50 < n;
    }
}

public static class MeshService
{
    /// <summary>Collects the highest-LOD geometry of a drawable into one WPF mesh. Position is vertex component 0.</summary>
    public static MeshGeometry3D? Build(DrawableBase? d)
    {
        if (d == null) return null;
        var models = d.DrawableModels?.High ?? d.AllModels;
        if (models == null) return null;

        var mesh = new MeshGeometry3D();
        foreach (var m in models)
        {
            if (m?.Geometries == null) continue;
            foreach (var g in m.Geometries)
            {
                var vd = g?.VertexData; var ib = g?.IndexBuffer;
                if (vd == null || ib?.Indices == null || vd.VertexCount <= 0) continue;   // Gen9 layouts are not decoded yet
                int baseIdx = mesh.Positions.Count;
                for (int v = 0; v < vd.VertexCount; v++)
                {
                    var p = vd.GetVector3(v, 0);
                    mesh.Positions.Add(new Point3D(p.X, p.Y, p.Z));
                }
                int tri = ib.Indices.Length / 3 * 3;
                for (int i = 0; i < tri; i++)
                {
                    int idx = baseIdx + ib.Indices[i];
                    if (idx >= mesh.Positions.Count) { idx = baseIdx; }
                    mesh.TriangleIndices.Add(idx);
                }
            }
        }
        return mesh.Positions.Count == 0 ? null : mesh;
    }

    public static List<(string name, MeshGeometry3D mesh)> BuildAll(object file)
    {
        var res = new List<(string, MeshGeometry3D)>();
        switch (file)
        {
            case YdrFile ydr:
                if (Build(ydr.Drawable) is { } a) res.Add((ydr.Name ?? "drawable", a));
                break;
            case YddFile ydd when ydd.Drawables != null:
                int i = 0;
                foreach (var dr in ydd.Drawables) { if (Build(dr) is { } m) res.Add(($"drawable {i}", m)); i++; }
                break;
            case YftFile yft:
                if (Build(yft.Fragment?.Drawable) is { } f) res.Add(("fragment", f));
                break;
        }
        return res;
    }
}

public static class MapService
{
    public static List<(float x, float y, string name)> Entities(YmapFile ymap)
    {
        var list = new List<(float, float, string)>();
        if (ymap.AllEntities == null) return list;
        foreach (var e in ymap.AllEntities)
            list.Add((e.Position.X, e.Position.Y, e.Archetype?.Name ?? e.CEntityDef.archetypeName.ToString()));
        return list;
    }
}
