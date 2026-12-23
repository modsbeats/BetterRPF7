using System.Text;
using BetterRPF7.Core.Model;
using System.IO;
using CodeWalker.GameFiles;

namespace BetterRPF7.Services;

public enum CutAssetKind { Model, Animation, Audio, Camera, Other }

/// <summary>One thing a cutscene uses. <see cref="Node"/> is the file found in the opened archive (null = not in this archive).</summary>
public sealed record CutAsset(CutAssetKind Kind, string Name, RpfNode? Node, string Detail)
{
    public override string ToString() =>
        $"{Kind,-9} {Name,-36} {(Node != null ? Node.FullPath : "— not found in this archive —")}{(Detail.Length > 0 ? "   (" + Detail + ")" : "")}";
}

public sealed record CutsceneInfo(string Summary, string Details, List<CutAsset> Assets, bool Parsed);

/// <summary>
/// Reads a .cut cutscene file (PSO, parsed with CodeWalker) and finds the models, animation dictionaries and audio it refers to
/// in the opened archive. Console .cut files (big-endian PSO) cannot be read by CodeWalker's PSO reader: for those the readable names
/// inside the file are scanned and matched against the archive instead, and the files named after the scene are listed.
/// </summary>
public static class CutsceneService
{
    private static readonly string[] ModelExts = { ".ydr", ".ydd", ".yft", ".xdr", ".xdd", ".xft", ".cdr", ".cdd", ".cft" };
    private static readonly string[] AnimExts = { ".ycd", ".xcd", ".ccd" };
    private static readonly string[] AudioExts = { ".awc" };

