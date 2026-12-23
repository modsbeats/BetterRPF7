using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace BetterRPF7.Core.Fxc;

/// <summary>
/// Unpacks a shader file into a folder (every compiled shader as its own file plus manifest.xml and tail.bin) and packs such a folder
/// back. Unpacking and packing again without changes gives back the original file byte for byte.
/// File types: PC .cso (DXBC), Xbox 360 .xvs / .xps (Xenos microcode), PS3 .vpo / .fpo (RSX vertex / fragment programs).
/// </summary>
public static class FxcPackager
{
    public const string ManifestName = "manifest.xml";

    private static string Ext(FxcPlatform p, int group) => p switch
    {
        FxcPlatform.PC => ".cso",
        FxcPlatform.Xbox360 => group == 0 ? ".xvs" : ".xps",
        _ => group == 0 ? ".vpo" : ".fpo"
    };

    private static string Safe(string name)
    {
        var sb = new StringBuilder();
        foreach (char ch in name) sb.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' ? ch : '_');
        return sb.Length == 0 ? "unnamed" : sb.ToString();
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b);
    private static byte[] FromHex(string? s) => string.IsNullOrWhiteSpace(s) ? Array.Empty<byte>() : Convert.FromHexString(s.Trim());

    /// <returns>The manifest path and the number of shader files written.</returns>
    public static (string Manifest, int Files) Unpack(byte[] fxcBytes, string folder, string originalName)
    {
        var fx = FxcContainer.Parse(fxcBytes);
        Directory.CreateDirectory(folder);
        var root = new XElement("FxcPack",
            new XAttribute("Name", originalName), new XAttribute("Platform", fx.Platform.ToString()), new XAttribute("VertexType", fx.VertexType),
            new XComment(" Replace the shader files and run Pack. Names, order and the variable lists must stay as they are: the techniques in tail.bin refer to the shaders by position. "));
        var presets = new XElement("Presets");
        foreach (var p in fx.Presets) presets.Add(new XElement("Item", new XAttribute("Name", p.Name), new XAttribute("Unused", p.Unused), new XAttribute("Value", p.Value)));
        root.Add(presets);
        int files = 0;
        var groups = new XElement("Groups");
        foreach (var g in fx.Groups)
        {
            string sub = g.TypeName; Directory.CreateDirectory(Path.Combine(folder, sub));
            var ge = new XElement("Group", new XAttribute("Index", g.Index), new XAttribute("Type", g.TypeName), new XAttribute("Name", g.Name),
                new XAttribute("OffsetBy1", g.OffsetBy1), new XAttribute("Extra", Hex(g.Extra)));
            int n = 0;
            foreach (var s in g.Shaders)
            {
                string rel = $"{sub}/{++n:000}_{Safe(s.Name)}{Ext(fx.Platform, g.Index)}";
                File.WriteAllBytes(Path.Combine(folder, rel), s.Code); files++;
                var se = new XElement("Shader", new XAttribute("Name", s.Name), new XAttribute("File", rel));
                if (s.OffsetBy1) se.Add(new XAttribute("OffsetBy1", true));
                if (fx.Platform == FxcPlatform.PC)
                {
                    se.Add(new XAttribute("VersionMajor", s.VersionMajor), new XAttribute("VersionMinor", s.VersionMinor));
                    if (g.Index == 4) se.Add(new XAttribute("GsExtra", s.GsExtra));
                }
                var vars = new XElement("Variables"); foreach (var v in s.Variables) vars.Add(new XElement("Item", v)); se.Add(vars);
                if (fx.Platform == FxcPlatform.PC)
                {
                    var bufs = new XElement("Buffers"); foreach (var (bn, slot) in s.Buffers) bufs.Add(new XElement("Item", new XAttribute("Name", bn), new XAttribute("Slot", slot))); se.Add(bufs);
                }
                if (s.Trailer.Length > 0) se.Add(new XElement("Trailer", Hex(s.Trailer)));
                ge.Add(se);
            }
            groups.Add(ge);
        }
        root.Add(groups);
        File.WriteAllBytes(Path.Combine(folder, "tail.bin"), fx.Tail);
        root.Add(new XElement("Tail", new XAttribute("File", "tail.bin")));
        string manifest = Path.Combine(folder, ManifestName);
        new XDocument(new XDeclaration("1.0", "utf-8", null), root).Save(manifest);
        return (manifest, files);
    }

