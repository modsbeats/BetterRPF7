using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;
using CodeWalker.GameFiles;

namespace BetterRPF7.Services;

/// <summary>One drawable geometry = one mesh with its UVs and the diffuse texture its shader refers to.</summary>
public sealed class GeoMesh
{
    public string Name { get; init; } = "";
    public string Shader { get; init; } = "";
    public string? DiffuseName { get; init; }
    public MeshGeometry3D Mesh { get; init; } = new();
    public bool HasUv { get; init; }
    public int Triangles => Mesh.TriangleIndices.Count / 3;
    public bool Visible { get; set; } = true;
    /// <summary>Rest-pose vertices plus bone weights/indices; null when the geometry cannot be animated.</summary>
    public SkinData? Skin { get; init; }
    public override string ToString() => $"{Name}  [{Shader}]  {Triangles:N0} tris" + (DiffuseName != null ? $"  tex: {DiffuseName}" : "");
}

/// <summary>
/// Everything needed to pose a geometry with a skeleton. Skinned geometries (peds) blend up to four bones per vertex;
/// the blend index goes through <see cref="BoneIds"/> to a skeleton bone. Rigid geometries follow one bone
/// (<see cref="RigidBone"/>, from the model's skeleton binding).
/// </summary>
public sealed class SkinData
{
    public Point3D[] Rest { get; init; } = Array.Empty<Point3D>();
    public byte[]? Indices { get; init; }          // 4 per vertex
    public float[]? Weights { get; init; }         // 4 per vertex
    public ushort[]? BoneIds { get; init; }
    public int RigidBone { get; init; } = -1;
}

public static class ModelService
{
    private const int BlendWeights = 1, BlendIndices = 2;

    private const int TexCoord0 = 6;      // vertex component index of the first UV set

    public static List<GeoMesh> Build(object file)
    {
        var res = new List<GeoMesh>();
        switch (file)
        {
            case YdrFile ydr: AddDrawable(res, ydr.Drawable, "drawable"); break;
            case YddFile ydd when ydd.Drawables != null:
                for (int i = 0; i < ydd.Drawables.Length; i++) AddDrawable(res, ydd.Drawables[i], $"drawable {i}");
                break;
            case YftFile yft: AddDrawable(res, yft.Fragment?.Drawable, "fragment"); break;
        }
        return res;
    }