    public static CutsceneInfo Analyze(RpfNode cutNode, byte[] data, RpfNode searchRoot)
    {
        string scene = Path.GetFileNameWithoutExtension(cutNode.Name).ToLowerInvariant();
        var files = searchRoot.Descendants().Where(n => !n.IsDirectoryLike).ToList();
        var assets = new List<CutAsset>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(CutAssetKind kind, string name, RpfNode? node, string detail = "")
        {
            string key = kind + "|" + (node?.FullPath ?? name);
            if (seen.Add(key)) assets.Add(new CutAsset(kind, name, node, detail));
        }
        IEnumerable<RpfNode> Find(string key, string[] exts, bool prefix = false)
        {
            key = key.ToLowerInvariant();
            if (key.Length == 0) return Enumerable.Empty<RpfNode>();
            return files.Where(f => Array.IndexOf(exts, f.Extension) >= 0 &&
                (Path.GetFileNameWithoutExtension(f.Name).Equals(key, StringComparison.OrdinalIgnoreCase)
                 || (prefix && Path.GetFileNameWithoutExtension(f.Name).StartsWith(key, StringComparison.OrdinalIgnoreCase))
                 || f.FullPath.Contains("\\" + key + "\\", StringComparison.OrdinalIgnoreCase)));
        }

        CutsceneFile2? cs = null; string? error = null;
        try
        {
            var cut = RpfFile.GetFile<CutFile>(new RpfBinaryFileEntry { Name = cutNode.Name, NameLower = cutNode.Name.ToLowerInvariant() }, data);
            cs = cut?.CutsceneFile2;
            if (cs == null) error = "not a PSO file CodeWalker can read (console cutscene files are big-endian)";
        }
        catch (Exception ex) { error = ex.Message; }

        var details = new StringBuilder();
        string summary;

        if (cs != null)
        {
            var objs = cs.pCutsceneObjects?.OfType<CutObject>().ToList() ?? new List<CutObject>();
            var events = cs.pCutsceneEventList?.OfType<CutEvent>().OrderBy(e => e.fTime).ToList() ?? new List<CutEvent>();
            summary = $"{cutNode.Name}: {cs.fTotalDuration:F2} s, {objs.Count} object(s), {events.Count} event(s), {cs.cameraCutList?.Length ?? 0} camera cut(s).";

            details.AppendLine(summary);
            details.AppendLine($"Face dir: {cs.cFaceDir}   Offset: {cs.vOffset}   Rotation: {cs.fRotation:F2}   Range: {cs.iRangeStart}..{cs.iRangeEnd}");
            if (cs.cameraCutList is { Length: > 0 })
                details.AppendLine("Camera cuts (s): " + string.Join(", ", cs.cameraCutList.Select(t => t.ToString("F2"))));
            details.AppendLine();
            details.AppendLine("OBJECTS");
            foreach (var o in objs)
            {
                string type = o.GetType().Name.Replace("Cut", "").Replace("Object", "");
                string name = (o as CutNamedObject)?.cName.ToString() ?? "";
                string? streaming = StreamingName(o);
                details.AppendLine($"  #{o.iObjectId,-4} {type,-18} {name}{(streaming != null && streaming != name ? "   model: " + streaming : "")}");

                switch (o)
                {
                    case CutPedModelObject or CutPropModelObject or CutVehicleModelObject or CutWeaponModelObject:
                    {
                        string key = streaming ?? name;
                        var hits = Find(key, ModelExts).ToList();
                        if (hits.Count == 0) Add(CutAssetKind.Model, key, null, type);
                        foreach (var h in hits) Add(CutAssetKind.Model, key, h, type);
                        break;
                    }
                    case CutAudioObject a:
                    {
                        var hits = Find(name, AudioExts, true).ToList();
                        if (hits.Count == 0) Add(CutAssetKind.Audio, name, null, $"offset {a.fOffset:F2}s");
                        foreach (var h in hits) Add(CutAssetKind.Audio, name, h, $"offset {a.fOffset:F2}s");
                        break;
                    }
                    case CutCameraObject:
                        Add(CutAssetKind.Camera, name, null, "camera");
                        break;
                }
            }
            details.AppendLine();
            details.AppendLine("EVENTS (first 600)");
            foreach (var e in events.Take(600))
            {
                string on = (e as CutObjectIdEvent)?.Object is CutNamedObject no ? no.cName.ToString() : (e as CutObjectIdEvent) != null ? "object " + ((CutObjectIdEvent)e).iObjectId : "";
                details.AppendLine($"  {e.fTime,8:F3}s  {e.iEventId,-34} {on}");
            }
        }
        else
        {
            // console / unreadable: harvest the names stored in the file
            var strings = ReadableStrings(data);
            summary = $"{cutNode.Name}: structure not readable ({error}). Showing the {strings.Count} name(s) found inside the file and the files named after the scene.";
            details.AppendLine(summary);
            details.AppendLine();
            details.AppendLine("NAMES FOUND INSIDE THE FILE");
            foreach (var s in strings) details.AppendLine("  " + s);
            foreach (var s in strings)
            {
                foreach (var h in Find(s, ModelExts)) Add(CutAssetKind.Model, s, h);
                foreach (var h in Find(s, AnimExts)) Add(CutAssetKind.Animation, s, h);
                foreach (var h in Find(s, AudioExts)) Add(CutAssetKind.Audio, s, h);
            }
        }

        // everything named after the scene (animation dictionaries, audio, textures, ...)
        foreach (var h in Find(scene, AnimExts, true)) Add(CutAssetKind.Animation, Path.GetFileNameWithoutExtension(h.Name), h, "scene animations");
        foreach (var h in Find(scene, AudioExts, true)) Add(CutAssetKind.Audio, Path.GetFileNameWithoutExtension(h.Name), h, "scene audio");
        foreach (var h in Find(scene, ModelExts, true)) Add(CutAssetKind.Model, Path.GetFileNameWithoutExtension(h.Name), h, "scene model");

        return new CutsceneInfo(summary, details.ToString(), assets, cs != null);
    }

    private static string? StreamingName(CutObject o) => o switch
    {
        CutPedModelObject p => p.StreamingName.ToString(),
        CutPropModelObject p => p.StreamingName.ToString(),
        CutVehicleModelObject v => v.StreamingName.ToString(),
        CutWeaponModelObject w => w.StreamingName.ToString(),
        _ => null
    };

    /// <summary>Identifier-like ASCII strings (4..48 chars) found in a binary file, unique, in file order.</summary>
    public static List<string> ReadableStrings(byte[] d, int max = 500)
    {
        var res = new List<string>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        void Flush()
        {
            if (sb.Length >= 4 && sb.Length <= 48)
            {
                string s = sb.ToString();
                if (s.Any(char.IsLetter) && seen.Add(s)) res.Add(s);
            }
            sb.Clear();
        }
        foreach (byte b in d)
        {
            if (b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9' or (byte)'_' or (byte)'-' or (byte)'.') sb.Append((char)b);
            else Flush();
            if (res.Count >= max) break;
        }
        Flush();
        return res;
    }
}