    /// <summary>Builds the shader file from an unpacked folder. <paramref name="originalName"/> receives the file name stored in the manifest.</summary>
    public static byte[] Pack(string manifestPath, out string originalName)
    {
        var doc = XDocument.Load(manifestPath); var root = doc.Root ?? throw new InvalidDataException("Empty manifest.");
        string dir = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        originalName = (string?)root.Attribute("Name") ?? "shader.fxc";
        var fx = new FxcContainer
        {
            Platform = Enum.Parse<FxcPlatform>((string?)root.Attribute("Platform") ?? "PC"),
            VertexType = uint.Parse((string?)root.Attribute("VertexType") ?? "0", CultureInfo.InvariantCulture)
        };
        foreach (var p in root.Element("Presets")?.Elements("Item") ?? Enumerable.Empty<XElement>())
            fx.Presets.Add(new FxcPreset { Name = (string?)p.Attribute("Name") ?? "", Unused = byte.Parse((string?)p.Attribute("Unused") ?? "0"), Value = uint.Parse((string?)p.Attribute("Value") ?? "0") });
        foreach (var ge in root.Element("Groups")?.Elements("Group") ?? Enumerable.Empty<XElement>())
        {
            var g = new FxcGroup
            {
                Index = int.Parse((string?)ge.Attribute("Index") ?? "0"), Name = (string?)ge.Attribute("Name") ?? "NULL",
                OffsetBy1 = (bool?)ge.Attribute("OffsetBy1") ?? false, Extra = FromHex((string?)ge.Attribute("Extra"))
            };
            foreach (var se in ge.Elements("Shader"))
            {
                string file = (string?)se.Attribute("File") ?? throw new InvalidDataException("A shader has no File.");
                string path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path)) throw new FileNotFoundException($"Shader file not found: {file}", path);
                var s = new FxcShaderEntry
                {
                    Name = (string?)se.Attribute("Name") ?? "", OffsetBy1 = (bool?)se.Attribute("OffsetBy1") ?? false,
                    Code = File.ReadAllBytes(path),
                    VersionMajor = byte.Parse((string?)se.Attribute("VersionMajor") ?? "0"), VersionMinor = byte.Parse((string?)se.Attribute("VersionMinor") ?? "0"),
                    GsExtra = byte.Parse((string?)se.Attribute("GsExtra") ?? "0"), Trailer = FromHex((string?)se.Element("Trailer"))
                };
                s.Variables.AddRange(se.Element("Variables")?.Elements("Item").Select(e => e.Value) ?? Enumerable.Empty<string>());
                foreach (var b in se.Element("Buffers")?.Elements("Item") ?? Enumerable.Empty<XElement>()) s.Buffers.Add(((string?)b.Attribute("Name") ?? "", ushort.Parse((string?)b.Attribute("Slot") ?? "0")));
                if (fx.Platform == FxcPlatform.PC && s.Code.Length > 0 && !(s.Code.Length >= 4 && s.Code[0] == 'D' && s.Code[1] == 'X' && s.Code[2] == 'B' && s.Code[3] == 'C'))
                    throw new InvalidDataException($"{file}: a PC shader must be DXBC bytecode (compiled .cso).");
                g.Shaders.Add(s);
            }
            fx.Groups.Add(g);
        }
        string tail = (string?)root.Element("Tail")?.Attribute("File") ?? "tail.bin";
        fx.Tail = File.Exists(Path.Combine(dir, tail)) ? File.ReadAllBytes(Path.Combine(dir, tail)) : throw new FileNotFoundException("tail.bin not found.");
        return fx.Write();
    }
}
