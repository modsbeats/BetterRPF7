using System.Buffers.Binary;
using System.Text;

namespace BetterRPF7.Core.Fxc;

public enum FxcPlatform { PC, Xbox360, PS3 }

/// <summary>One preset parameter at the top of the file (name, a byte that is always 0, value).</summary>
public sealed class FxcPreset { public string Name = ""; public byte Unused; public uint Value; }

/// <summary>One compiled shader of a group (vertex / pixel / ...), with everything the container stores around its code.</summary>
public sealed class FxcShaderEntry
{
    public string Name = "";
    /// <summary>PC only: some entries have an empty name followed by the real one (a 0 byte first).</summary>
    public bool OffsetBy1;
    public List<string> Variables = new();
    /// <summary>PC only: constant buffers used by the shader (name, slot).</summary>
    public List<(string Name, ushort Slot)> Buffers = new();
    /// <summary>PC geometry shaders only: one extra byte.</summary>
    public byte GsExtra;
    public byte[] Code = Array.Empty<byte>();
    /// <summary>PC: shader model version bytes after the code of vertex / pixel / geometry shaders.</summary>
    public byte VersionMajor, VersionMinor;
    /// <summary>PS3: parameter tables stored after the code (instruction count, default constants, texture sizes).</summary>
    public byte[] Trailer = Array.Empty<byte>();
}

public sealed class FxcGroup
{
    public int Index;                       // 0 vertex, 1 pixel, 2 compute, 3 domain, 4 geometry, 5 hull (consoles only have 0 and 1)
    public bool OffsetBy1;                  // a 0 byte before the shader count (seen on hull groups)
    public string Name = "NULL";
    public byte[] Extra = Array.Empty<byte>();     // bytes after the name (6 on PC, 5 on consoles), kept as they are
    public List<FxcShaderEntry> Shaders = new();
    public string TypeName => Index switch { 0 => "VertexShader", 1 => "PixelShader", 2 => "ComputeShader", 3 => "DomainShader", 4 => "GeometryShader", 5 => "HullShader", _ => "Group" + Index };
}

/// <summary>
/// The container of GTA V shader files: .fxc (PC / Xbox 360) and .cgx (PS3), all starting with "rgxe". The shader groups are parsed;
/// everything after them (constant buffers, variables, techniques) is kept byte for byte, so a file that is read and written again
/// comes out identical. Layout verified against real PC, Xbox 360 and PS3 files.
/// </summary>
public sealed class FxcContainer
{
    public FxcPlatform Platform;
    public uint VertexType;
    public List<FxcPreset> Presets = new();
    public List<FxcGroup> Groups = new();
    public byte[] Tail = Array.Empty<byte>();

    public int ShaderCount => Groups.Sum(g => g.Shaders.Count);

    // ------------------------------------------------------------------ reading
    private sealed class Rd
    {
        public readonly byte[] D; public int P;
        public Rd(byte[] d) { D = d; }
        public byte U8() { if (P >= D.Length) throw new InvalidDataException("Unexpected end of file."); return D[P++]; }
        public ushort U16() { var v = BinaryPrimitives.ReadUInt16LittleEndian(Need(2)); P += 2; return v; }
        public uint U32() { var v = BinaryPrimitives.ReadUInt32LittleEndian(Need(4)); P += 4; return v; }
        public uint U32BE() { var v = BinaryPrimitives.ReadUInt32BigEndian(Need(4)); P += 4; return v; }
        public byte[] Raw(int n) { if (n < 0 || P + n > D.Length) throw new InvalidDataException("Unexpected end of file."); var r = D.AsSpan(P, n).ToArray(); P += n; return r; }
        private ReadOnlySpan<byte> Need(int n) { if (P + n > D.Length) throw new InvalidDataException("Unexpected end of file."); return D.AsSpan(P, n); }
        public string Str() { int n = U8(); if (n == 0) return ""; var b = Raw(n); return n > 1 ? Encoding.Latin1.GetString(b, 0, n - 1) : ""; }
        public List<string> StrArr() { int c = U8(); var l = new List<string>(c); for (int i = 0; i < c; i++) l.Add(Str()); return l; }
    }

    public static FxcContainer Parse(byte[] data, FxcPlatform? forced = null)
    {
        if (data.Length < 16 || data[0] != 'r' || data[1] != 'g' || data[2] != 'x' || data[3] != 'e') throw new InvalidDataException("Not a GTA V shader file (missing 'rgxe').");
        if (forced != null) return ParseAs(data, forced.Value);
        Exception? last = null;
        foreach (var p in new[] { FxcPlatform.PC, FxcPlatform.Xbox360, FxcPlatform.PS3 })
        {
            try { var c = ParseAs(data, p); if (c.Write().AsSpan().SequenceEqual(data)) return c; last = new InvalidDataException($"{p}: the file does not rewrite identically."); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException) { last = ex; }
        }
        throw new InvalidDataException("Unsupported shader file layout: " + last?.Message);
    }