    private static void AddDrawable(List<GeoMesh> list, DrawableBase? d, string label)
    {
        var models = d?.DrawableModels?.High ?? d?.AllModels;
        if (d == null || models == null) return;
        var shaders = d.ShaderGroup?.Shaders?.data_items;

        for (int mi = 0; mi < models.Length; mi++)
        {
            var m = models[mi];
            if (m?.Geometries == null) continue;
            int rigidBone = (int)((m.SkeletonBinding >> 24) & 0xFF);
            bool skinnedModel = ((m.SkeletonBinding >> 8) & 0xFF) != 0;
            for (int gi = 0; gi < m.Geometries.Length; gi++)
            {
                var g = m.Geometries[gi];
                var vd = g?.VertexData; var ib = g?.IndexBuffer;
                if (vd == null || ib?.Indices == null || vd.VertexCount <= 0) continue;

                bool uv = vd.Info != null && (vd.Info.Flags & (1u << TexCoord0)) != 0;
                var mesh = new MeshGeometry3D();
                for (int v = 0; v < vd.VertexCount; v++)
                {
                    var p = vd.GetVector3(v, 0);
                    mesh.Positions.Add(new Point3D(p.X, p.Y, p.Z));
                    if (uv) { var t = vd.GetVector2(v, TexCoord0); mesh.TextureCoordinates.Add(new System.Windows.Point(t.X, t.Y)); }
                }
                int tri = ib.Indices.Length / 3 * 3;
                for (int i = 0; i < tri; i++)
                {
                    int idx = ib.Indices[i];
                    mesh.TriangleIndices.Add(idx < mesh.Positions.Count ? idx : 0);
                }

                // --- animation data
                SkinData? skin = null;
                try
                {
                    var rest = new Point3D[mesh.Positions.Count];
                    for (int v = 0; v < rest.Length; v++) rest[v] = mesh.Positions[v];
                    bool hasBlend = vd.Info != null && (vd.Info.Flags & (1u << BlendWeights)) != 0 && (vd.Info.Flags & (1u << BlendIndices)) != 0;
                    if (skinnedModel && hasBlend)
                    {
                        var idx = new byte[rest.Length * 4]; var wts = new float[rest.Length * 4];
                        for (int v = 0; v < rest.Length; v++)
                        {
                            var w = vd.GetColour(v, BlendWeights); var ix = vd.GetUByte4(v, BlendIndices);
                            wts[v * 4] = w.R / 255f; wts[v * 4 + 1] = w.G / 255f; wts[v * 4 + 2] = w.B / 255f; wts[v * 4 + 3] = w.A / 255f;
                            idx[v * 4] = ix.R; idx[v * 4 + 1] = ix.G; idx[v * 4 + 2] = ix.B; idx[v * 4 + 3] = ix.A;
                        }
                        skin = new SkinData { Rest = rest, Indices = idx, Weights = wts, BoneIds = g.BoneIds };
                    }
                    else skin = new SkinData { Rest = rest, RigidBone = rigidBone };
                }
                catch { skin = null; }

                string shaderName = ""; string? diffuse = null;
                if (shaders != null && g.ShaderID < shaders.Length && shaders[g.ShaderID] is { } sh)
                {
                    shaderName = JenkIndex.TryGetString(sh.FileName.Hash) ?? sh.FileName.ToString();
                    diffuse = DiffuseTextureName(sh);
                }
                list.Add(new GeoMesh { Name = $"{label} / model {mi} / geo {gi}", Shader = shaderName, DiffuseName = diffuse, Mesh = mesh, HasUv = uv, Skin = skin });
            }
        }
    }

    /// <summary>Name of the texture bound to the DiffuseSampler (or the first texture parameter if there is none).</summary>
    private static string? DiffuseTextureName(ShaderFX sh)
    {
        var pl = sh.ParametersList;
        if (pl?.Parameters == null || pl.Hashes == null) return null;
        string? first = null;
        for (int i = 0; i < pl.Parameters.Length && i < pl.Hashes.Length; i++)
        {
            if (pl.Parameters[i]?.Data is not TextureBase tb) continue;
            first ??= tb.Name;
            if ((uint)pl.Hashes[i] == (uint)ShaderParamNames.DiffuseSampler) return tb.Name;
        }
        return first;
    }

    /// <summary>Textures embedded in the drawable's shader group (ydr) — keyed by lower-case name.</summary>
    public static Dictionary<string, BitmapSource> EmbeddedTextures(object file)
    {
        var res = new Dictionary<string, BitmapSource>();
        void Add(DrawableBase? d)
        {
            var items = d?.ShaderGroup?.TextureDictionary?.Textures?.data_items;
            if (items == null) return;
            foreach (var t in items)
            {
                var ti = TextureService.Decode(t);
                if (ti.Image != null && !string.IsNullOrEmpty(ti.Name)) res[ti.Name.ToLowerInvariant()] = ti.Image;
            }
        }
        switch (file)
        {
            case YdrFile ydr: Add(ydr.Drawable); break;
            case YddFile ydd when ydd.Drawables != null: foreach (var d in ydd.Drawables) Add(d); break;
            case YftFile yft: Add(yft.Fragment?.Drawable); break;
        }
        return res;
    }

    public static Dictionary<string, BitmapSource> FromYtd(YtdFile? ytd)
    {
        var res = new Dictionary<string, BitmapSource>();
        if (ytd == null) return res;
        foreach (var ti in TextureService.Load(ytd))
            if (ti.Image != null && !string.IsNullOrEmpty(ti.Name)) res[ti.Name.ToLowerInvariant()] = ti.Image;
        return res;
    }
}
