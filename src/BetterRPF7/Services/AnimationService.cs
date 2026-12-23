using System.Windows.Media.Media3D;
using CodeWalker.GameFiles;
using System.Windows.Media;

namespace BetterRPF7.Services;

public sealed record ClipItem(string Name, ClipMapEntry Entry, float Duration)
{
    public override string ToString() => $"{Name}   {Duration:F2}s";
}

/// <summary>
/// Plays a CodeWalker clip on a skeleton and exposes the resulting bone segments. The track handling follows
/// CodeWalker's own renderer: track 0 = bone translation, 1 = bone rotation, 2 = scale. Root-motion and
/// facial tracks (5, 6, 24-26, ...) are not applied.
/// </summary>
public static class AnimationService
{
    public static List<ClipItem> ListClips(YcdFile ycd)
    {
        var list = new List<ClipItem>();
        if (ycd?.ClipMapEntries == null) return list;
        foreach (var e in ycd.ClipMapEntries)
        {
            var c = e.Clip;
            if (c == null) continue;
            list.Add(new ClipItem(string.IsNullOrEmpty(c.Name) ? e.Hash.ToString() : c.Name, e, Duration(c)));
        }
        return list;
    }

    public static float Duration(ClipBase clip) => clip switch
    {
        ClipAnimation ca => ca.Rate > 0 ? (ca.EndTime - ca.StartTime) / ca.Rate : ca.EndTime - ca.StartTime,
        ClipAnimationList cl => cl.Duration,
        _ => 0f
    };

    public static Skeleton? SkeletonOf(object? file) => file switch
    {
        YdrFile ydr => ydr.Drawable?.Skeleton,
        YddFile ydd => ydd.Drawables?.FirstOrDefault(d => d?.Skeleton != null)?.Skeleton,
        YftFile yft => yft.Fragment?.Drawable?.Skeleton,
        _ => null
    };

    private static void Prepare(Skeleton skel)
    {
        if (skel.BonesMap == null || skel.BonesSorted == null) skel.BuildBonesMap();
    }

    /// <summary>Poses <paramref name="skel"/> at <paramref name="time"/> seconds of the clip (looping).</summary>
    public static void Pose(Skeleton skel, ClipBase clip, double time)
    {
        Prepare(skel);
        if (skel.Bones?.Items == null) return;
        foreach (var b in skel.Bones.Items) b.ResetAnimTransform();

        if (clip is ClipAnimation ca && ca.Animation != null)
            Apply(skel, ca.Animation, ca.GetPlaybackTime(time));
        else if (clip is ClipAnimationList cl && cl.Animations != null)
            foreach (var e in cl.Animations)
                if (e?.Animation != null) Apply(skel, e.Animation, e.GetPlaybackTime(time));

        var sorted = skel.BonesSorted ?? skel.Bones.Items;
        foreach (var b in sorted) { b.UpdateAnimTransform(); b.UpdateSkinTransform(); }   // skin = bind-inverse * animated transform
    }

    /// <summary>
    /// Skins a geometry with the CURRENT pose of <paramref name="skel"/> (call <see cref="Pose"/> first). The result keeps the
    /// geometry's triangles and UVs; <paramref name="target"/> is reused between frames so WPF does not rebuild it.
    /// Geometries without skin data come back unchanged.
    /// </summary>
    public static MeshGeometry3D PoseMesh(GeoMesh g, Skeleton skel, MeshGeometry3D? target)
    {
        var skin = g.Skin; var bones = skel.Bones?.Items;
        if (skin == null || bones == null || bones.Length == 0) return g.Mesh;

        if (target == null)
        {
            target = new MeshGeometry3D { TriangleIndices = g.Mesh.TriangleIndices, TextureCoordinates = g.Mesh.TextureCoordinates };
        }
        int n = skin.Rest.Length;
        var pos = new Point3D[n];

        Point3D Xf(Point3D p, in SharpDX.Matrix m) => new(
            p.X * m.M11 + p.Y * m.M21 + p.Z * m.M31 + m.M41,
            p.X * m.M12 + p.Y * m.M22 + p.Z * m.M32 + m.M42,
            p.X * m.M13 + p.Y * m.M23 + p.Z * m.M33 + m.M43);

        if (skin.Indices == null || skin.Weights == null)
        {
            // rigid: the whole geometry follows one bone
            int bi = skin.RigidBone;
            if (bi < 0 || bi >= bones.Length) return g.Mesh;
            var m = bones[bi].SkinTransform;
            for (int v = 0; v < n; v++) pos[v] = Xf(skin.Rest[v], m);
        }
        else
        {
            var ids = skin.BoneIds;
            for (int v = 0; v < n; v++)
            {
                double x = 0, y = 0, z = 0, sum = 0;
                for (int k = 0; k < 4; k++)
                {
                    float w = skin.Weights[v * 4 + k];
                    if (w <= 0f) continue;
                    int li = skin.Indices[v * 4 + k];
                    int bi = ids != null && li < ids.Length ? ids[li] : li;     // blend index -> skeleton bone
                    if (bi < 0 || bi >= bones.Length) continue;
                    var p = Xf(skin.Rest[v], bones[bi].SkinTransform);
                    x += p.X * w; y += p.Y * w; z += p.Z * w; sum += w;
                }
                pos[v] = sum > 1e-6 ? new Point3D(x / sum, y / sum, z / sum) : skin.Rest[v];
            }
        }

        target.Positions = new Point3DCollection(pos);
        target.Normals = ComputeNormals(target.Positions, target.TriangleIndices);
        return target;
    }