    private static FxcContainer ParseAs(byte[] data, FxcPlatform plat)
    {
        var r = new Rd(data); r.P = 4;
        var c = new FxcContainer { Platform = plat, VertexType = r.U32() };
        int pp = r.U8();
        for (int i = 0; i < pp; i++) c.Presets.Add(new FxcPreset { Name = r.Str(), Unused = r.U8(), Value = r.U32() });
        int groups = plat == FxcPlatform.PC ? 6 : 2;
        for (int g = 0; g < groups; g++)
        {
            var grp = new FxcGroup { Index = g };
            int sc = r.U8();
            if (sc == 0) { sc = r.U8(); grp.OffsetBy1 = true; }
            grp.Name = r.Str();
            grp.Extra = r.Raw(plat == FxcPlatform.PC ? 6 : 5);
            for (int i = 1; i < sc; i++) grp.Shaders.Add(plat == FxcPlatform.PC ? ReadPc(r, g) : ReadConsole(r, g, plat));
            c.Groups.Add(grp);
        }
        c.Tail = r.Raw(data.Length - r.P);
        return c;
    }

    private static FxcShaderEntry ReadPc(Rd r, int g)
    {
        var s = new FxcShaderEntry { Name = r.Str() };
        if (s.Name.Length == 0) { s.Name = r.Str(); s.OffsetBy1 = true; }
        s.Variables = r.StrArr();
        int bc = r.U8();
        for (int i = 0; i < bc; i++) s.Buffers.Add((r.Str(), r.U16()));
        if (g == 4) s.GsExtra = r.U8();
        int len = (int)r.U32();
        if (len > 0)
        {
            s.Code = r.Raw(len);
            if (len < 4 || s.Code[0] != 'D' || s.Code[1] != 'X' || s.Code[2] != 'B' || s.Code[3] != 'C') throw new InvalidDataException("PC shader without DXBC header.");
            if (g is 0 or 1 or 4) { s.VersionMajor = r.U8(); s.VersionMinor = r.U8(); }
        }
        return s;
    }

    private static FxcShaderEntry ReadConsole(Rd r, int g, FxcPlatform plat)
    {
        var s = new FxcShaderEntry { Name = r.Str(), Variables = r.StrArr() };
        int len = (int)r.U32();
        s.Code = r.Raw(len);
        if (plat == FxcPlatform.PS3)
        {
            int start = r.P;
            if (g == 0)
            {
                uint count = r.U32BE();
                if ((long)count * 16 != len) throw new InvalidDataException($"{s.Name}: instruction count {count} does not match the code size {len}.");
                r.Raw(4); int k = r.U8(); r.Raw(2 * k + 16 * k);
            }
            else
            {
                r.Raw(24); int total = r.U16(), units = 0;
                while (units < total) { r.U8(); int cnt = r.U8(); r.Raw(2 * cnt); units += 1 + cnt; }
                if (units != total) throw new InvalidDataException($"{s.Name}: parameter table does not add up.");
            }
            s.Trailer = r.D.AsSpan(start, r.P - start).ToArray();
        }
        else if (len < 4 || s.Code[0] != 0x10 || s.Code[1] != 0x2A) throw new InvalidDataException("Xbox 360 shader without the expected header.");
        return s;
    }

    // ------------------------------------------------------------------ writing
    private static void Str(BinaryWriter w, string s)
    {
        if (string.IsNullOrEmpty(s)) { w.Write((byte)0); return; }
        var b = Encoding.Latin1.GetBytes(s.Length > 254 ? s[..254] : s);
        w.Write((byte)(b.Length + 1)); w.Write(b); w.Write((byte)0);
    }

    public byte[] Write()
    {
        using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
        w.Write("rgxe"u8.ToArray()); w.Write(VertexType); w.Write((byte)Presets.Count);
        foreach (var p in Presets) { Str(w, p.Name); w.Write(p.Unused); w.Write(p.Value); }
        foreach (var g in Groups)
        {
            if (g.OffsetBy1) w.Write((byte)0);
            w.Write((byte)(g.Shaders.Count + 1));
            Str(w, g.Name); w.Write(g.Extra);
            foreach (var s in g.Shaders) { if (Platform == FxcPlatform.PC) WritePc(w, s, g.Index); else WriteConsole(w, s, g.Index); }
        }
        w.Write(Tail);
        return ms.ToArray();
    }

    private static void WritePc(BinaryWriter w, FxcShaderEntry s, int g)
    {
        if (s.OffsetBy1) w.Write((byte)0);
        Str(w, s.Name);
        w.Write((byte)s.Variables.Count); foreach (var v in s.Variables) Str(w, v);
        w.Write((byte)s.Buffers.Count); foreach (var (n, slot) in s.Buffers) { Str(w, n); w.Write(slot); }
        if (g == 4) w.Write(s.GsExtra);
        w.Write((uint)s.Code.Length);
        if (s.Code.Length > 0) { w.Write(s.Code); if (g is 0 or 1 or 4) { w.Write(s.VersionMajor); w.Write(s.VersionMinor); } }
    }

    private void WriteConsole(BinaryWriter w, FxcShaderEntry s, int g)
    {
        Str(w, s.Name);
        w.Write((byte)s.Variables.Count); foreach (var v in s.Variables) Str(w, v);
        w.Write((uint)s.Code.Length); w.Write(s.Code);
        if (Platform == FxcPlatform.PS3)
        {
            var t = s.Trailer;
            if (g == 0 && t.Length >= 4)
            {
                if (s.Code.Length % 16 != 0) throw new InvalidDataException($"{s.Name}: PS3 vertex programs are made of 16-byte instructions (code size {s.Code.Length}).");
                t = (byte[])t.Clone(); BinaryPrimitives.WriteUInt32BigEndian(t, (uint)(s.Code.Length / 16));    // instruction count follows the code size
            }
            w.Write(t);
        }
    }
}