    private static Vector3DCollection ComputeNormals(Point3DCollection pos, Int32Collection tri)
    {
        var normals = new Vector3D[pos.Count];
        for (int i = 0; i + 2 < tri.Count; i += 3)
        {
            int a = tri[i], b = tri[i + 1], c = tri[i + 2];
            var nrm = Vector3D.CrossProduct(pos[b] - pos[a], pos[c] - pos[a]);
            normals[a] += nrm; normals[b] += nrm; normals[c] += nrm;
        }
        var res = new Vector3DCollection(normals.Length);
        foreach (var v in normals) { var t = v; if (t.LengthSquared > 0) t.Normalize(); res.Add(t); }
        return res;
    }

    /// <summary>Resets the skeleton to its bind pose.</summary>
    public static void PoseBind(Skeleton skel)
    {
        Prepare(skel);
        if (skel.Bones?.Items == null) return;
        foreach (var b in skel.Bones.Items) b.ResetAnimTransform();
        var sorted = skel.BonesSorted ?? skel.Bones.Items;
        foreach (var b in sorted) { b.UpdateAnimTransform(); b.UpdateSkinTransform(); }
    }

    private static void Apply(Skeleton skel, Animation anim, float t)
    {
        if (anim.BoneIds?.data_items == null || anim.Sequences?.data_items == null) return;
        var frame = anim.GetFramePosition(t);
        var ids = anim.BoneIds.data_items;
        for (int i = 0; i < ids.Length; i++)
        {
            if (!skel.BonesMap.TryGetValue(ids[i].BoneId, out var bone) || bone == null) continue;
            switch (ids[i].Track)
            {
                case 0: { var v = anim.EvaluateVector4(frame, i, true); bone.AnimTranslation = new SharpDX.Vector3(v.X, v.Y, v.Z); break; }
                case 1: bone.AnimRotation = anim.EvaluateQuaternion(frame, i, true); break;
                case 2: { var v = anim.EvaluateVector4(frame, i, true); bone.AnimScale = new SharpDX.Vector3(v.X, v.Y, v.Z); break; }
            }
        }
    }

    /// <summary>Parent→child segments of the current pose, in skeleton space.</summary>
    public static List<(Point3D a, Point3D b)> Segments(Skeleton skel)
    {
        var res = new List<(Point3D, Point3D)>();
        if (skel.Bones?.Items == null) return res;
        foreach (var b in skel.Bones.Items)
        {
            if (b.Parent == null) continue;
            var p = b.Parent.AnimTransform.TranslationVector; var c = b.AnimTransform.TranslationVector;
            res.Add((new Point3D(p.X, p.Y, p.Z), new Point3D(c.X, c.Y, c.Z)));
        }
        return res;
    }

    /// <summary>Thin 4-sided prisms along each segment, since WPF 3D has no line primitive.</summary>
    public static MeshGeometry3D BuildBoneMesh(IReadOnlyList<(Point3D a, Point3D b)> segs, double thickness)
    {
        var m = new MeshGeometry3D();
        foreach (var (a, b) in segs)
        {
            var d = b - a; double len = d.Length;
            if (len < 1e-6) continue;
            d.Normalize();
            var up = Math.Abs(d.Z) > 0.9 ? new Vector3D(1, 0, 0) : new Vector3D(0, 0, 1);
            var u = Vector3D.CrossProduct(d, up); u.Normalize();
            var v = Vector3D.CrossProduct(d, u); v.Normalize();
            u *= thickness; v *= thickness;
            int i0 = m.Positions.Count;
            var offs = new[] { u + v, u - v, -u - v, -u + v };
            foreach (var o in offs) m.Positions.Add(a + o);
            foreach (var o in offs) m.Positions.Add(b + o);
            for (int k = 0; k < 4; k++)
            {
                int k2 = (k + 1) % 4;
                m.TriangleIndices.Add(i0 + k); m.TriangleIndices.Add(i0 + k2); m.TriangleIndices.Add(i0 + 4 + k2);
                m.TriangleIndices.Add(i0 + k); m.TriangleIndices.Add(i0 + 4 + k2); m.TriangleIndices.Add(i0 + 4 + k);
            }
        }
        return m;
    }
}
