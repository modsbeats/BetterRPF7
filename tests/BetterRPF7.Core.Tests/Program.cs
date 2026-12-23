using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using BetterRPF7.Core;
using BetterRPF7.Core.Compression;
using BetterRPF7.Core.Tools;
using BetterRPF7.Core.Imaging;
using BetterRPF7.Core.Audio;
using BetterRPF7.Core.Console;
using BetterRPF7.Core.Crypto;
using BetterRPF7.Core.Model;

int failures = 0;
void Check(bool cond, string what) { Console.WriteLine((cond ? "PASS " : "FAIL ") + what); if (!cond) failures++; }

// ------------------------------------------------------------------ synthetic RPF builder
static byte[] Deflate(byte[] d)
{
    using var ms = new MemoryStream();
    using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, true)) ds.Write(d);
    return ms.ToArray();
}

static int Align512(int v) => (v + 511) / 512 * 512;
static byte[] MaskPlatformBit(byte[] rpf) { var c = (byte[])rpf.Clone(); if (c.Length > 8) c[8] &= 0x7F; return c; }


static byte[] Build(Spec[] specs, bool xbox, byte[]? key)
{
    // names table
    var names = new MemoryStream(); var nameOff = new int[specs.Length];
    for (int i = 0; i < specs.Length; i++) { nameOff[i] = (int)names.Position; var b = Encoding.ASCII.GetBytes(specs[i].Name); names.Write(b); names.WriteByte(0); }
    int tableLen = specs.Length * 16 + (int)names.Length;
    int dataStart = Align512(16 + tableLen);
    // place data
    var offs = new int[specs.Length]; int cur = dataStart; var blobs = new List<(int off, byte[] d)>();
    for (int i = 0; i < specs.Length; i++)
    {
        if (specs[i].Data == null) continue;
        byte[] blob = specs[i].Data!;
        if (specs[i].Kind == 3) blob = new byte[16].Concat(blob).ToArray();   // 0x10 junk header
        offs[i] = cur / 512; blobs.Add((cur, blob)); cur = Align512(cur + blob.Length);
    }
    var table = new byte[specs.Length * 16];
    // children are contiguous index ranges
    for (int i = 0; i < specs.Length; i++)
    {
        var s = specs[i]; var e = table.AsSpan(i * 16, 16);
        uint off23, size, f5, f6; bool res = s.Kind == 3;
        switch (s.Kind)
        {
            case 0: off23 = 0x7FFFFF; size = 0; f5 = (uint)s.Children[0]; f6 = (uint)s.Children.Length; break;
            case 1: off23 = (uint)offs[i]; size = 0; f5 = (uint)s.Data!.Length; f6 = 0; break;
            case 2: off23 = (uint)offs[i]; size = (uint)s.Data!.Length; f5 = (uint)s.UncompressedSize; f6 = s.Enc ? 1u : 0u; break;
            default: off23 = (uint)offs[i]; size = (uint)s.Data!.Length + 16; f5 = s.Sys; f6 = s.Gfx; break;
        }
        uint w0 = off23 | (res ? 1u << 23 : 0);
        e[0] = (byte)(w0 >> 16); e[1] = (byte)(w0 >> 8); e[2] = (byte)w0;
        e[3] = (byte)(size >> 16); e[4] = (byte)(size >> 8); e[5] = (byte)size;
        e[6] = (byte)(nameOff[i] >> 8); e[7] = (byte)nameOff[i];
        BinaryPrimitives.WriteUInt32BigEndian(e[8..], f5);
        BinaryPrimitives.WriteUInt32BigEndian(e[12..], f6);
    }
    var blockTable = table.Concat(names.ToArray()).ToArray();
    if (key != null) RageAes.EncryptInPlace(blockTable, 0, blockTable.Length, key);

    var file = new byte[cur];
    Encoding.ASCII.GetBytes("RPF7").CopyTo(file, 0);
    BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(4), (uint)specs.Length);
    BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(8), (uint)names.Length | (xbox ? 1u << 31 : 0));
    BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(12), key == null ? 0x4E45504Fu : 0x0FFFFFF9u);
    blockTable.CopyTo(file, 16);
    foreach (var (off, d) in blobs) d.CopyTo(file, off);
    return file;
}

// ------------------------------------------------------------------ test data
var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("hello rpf ", 200)));
var raw = new byte[700]; new Random(1).NextBytes(raw);
var res = new byte[4096]; for (int i = 0; i < res.Length; i++) res[i] = (byte)(i * 7);
var inner = Build(new[]
{
    new Spec("inner_root", 0, new[] { 1 }),
    new Spec("inner.txt", 1, Array.Empty<int>(), Encoding.ASCII.GetBytes("nested ok")),
}, false, null);

Spec[] MakeSpecs() => new[]
{
    new Spec("root", 0, new[] { 1, 2, 3, 4 }),
    new Spec("common", 0, new[] { 5 }),
    new Spec("b.bin", 1, Array.Empty<int>(), raw),
    new Spec("x.cdr", 3, Array.Empty<int>(), Deflate(res), Sys: 1u << 17, Gfx: 0),
    new Spec("sub.rpf", 1, Array.Empty<int>(), inner),
    new Spec("a.txt", 2, Array.Empty<int>(), Deflate(text), UncompressedSize: text.Length),
};

foreach (var enc in new[] { false, true })
{
    Console.WriteLine($"--- PS3 archive, encrypted table = {enc}");
    byte[]? key = null;
    if (enc) { key = new byte[32]; new Random(42).NextBytes(key); KeyStore.Set(GamePlatform.PS3, key); }
    var path = Path.Combine(Path.GetTempPath(), $"test_{enc}.rpf");
    File.WriteAllBytes(path, Build(MakeSpecs(), false, key));

    var sn = RpfSniffer.Sniff(path);
    Check(sn.Format == RpfFormat.ConsoleRpf7 && sn.Platform == GamePlatform.PS3, $"sniffer detects PS3 console RPF ({sn.Detail})");

    using var rpf = new ConsoleRpfArchive(path);
    Check(rpf.Platform == GamePlatform.PS3, "platform bit -> PS3");
    var all = rpf.Root.Descendants().ToList();
    Check(all.Count == 6, $"tree has 6 nodes (got {all.Count})");

    var a = all.First(n => n.Name == "a.txt");
    Check(a.FullPath.EndsWith("common\\a.txt"), $"path {a.FullPath}");
    Check(rpf.Extract(a).SequenceEqual(text), "compressed file round-trips");
    Check(rpf.Extract(all.First(n => n.Name == "b.bin")).SequenceEqual(raw), "stored file round-trips");

    var x = all.First(n => n.Name == "x.cdr");
    Check(x.Kind == RpfNodeKind.Resource && x.Size == 4096, $"resource size from flags = {x.Size}");
    Check(rpf.Extract(x).SequenceEqual(res), "resource payload inflates");
    var rawRes = rpf.ExtractRaw(x);
    Check(BinaryPrimitives.ReadUInt32BigEndian(rawRes) == 0x37435352, "ExtractRaw writes the console RSC7 magic (37 43 53 52)");

    var sub = all.First(n => n.Name == "sub.rpf");
    Check(sub.Kind == RpfNodeKind.Rpf && sub.Children.Count == 1, "nested RPF parsed into tree");
    var innerFile = sub.Children[0];
    Check(Encoding.ASCII.GetString(innerFile.Archive!.Extract(innerFile)) == "nested ok", "nested file extracts via child archive");
}

Console.WriteLine("--- writer: edit + rebuild (PS3, encrypted table)");
{
    var key = new byte[32]; new Random(7).NextBytes(key); KeyStore.Set(GamePlatform.PS3, key);
    var src = Path.Combine(Path.GetTempPath(), "w_src.rpf");
    File.WriteAllBytes(src, Build(MakeSpecs(), false, key));
    using var a = new ConsoleRpfArchive(src);
    var all = a.Root.Descendants().ToList();

    // unchanged rebuild must preserve every file
    var same = Path.Combine(Path.GetTempPath(), "w_same.rpf");
    a.SaveAs(same);
    using (var b = new ConsoleRpfArchive(same))
    {
        var bn = b.Root.Descendants().ToList();
        Check(bn.Count == all.Count, "unchanged rebuild keeps node count");
        Check(b.Extract(bn.First(n => n.Name == "a.txt")).SequenceEqual(text), "unchanged compressed file survives rebuild");
        Check(b.Extract(bn.First(n => n.Name == "x.cdr")).SequenceEqual(res), "unchanged resource survives rebuild");
        var bsub = bn.First(n => n.Name == "sub.rpf");
        Check(bsub.Children.Count == 1 && Encoding.ASCII.GetString(bsub.Children[0].Archive!.Extract(bsub.Children[0])) == "nested ok", "nested RPF survives rebuild");
    }

    // edits
    var newText = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("replaced ", 500)));
    a.ReplaceFile(all.First(n => n.Name == "a.txt"), newText);
    var common = all.First(n => n.Name == "common");
    a.AddFile(common, "added.bin", raw);
    a.AddFolder(a.Root, "newdir");
    a.Delete(all.First(n => n.Name == "b.bin"));
    var sub2 = all.First(n => n.Name == "sub.rpf");
    a.AddFile(sub2, "second.txt", Encoding.ASCII.GetBytes("added inside nested"));
    var newRes = res.Select(x => (byte)(x ^ 0x5A)).ToArray();
    var container = new byte[16].Concat(Deflate(newRes)).ToArray();
    Encoding.ASCII.GetBytes("RSC7").CopyTo(container, 0);
    BinaryPrimitives.WriteUInt32BigEndian(container.AsSpan(4), 0);
    BinaryPrimitives.WriteUInt32BigEndian(container.AsSpan(8), 1u << 17);
    BinaryPrimitives.WriteUInt32BigEndian(container.AsSpan(12), 0);
    a.ReplaceFile(all.First(n => n.Name == "x.cdr"), container);

    var edited = Path.Combine(Path.GetTempPath(), "w_edit.rpf");
    a.SaveAs(edited);
    using var c = new ConsoleRpfArchive(edited);
    var cn = c.Root.Descendants().ToList();
    Check(cn.Any(n => n.Name == "newdir" && n.Kind == RpfNodeKind.Directory), "new folder written");
    Check(!cn.Any(n => n.Name == "b.bin"), "deleted file is gone");
    Check(c.Extract(cn.First(n => n.Name == "a.txt")).SequenceEqual(newText), "replaced file has new content (deflated on PS3)");
    Check(c.Extract(cn.First(n => n.Name == "added.bin")).SequenceEqual(raw), "added file extracts");
    Check(c.Extract(cn.First(n => n.Name == "x.cdr")).SequenceEqual(newRes), "replaced resource inflates to new payload");
    var csub = cn.First(n => n.Name == "sub.rpf");
    Check(csub.Children.Count == 2 && Encoding.ASCII.GetString(csub.Children.First(x => x.Name == "second.txt").Archive!.Extract(csub.Children.First(x => x.Name == "second.txt"))) == "added inside nested", "file added inside nested RPF");
    Check(a.IsModified, "IsModified flag set");
}

Console.WriteLine("--- writer: Xbox 360 files use the LZX encoder when present");
{
    var key = new byte[32]; new Random(9).NextBytes(key); KeyStore.Set(GamePlatform.Xbox360, key);
    var xs = new[] { new Spec("root", 0, new[] { 1 }), new Spec("seed.bin", 1, Array.Empty<int>(), new byte[] { 1, 2, 3 }) };
    var xp = Path.Combine(Path.GetTempPath(), "x_src.rpf");
    // build as a "PS3-flagged" synthetic then flip: simpler to write the table with the Xbox flag via the writer itself
    File.WriteAllBytes(xp, Build(xs, true, null));
    using var xa = new ConsoleRpfArchive(xp);
    XboxCompressor.Override = d => d.Take(10).ToArray();                 // fake encoder: proves the hook is used
    var big = new byte[5000]; new Random(3).NextBytes(big);
    xa.AddFile(xa.Root, "new.bin", big);
    var xo = Path.Combine(Path.GetTempPath(), "x_out.rpf");
    xa.SaveAs(xo);
    XboxCompressor.Override = null;
    using var xb = new ConsoleRpfArchive(xo);
    var nn = xb.Root.Children.First(n => n.Name == "new.bin");
    Check(xb.Platform == GamePlatform.Xbox360 && nn.IsCompressed && nn.CompressedSize == 10 && nn.Size == 5000, "Xbox file went through the encoder hook (stored 10 / real 5000)");
    xa.ReplaceFile(xa.Root.Children.First(n => n.Name == "seed.bin"), big);
    var xo2 = Path.Combine(Path.GetTempPath(), "x_out2.rpf");
    xa.SaveAs(xo2);
    using var xc = new ConsoleRpfArchive(xo2);
    Check(!xc.Root.Children.First(n => n.Name == "seed.bin").IsCompressed, "without an encoder Xbox files are stored raw and still readable");

    // files above the 16 MB stored-size field (big audio): stored raw, real size in the 32-bit field; .awc is never recompressed
    var huge = new byte[20_000_000]; new Random(5).NextBytes(huge);
    XboxCompressor.Override = d => d.Take(18_000_000).ToArray();          // an encoder whose result is still above 16 MB
    xa.AddFile(xa.Root, "huge.bin", huge);
    xa.AddFile(xa.Root, "music.awc", huge);
    var xo3 = Path.Combine(Path.GetTempPath(), "x_out3.rpf");
    xa.SaveAs(xo3);
    XboxCompressor.Override = null;
    using var xd = new ConsoleRpfArchive(xo3);
    var hb = xd.Root.Children.First(n => n.Name == "huge.bin"); var ha = xd.Root.Children.First(n => n.Name == "music.awc");
    Check(!hb.IsCompressed && hb.Size == 20_000_000 && xd.Extract(hb).SequenceEqual(huge), "a 20 MB file whose compressed size is still > 16 MB is stored raw");
    Check(!ha.IsCompressed && ha.Size == 20_000_000 && xd.Extract(ha).SequenceEqual(huge), "a 20 MB .awc is stored raw and reads back identical");
}

Console.WriteLine("--- real archives supplied by the user");
var keyDir = Path.Combine(AppContext.BaseDirectory, "samples");
foreach (var (file, plat, keyName) in new[] { ("xbox360.rpf", GamePlatform.Xbox360, "key_xbox360.dat"), ("ps3.rpf", GamePlatform.PS3, "key_ps3.dat") })
{
    var rp = Path.Combine(keyDir, file);
    if (!File.Exists(rp)) { Console.WriteLine("SKIP " + file); continue; }
    KeyStore.LoadFromFile(GamePlatform.Xbox360, Path.Combine(keyDir, "key_xbox360.dat"));
    KeyStore.LoadFromFile(GamePlatform.PS3, Path.Combine(keyDir, "key_ps3.dat"));
    var sn = RpfSniffer.Sniff(rp);
    Check(sn.Format == RpfFormat.ConsoleRpf7 && sn.Platform == plat, $"{file}: sniffed as {sn.Platform}");
    using var real = new ConsoleRpfArchive(rp);
    Check(real.Platform == plat, $"{file}: platform confirmed by key = {real.Platform}");
    Check(real.Root.Kind == RpfNodeKind.Rpf && real.EntryCount == 1, $"{file}: parsed, {real.EntryCount} entry (archive is empty)");
    var rebuilt = ConsoleRpfWriter.Build(real.Root);
    var orig = File.ReadAllBytes(rp);
    // Everything must match except the platform bit (bit 31 of the word at 8): the writer now always sets it for Xbox 360 (LibertyV requires it).
    Check(MaskPlatformBit(rebuilt).SequenceEqual(MaskPlatformBit(orig)), $"{file}: writer reproduces the real archive byte-for-byte (ignoring the platform bit)");
    Check(((rebuilt[8] >> 7) & 1) == (plat == GamePlatform.Xbox360 ? 1 : 0), $"{file}: rebuilt header carries the right platform bit (Xbox 360 = 1, PS3 = 0)");
}

Console.WriteLine("--- GTAConverter pipeline on the real console archives (needs a runnable GTAConverter; set GTAC_EXE)");
{
    var exe = Environment.GetEnvironmentVariable("GTAC_EXE");
    if (exe == null || !File.Exists(exe)) Console.WriteLine("SKIP (GTAC_EXE not set)");
    else
    {
        var conv = new ResourceConverter(new GtaConverterBridge(exe));
        KeyStore.LoadFromFile(GamePlatform.Xbox360, Path.Combine(keyDir, "key_xbox360.dat"));
        KeyStore.LoadFromFile(GamePlatform.PS3, Path.Combine(keyDir, "key_ps3.dat"));
        foreach (var f in new[] { "xbox360_1.rpf", "ps3_1.rpf" })
        {
            var p = Path.Combine(keyDir, f);
            if (!File.Exists(p)) { Console.WriteLine("SKIP " + f); continue; }
            using var ar = new ConsoleRpfArchive(p);
            foreach (var n in ar.Root.Descendants().Where(x => x.Kind == RpfNodeKind.Resource))
            {
                var pc = await conv.ConvertNodeAsync(n, GamePlatform.PcLegacy);
                bool le = pc.Bytes.Length > 16 && Encoding.ASCII.GetString(pc.Bytes, 0, 4) == "RSC7";
                Check(le && pc.FileName.Contains(".y"), $"{n.Name} -> {pc.FileName}: PC resource with little-endian RSC7 header ({pc.Bytes.Length:N0} bytes)");
                // and back to the original console, then into an archive via the writer
                if (n.Platform == GamePlatform.PS3)
                {
                    var back = await conv.ConvertAsync(pc.Bytes, pc.FileName, GamePlatform.PS3);
                    var (ver, sys, gfx, payload) = ConsoleRpfWriter.ParseContainer(back.Bytes, back.FileName);
                    Check(back.FileName == n.Name && payload.Length > 0, $"{pc.FileName} -> {back.FileName}: valid PS3 container (version {ver})");
                }
            }
        }
    }
}

Console.WriteLine("--- round trip: PS3 RPF -> PC -> PS3 -> written back into an RPF");
{
    var exe = Environment.GetEnvironmentVariable("GTAC_EXE");
    var p = Path.Combine(keyDir, "ps3_1.rpf");
    if (exe != null && File.Exists(exe) && File.Exists(p))
    {
        KeyStore.LoadFromFile(GamePlatform.PS3, Path.Combine(keyDir, "key_ps3.dat"));
        var conv = new ResourceConverter(new GtaConverterBridge(exe));
        using var ar = new ConsoleRpfArchive(p);
        foreach (var n in ar.Root.Children.Where(x => x.Kind == RpfNodeKind.Resource).ToList())
        {
            var pc = await conv.ConvertNodeAsync(n, GamePlatform.PcLegacy);
            var back = await conv.ConvertAsync(pc.Bytes, pc.FileName, GamePlatform.PS3);
            ar.ReplaceFile(n, back.Bytes);
        }
        var o = Path.Combine(Path.GetTempPath(), "ps3_roundtrip.rpf");
        ar.SaveAs(o);
        using var re = new ConsoleRpfArchive(o);
        int ok = 0, total = 0;
        foreach (var n in re.Root.Children.Where(x => x.Kind == RpfNodeKind.Resource))
        {
            total++;
            var d = re.Extract(n);
            if (d.Length == n.Size && d.Length > 0) ok++;
        }
        Check(total == 5 && ok == total, $"re-written PS3 archive: {ok}/{total} resources inflate to their declared size");
    }
}

Console.WriteLine("--- RSC7 header normalisation (console = 37 43 53 52 big endian, PC = 52 53 43 37 little endian)");
{
    var oldConsole = new byte[32]; Encoding.ASCII.GetBytes("RSC7").CopyTo(oldConsole, 0); BinaryPrimitives.WriteUInt32BigEndian(oldConsole.AsSpan(4), 164);
    var fixedC = ResourceConverter.NormalizeHeader(oldConsole, GamePlatform.Xbox360);
    Check(fixedC[0] == 0x37 && fixedC[1] == 0x43 && fixedC[2] == 0x53 && fixedC[3] == 0x52 && BinaryPrimitives.ReadUInt32BigEndian(fixedC.AsSpan(4)) == 164, "console file with ASCII RSC7 gets 37 43 53 52, fields untouched");
    var be = new byte[32]; BinaryPrimitives.WriteUInt32BigEndian(be.AsSpan(0), 0x37435352); BinaryPrimitives.WriteUInt32BigEndian(be.AsSpan(4), 165);
    var fixedP = ResourceConverter.NormalizeHeader(be, GamePlatform.PcLegacy);
    Check(Encoding.ASCII.GetString(fixedP, 0, 4) == "RSC7" && BinaryPrimitives.ReadUInt32LittleEndian(fixedP.AsSpan(4)) == 165, "PC file with big-endian header is swapped to RSC7 little endian");
    Check(ResourceConverter.NormalizeHeader(fixedC, GamePlatform.PS3) == fixedC, "correct header is left alone");
}

Console.WriteLine("--- RPF7 magic: PC = 37 46 50 52 (7FPR, LE), console = 52 50 46 37 (RPF7, BE)");
{
    var pc = new byte[16]; pc[0] = 0x37; pc[1] = 0x46; pc[2] = 0x50; pc[3] = 0x52;
    BinaryPrimitives.WriteUInt32LittleEndian(pc.AsSpan(12), 0x0FFFFFF9);
    Check(RpfSniffer.Sniff(pc).Format == RpfFormat.PcRpf7, "bytes 37 46 50 52 are detected as a PC RPF7");
    var pcOpen = (byte[])pc.Clone(); BinaryPrimitives.WriteUInt32LittleEndian(pcOpen.AsSpan(12), 0x4E45504F);
    Check(RpfSniffer.Sniff(pcOpen).Format == RpfFormat.PcRpf7, "unencrypted PC RPF7 is detected");
    var con = new byte[16]; Encoding.ASCII.GetBytes("RPF7").CopyTo(con, 0); BinaryPrimitives.WriteUInt32BigEndian(con.AsSpan(12), 0x0FFFFFF8);
    Check(RpfSniffer.Sniff(con).Format == RpfFormat.ConsoleRpf7 && RpfSniffer.Sniff(con).Platform == GamePlatform.PS3, "bytes 52 50 46 37 are detected as a console RPF7");
}

Console.WriteLine("--- DDS codec: encode (DXT1/DXT5/BGRA, mips) and decode");
{
    int W = 64, H = 48;
    var img = new byte[W * H * 4]; var rnd = new Random(5);
    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++)
    {
        int i = (y * W + x) * 4;
        img[i] = (byte)(x * 4); img[i + 1] = (byte)(y * 5); img[i + 2] = (byte)((x + y) * 2 + rnd.Next(6)); img[i + 3] = (byte)(x > 30 ? 255 : 40 + y * 4);
    }
    double Err(byte[] a, byte[] b, bool alpha) { double s = 0; int n = 0; for (int i = 0; i < a.Length; i += 4) { for (int c = 0; c < (alpha ? 4 : 3); c++) { s += Math.Abs(a[i + c] - b[i + c]); n++; } } return s / n; }

    var (d1, l1) = DdsCodec.Encode(img, W, H, TexFormat.DXT1, true);
    Check(l1 == DdsCodec.MipCount(W, H), $"DXT1 mip chain has {l1} levels");
    Check(d1.Length == Enumerable.Range(0, l1).Sum(l => DdsCodec.LevelSize(TexFormat.DXT1, Math.Max(1, W >> l), Math.Max(1, H >> l))), "DXT1 data size matches the mip chain");
    var back1 = DdsCodec.DecodeToBgra(d1, W, H, TexFormat.DXT1);
    Check(Err(img, back1, false) < 14, $"DXT1 round trip colour error {Err(img, back1, false):F1} < 14");

    var (d5, l5) = DdsCodec.Encode(img, W, H, TexFormat.DXT5, false);
    var back5 = DdsCodec.DecodeToBgra(d5, W, H, TexFormat.DXT5);
    Check(l5 == 1 && Err(img, back5, true) < 14, $"DXT5 round trip RGBA error {Err(img, back5, true):F1} < 14");

    var (du, _) = DdsCodec.Encode(img, W, H, TexFormat.A8R8G8B8, false);
    Check(DdsCodec.DecodeToBgra(du, W, H, TexFormat.A8R8G8B8).SequenceEqual(img), "uncompressed A8R8G8B8 is lossless");

    var dds = DdsCodec.WriteDds(W, H, l1, TexFormat.DXT1, d1);
    var rd = DdsCodec.ReadDds(dds);
    Check(rd.w == W && rd.h == H && rd.levels == l1 && rd.fmt == TexFormat.DXT1 && rd.data.SequenceEqual(d1), "DDS file writes and reads back (DXT1, mips)");
    var ddsU = DdsCodec.ReadDds(DdsCodec.WriteDds(W, H, 1, TexFormat.A8R8G8B8, du));
    Check(ddsU.fmt == TexFormat.A8R8G8B8 && ddsU.data.SequenceEqual(du), "DDS file writes and reads back (A8R8G8B8)");

    // odd sizes and a 1x1 mip
    var small = new byte[3 * 5 * 4]; new Random(1).NextBytes(small);
    var (ds, ls) = DdsCodec.Encode(small, 3, 5, TexFormat.DXT5, true);
    Check(ls == DdsCodec.MipCount(3, 5) && DdsCodec.DecodeToBgra(ds, 3, 5, TexFormat.DXT5).Length == 3 * 5 * 4, "non power-of-two textures encode and decode");

    // single-channel formats: build BC4/BC5 blocks by hand and check the interpolation rules
    var bc4 = new byte[8]; bc4[0] = 200; bc4[1] = 0;                       // a0 > a1: 8-value palette, all indices 0 -> 200
    var dec4 = DdsCodec.DecodeToBgra(bc4, 4, 4, TexFormat.ATI1);
    Check(dec4[0] == 200 && dec4[3] == 255, "ATI1 (BC4) block decodes");
    Check(DdsCodec.DecodeToBgra(new byte[16], 4, 4, TexFormat.ATI2).Length == 64, "ATI2 (BC5) block decodes");
}

Console.WriteLine("--- built-in LZX encoder (set LZXENC_EXE; decoded by the native lzx.c decoder that reads real Xbox 360 data)");
{
    var exe = Environment.GetEnvironmentVariable("LZXENC_EXE");
    if (exe == null || !File.Exists(exe)) Console.WriteLine("SKIP (LZXENC_EXE not set)");
    else
    {
        XboxCompressor.HelperPath = exe;
        var cases = new List<(string, byte[])>();
        cases.Add(("zeros 100 KB", new byte[100_000]));
        var rnd2 = new byte[70_000]; new Random(11).NextBytes(rnd2); cases.Add(("random 70 KB", rnd2));
        cases.Add(("text 200 KB", Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog 0123456789. ", 3600)))));
        cases.Add(("1 byte", new byte[] { 42 }));
        cases.Add(("exactly one frame", Enumerable.Range(0, 32768).Select(i => (byte)(i % 251)).ToArray()));
        cases.Add(("frame + 1", Enumerable.Range(0, 32769).Select(i => (byte)(i * 7 % 13)).ToArray()));
        var ks = Path.Combine(keyDir, "key_xbox360.dat"); KeyStore.LoadFromFile(GamePlatform.Xbox360, ks);
        using (var xr = new ConsoleRpfArchive(Path.Combine(keyDir, "xbox360_1.rpf")))
            foreach (var n in xr.Root.Descendants().Where(x => x.Kind == RpfNodeKind.Resource))
                cases.Add(("real Xbox 360 resource " + n.Name, xr.Extract(n)));
        foreach (var (name, data) in cases)
        {
            var enc = XboxCompressor.TryCompress(data);
            if (enc == null) { Check(false, name + ": encoder produced nothing"); continue; }
            byte[] dec; try { dec = Decompressor.XMem(enc, 0, enc.Length, data.Length); } catch (Exception ex) { Check(false, name + ": decode failed " + ex.Message); continue; }
            Check(dec.SequenceEqual(data), $"{name}: {data.Length:N0} -> {enc.Length:N0} bytes ({100.0 * enc.Length / data.Length:F0}%), decodes back identically");
        }
    }
}

Console.WriteLine("--- managed LzxEncoder (C#) decoded by the native lzx.c (needs liblzx on LD_LIBRARY_PATH / lzx.dll)");
{
    bool haveNative = true;
    try { Decompressor.XMem(new byte[] { 0xFF, 0, 1, 0, 2, 0, 0 }, 0, 7, 1); } catch (DllNotFoundException) { haveNative = false; } catch { }
    if (!haveNative) Console.WriteLine("SKIP (no native lzx decoder available)");
    else
    {
        XboxCompressor.HelperPath = null; XboxCompressor.Override = null;
        var rnd = new Random(21);
        var cases = new List<(string, byte[])>
        {
            ("zeros", new byte[250_000]),
            ("noise", Enumerable.Range(0, 90_000).Select(_ => (byte)rnd.Next(256)).ToArray()),
            ("structured", Enumerable.Range(0, 300_000).Select(i => (byte)((i / 16) * 3 + (i % 4))).ToArray()),
            ("tiny", new byte[] { 1, 2, 3 }),
        };
        KeyStore.LoadFromFile(GamePlatform.Xbox360, Path.Combine(keyDir, "key_xbox360.dat"));
        using (var xr = new ConsoleRpfArchive(Path.Combine(keyDir, "xbox360_1.rpf")))
            foreach (var n in xr.Root.Descendants().Where(x => x.Kind == RpfNodeKind.Resource)) cases.Add(("real " + n.Name, xr.Extract(n)));
        foreach (var (name, data) in cases)
        {
            var enc = XboxCompressor.TryCompress(data);
            var dec = enc == null ? null : Decompressor.XMem(enc, 0, enc.Length, data.Length);
            Check(dec != null && dec.SequenceEqual(data), $"managed encoder: {name} ({data.Length:N0} -> {enc?.Length:N0} bytes)");
        }
        // and straight into an Xbox RPF through the writer, then re-read
        var key = new byte[32]; new Random(4).NextBytes(key); KeyStore.Set(GamePlatform.Xbox360, key);
        var src = Path.Combine(Path.GetTempPath(), "mx_src.rpf");
        File.WriteAllBytes(src, Build(new[] { new Spec("root", 0, new[] { 1 }), new Spec("a.bin", 1, Array.Empty<int>(), new byte[] { 1 }) }, true, key));
        using var xa = new ConsoleRpfArchive(src);
        var big = Enumerable.Range(0, 120_000).Select(i => (byte)(i % 97)).ToArray();
        xa.AddFile(xa.Root, "big.bin", big);
        var o = Path.Combine(Path.GetTempPath(), "mx_out.rpf"); xa.SaveAs(o);
        using var xb = new ConsoleRpfArchive(o);
        var bn = xb.Root.Children.First(n => n.Name == "big.bin");
        Check(bn.IsCompressed && bn.CompressedSize < big.Length / 4 && xb.Extract(bn).SequenceEqual(big), $"file added to an Xbox 360 RPF is LZX-compressed ({bn.CompressedSize:N0} of {big.Length:N0}) and reads back");
    }
}

Console.WriteLine("--- new RPF files");
{
    KeyStore.LoadFromFile(GamePlatform.Xbox360, Path.Combine(keyDir, "key_xbox360.dat"));
    KeyStore.LoadFromFile(GamePlatform.PS3, Path.Combine(keyDir, "key_ps3.dat"));
    Check(MaskPlatformBit(ConsoleRpfWriter.CreateEmpty(GamePlatform.Xbox360)).SequenceEqual(MaskPlatformBit(File.ReadAllBytes(Path.Combine(keyDir, "xbox360.rpf")))), "a new Xbox 360 RPF equals the real empty xbox360.rpf byte for byte (ignoring the platform bit)");
    Check(MaskPlatformBit(ConsoleRpfWriter.CreateEmpty(GamePlatform.PS3).ToArray()).SequenceEqual(MaskPlatformBit(File.ReadAllBytes(Path.Combine(keyDir, "ps3.rpf")))), "a new PS3 RPF equals the real empty ps3.rpf byte for byte");
    Check((ConsoleRpfWriter.CreateEmpty(GamePlatform.Xbox360)[8] & 0x80) != 0, "new ENCRYPTED Xbox 360 RPF has the platform bit set (LibertyV: \"Invalid platform bit\")");
    Check((ConsoleRpfWriter.CreateEmpty(GamePlatform.PS3)[8] & 0x80) == 0, "new PS3 RPF has the platform bit clear");
    var np = Path.Combine(Path.GetTempPath(), "new_ps3.rpf"); File.Delete(np);
    using var na = ConsoleRpfArchive.CreateNew(np, GamePlatform.PS3);
    na.AddFile(na.Root, "hello.txt", Encoding.ASCII.GetBytes("hello"));
    var sub = na.AddRpf(na.Root, "inner");
    na.AddFile(sub, "deep.bin", new byte[] { 9, 8, 7 });
    var np2 = Path.Combine(Path.GetTempPath(), "new_ps3_2.rpf"); na.SaveAs(np2);
    using var nb = new ConsoleRpfArchive(np2);
    var innerNode = nb.Root.Children.FirstOrDefault(n => n.Name == "inner.rpf");
    Check(innerNode != null && innerNode.Kind == RpfNodeKind.Rpf && innerNode.Children.Count == 1 && innerNode.Children[0].Archive!.Extract(innerNode.Children[0]).SequenceEqual(new byte[] { 9, 8, 7 }), "a new nested RPF with a file inside is written and read back");
    // atomic replace leaves no .bak / .tmp behind
    var ap = Path.Combine(Path.GetTempPath(), "atomic.bin"); File.WriteAllBytes(ap, new byte[] { 1 });
    AtomicFile.Write(ap, new byte[] { 2, 3 });
    Check(File.ReadAllBytes(ap).SequenceEqual(new byte[] { 2, 3 }) && !File.Exists(ap + ".tmp") && !File.Exists(ap + ".bak"), "atomic save leaves no .tmp or .bak files");
}

Console.WriteLine("--- AWC containers: PS3 = MP3 (codec 0x07), Xbox 360 = XMA2 (0x05), PC = WAV; big and little endian");
{
    var mp3 = File.ReadAllBytes(Path.Combine(keyDir, "tone1.mp3"));
    var mi = Mp3Info.Parse(mp3);
    Check(mi.SampleRate == 32000 && mi.Channels == 1 && mi.SamplesPerFrame == 1152 && mi.FrameSizes.Count == 29 && mi.Frames.Length == mi.FrameSizes.Sum(), $"MP3 scan: {mi.FrameSizes.Count} frames, {mi.SampleRate} Hz, mono");
    var withId3 = new byte[] { (byte)'I', (byte)'D', (byte)'3', 3, 0, 0, 0, 0, 0, 20 }.Concat(new byte[20]).Concat(mp3).Concat(Enumerable.Repeat((byte)'T', 1)).ToArray();
    Check(Mp3Info.Parse(withId3).FrameSizes.Count == mi.FrameSizes.Count, "ID3v2 tags are skipped");

    foreach (var be in new[] { true, false })
    {
        var awc = AwcContainer.CreateEmpty(be);
        var st = ConsoleAudio.FromMp3(mp3);
        awc.AddStream(AwcContainer.HashName("zeta"), st.Format, st.Data, st.SeekTable);
        awc.AddStream(AwcContainer.HashName("alpha"), st.Format, st.Data, null);
        var bytes = awc.ToBytes();
        Check(Encoding.ASCII.GetString(bytes, 0, 4) == (be ? "TADA" : "ADAT"), $"{(be ? "big" : "little")} endian magic written");
        var rd = AwcContainer.Parse(bytes);
        Check(rd.BigEndian == be && rd.Streams.Count == 2 && rd.Streams[0].Id < rd.Streams[1].Id, "streams are stored ordered by hash");
        var z = rd.Streams.First(x => x.Id == AwcContainer.HashName("zeta"));
        var f = rd.FormatOf(z)!;
        Check(f.Codec == AwcCodec.Mpeg && f.SampleRate == 32000 && f.Samples == mi.TotalSamples && z.Audio!.SequenceEqual(mi.Frames) && z.Find(AwcChunk.SeekTable)!.Bytes.Length == 58, "format, MP3 data and frame-size table survive");
        Check(rd.ToBytes().SequenceEqual(bytes), "parse -> write is byte-stable");
        // edits
        var e = rd.Streams.First(x => x.Id == AwcContainer.HashName("alpha"));
        var st2 = ConsoleAudio.FromMp3(File.ReadAllBytes(Path.Combine(keyDir, "tone2.mp3")));
        rd.SetAudio(e, st2.Format, st2.Data, st2.SeekTable);
        rd.Streams.Remove(z);
        var rd2 = AwcContainer.Parse(rd.ToBytes());
        Check(rd2.Streams.Count == 1 && rd2.FormatOf(rd2.Streams[0])!.SampleRate == 44100, "replace + delete a stream");
    }

    // reference vector: joaat("hello") from the Jenkins one-at-a-time algorithm
    Check(AwcContainer.HashName("hello") == (0xC8FD181Bu & 0x1FFFFFFF), "stream name hash = joaat (masked to 29 bits)");

    // XMA2 RIFF: build a file the way xma2encode writes it and read it back
    var xraw = new byte[65536]; new Random(8).NextBytes(xraw);
    var seek = new byte[8]; BinaryPrimitives.WriteUInt32BigEndian(seek.AsSpan(0), 4096); BinaryPrimitives.WriteUInt32BigEndian(seek.AsSpan(4), 8000);
    var riff = XmaRiff.Build(xraw, 1, 32000, 8000, seek);
    var xr = XmaRiff.Parse(riff);
    Check(xr.Channels == 1 && xr.SampleRate == 32000 && xr.SamplesEncoded == 8000 && xr.Data.SequenceEqual(xraw) && xr.SeekTable!.SequenceEqual(seek), "XMA2 RIFF parses (fmt 0x166, seek, data)");
    var xs = ConsoleAudio.FromXma(riff);
    Check(xs.Format.Codec == AwcCodec.Xma2 && xs.Format.Samples == 8000 && xs.SeekTable!.SequenceEqual(seek), "XMA stream gets codec 0x05, sample count and the block seek table");
    var xawc = AwcContainer.CreateEmpty(true); xawc.AddStream(1234, xs.Format, xs.Data, xs.SeekTable);
    var exported = ConsoleAudio.ExportRaw(AwcContainer.Parse(xawc.ToBytes()), AwcContainer.Parse(xawc.ToBytes()).Streams[0]);
    Check(XmaRiff.Parse(exported).Data.SequenceEqual(xraw), "raw XMA export from an AWC is a valid RIFF with the same data");

    // stereo input is refused for sound streams
    var st3 = new byte[0]; bool refused = false;
    try { ConsoleAudio.FromXma(XmaRiff.Build(xraw, 2, 32000, 8000, null)); } catch (NotSupportedException) { refused = true; }
    Check(refused, "stereo XMA is refused (sound streams are mono)");
}

Console.WriteLine("--- PC sound packs: IMA ADPCM (codec 0x04) and PCM decoded without CodeWalker / vgmstream");
{
    int rate = 32000;
    var tone = Enumerable.Range(0, rate).Select(i => (short)(12000 * Math.Sin(2 * Math.PI * 440 * i / rate))).ToArray();
    var ima = ImaAdpcm.EncodeAwc(tone);
    var dec = ImaAdpcm.DecodeAwc(ima, tone.Length);
    double err = 0; for (int i = 2000; i < tone.Length; i++) err += Math.Abs(tone[i] - dec[i]); err /= tone.Length - 2000;
    Check(ima.Length % 0x800 == 0 && err < 400, $"IMA ADPCM round trip (mean error {err:F0} of 12000)");

    var awc = AwcContainer.CreateEmpty(false);                                   // PC = little endian
    var f = new AwcFormat { Samples = (uint)tone.Length, SampleRate = (ushort)rate, Codec = AwcCodec.Ima };
    awc.AddStream(AwcContainer.HashName("ima_tone"), f, ima, null);
    var fp = new AwcFormat { Samples = (uint)tone.Length, SampleRate = (ushort)rate, Codec = AwcCodec.Pcm };
    awc.AddStream(AwcContainer.HashName("pcm_tone"), fp, tone.SelectMany(v => BitConverter.GetBytes(v)).ToArray(), null);
    File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "test_pc.awc"), awc.ToBytes());
    var back = AwcContainer.Parse(awc.ToBytes());
    var w1 = AwcPcDecoder.ToWav(back, back.Streams.First(x => x.Id == AwcContainer.HashName("ima_tone")));
    var w2 = AwcPcDecoder.ToWav(back, back.Streams.First(x => x.Id == AwcContainer.HashName("pcm_tone")));
    Check(Encoding.ASCII.GetString(w1, 0, 4) == "RIFF" && w1.Length == 44 + tone.Length * 2 && w2.Length == w1.Length, "WAV produced for IMA and PCM streams");
    Check(BitConverter.ToInt16(w2, 44 + 2 * 100) == tone[100], "PCM stream is copied exactly");
}

Console.WriteLine("--- music (streamed, multichannel) AWC listing");
{
    // hand-built big-endian music AWC: id 0 with music header + data, then two channel entries without tags
    var m = new byte[0x200];
    Encoding.ASCII.GetBytes("TADA").CopyTo(m, 0);
    BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(4), 0xFF000001);          // no chunk-index table
    BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(8), 3);                   // entries
    BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(12), 0x40);
    BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(0x10), (2u << 29) | 0);   // id 0, 2 tags
    BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(0x14), 0x11111111);
    BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(0x18), 0x22222222);
    ulong Tag(byte t, int size, int off) => ((ulong)t << 56) | ((ulong)size << 28) | (uint)off;
    BinaryPrimitives.WriteUInt64BigEndian(m.AsSpan(0x1C), Tag(0x48, 0x2C, 0x40));
    BinaryPrimitives.WriteUInt64BigEndian(m.AsSpan(0x24), Tag(0x55, 0x100, 0x80));
    // music header at 0x40: blocks, block size, channels, 2 x 16-byte channel descriptions
    BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(0x40), 8); BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(0x44), 0x8000); BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(0x48), 2);
    for (int c = 0; c < 2; c++)
    {
        int o = 0x4C + 0x10 * c;
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(o), c == 0 ? 0x11111111u : 0x22222222u);
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(o + 4), 5533824);
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(o + 0x0A), 31999); m[o + 0x0C] = AwcCodec.Xma2;
    }
    var mi = AwcMusicInfo.TryRead(m);
    Check(mi != null && mi.BigEndian && mi.Channels.Count == 2 && mi.BlockChunk == 0x8000 && mi.DataSize == 0x100, "music AWC header is read (blocks, channels, data size)");
    Check(mi!.Channels[0].Hash == 0x11111111 && mi.Channels[0].SampleRate == 31999 && mi.Channels[0].Samples == 5533824 && mi.Channels[0].CodecName == "XMA2", "channel hash, rate, samples and codec");
    bool refused = false; try { AwcContainer.Parse(m); } catch (NotSupportedException) { refused = true; }
    Check(refused && AwcMusicInfo.TryRead(File.ReadAllBytes(Path.Combine(Path.GetTempPath(), "test_pc.awc"))) == null, "music AWCs are not editable as sound packs, and a sound pack is not mistaken for music");
}

Console.WriteLine("--- sniffer rejects junk");
Check(RpfSniffer.Sniff(new byte[16]).Format == RpfFormat.NotRpf, "zeros are not RPF");

Console.WriteLine("--- missing key");
KeyStore.Set(GamePlatform.PS3, new byte[32]);   // wrong key => table decrypts to garbage
try { using var _ = new ConsoleRpfArchive(Path.Combine(Path.GetTempPath(), "test_True.rpf")); Check(false, "wrong key should fail"); }
catch (InvalidDataException) { Check(true, "wrong key is reported as InvalidDataException"); }

Console.WriteLine("--- WAV channel splitter (music / cutscene mixes)");
{
    // 3 channels, 4 frames, 16-bit: channel c of frame f = f*10 + c
    var pcm = new byte[4 * 3 * 2];
    for (int f = 0; f < 4; f++) for (int c = 0; c < 3; c++) BitConverter.GetBytes((short)(f * 10 + c)).CopyTo(pcm, (f * 3 + c) * 2);
    var wav = new byte[44 + pcm.Length];
    System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0); BitConverter.GetBytes(36 + pcm.Length).CopyTo(wav, 4);
    System.Text.Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(wav, 8); BitConverter.GetBytes(16).CopyTo(wav, 16);
    BitConverter.GetBytes((short)1).CopyTo(wav, 20); BitConverter.GetBytes((short)3).CopyTo(wav, 22);
    BitConverter.GetBytes(32000).CopyTo(wav, 24); BitConverter.GetBytes(32000 * 6).CopyTo(wav, 28);
    BitConverter.GetBytes((short)6).CopyTo(wav, 32); BitConverter.GetBytes((short)16).CopyTo(wav, 34);
    System.Text.Encoding.ASCII.GetBytes("data").CopyTo(wav, 36); BitConverter.GetBytes(pcm.Length).CopyTo(wav, 40);
    pcm.CopyTo(wav, 44);
    var parts = BetterRPF7.Core.Audio.WavTools.SplitChannels(wav);
    Check(parts != null && parts.Count == 3, "a 3-channel WAV is split into 3 mono WAVs");
    Check(parts != null && BitConverter.ToInt16(parts[2], 44 + 2 * 3) == 32, "channel 2, frame 3 holds the right sample");
    Check(parts != null && BitConverter.ToInt32(parts[0], 24) == 32000, "sample rate is kept");
}

Console.WriteLine("--- XMA2 streamed music AWC (Xbox 360): channel split, replace, rebuild");
{
    string xmaPath = Environment.GetEnvironmentVariable("BETTERRPF7_XMA_AWC") ?? Path.Combine(keyDir, "mex_final_mix_32.awc");
    if (!File.Exists(xmaPath)) Console.WriteLine("SKIP no mex_final_mix_32.awc sample (set BETTERRPF7_XMA_AWC)");
    else
    {
        var orig = File.ReadAllBytes(xmaPath);
        var x = BetterRPF7.Core.Audio.XmaMusicAwc.Parse(orig);
        Check(x.Channels.Count == 2 && x.BlockCount == 99, "sample parses: 2 channels, 99 blocks");
        Check(x.Channels.All(c => c.TotalFrames == x.Channels[0].TotalFrames), "both channels have the same number of frames");

        // 1) re-cutting the untouched channels reproduces the file (only the table-start field of 3 odd blocks differs)
        var rebuilt = x.Rebuild(new BetterRPF7.Core.Audio.XmaMusicAwc.XmaStream?[] { null, null }, out _);
        if (Environment.GetEnvironmentVariable("BETTERRPF7_DUMP") is { Length: > 0 } dump) File.WriteAllBytes(dump, rebuilt);
        Check(rebuilt.Length == orig.Length, "rebuilt file has the original size");
        Check(rebuilt.AsSpan(0, 0x800).SequenceEqual(orig.AsSpan(0, 0x800)), "container header is rebuilt identically");
        int diffBlocks = 0, diffBytesOutsideA = 0;
        for (int b = 0; b < x.BlockCount; b++)
        {
            int o = 0x800 + b * x.BlockSize; bool diff = false;
            for (int i = 0; i < x.BlockSize; i++)
            {
                if (rebuilt[o + i] == orig[o + i]) continue;
                diff = true;
                if (!(i >= 16 && i < 20)) diffBytesOutsideA++;      // channel 1 'table start' field
            }
            if (diff) diffBlocks++;
        }
        Console.WriteLine($"   blocks differing from the original: {diffBlocks} (only the channel-1 table-start field may differ)");
        Check(diffBytesOutsideA == 0, "every block is byte-identical to the original except the table-start field of odd blocks");
        Check(diffBlocks <= 3, "at most the 3 known odd blocks differ");

        // 2) .xma export -> import gives the same packets
        var riff = x.ExportChannelXma(0);
        var back = BetterRPF7.Core.Audio.XmaMusicAwc.ReadXma(riff, 31999);
        Check(back.Packets.Count == x.Channels[0].Packets.Count && back.Packets.Zip(x.Channels[0].Packets).All(t => t.First.SequenceEqual(t.Second)), "exported .xma imports back to identical packets");

        // 3) replace channel 0 with channel 1's stream: new file parses, channel 0 now equals the old channel 1
        var swapped = x.Rebuild(new[] { x.StreamOf(1), null }, out var notes);
        var x2 = BetterRPF7.Core.Audio.XmaMusicAwc.Parse(swapped);
        Check(x2.Channels[0].Packets.Zip(x.Channels[1].Packets).All(t => t.First.SequenceEqual(t.Second)) && x2.Channels[0].Packets.Count == x.Channels[1].Packets.Count, "replaced channel carries the new stream");
        Check(x2.Channels[1].Packets.Zip(x.Channels[1].Packets).All(t => t.First.SequenceEqual(t.Second)), "the other channel is untouched");
        Check(swapped.Length % 1 == 0 && x2.BlockCount > 0, "rebuilt AWC is well formed");
        // 4) replacement of a different length -> different block count: the header chunks after the seek table are relocated
        {
            BetterRPF7.Core.Audio.XmaMusicAwc.XmaStream Cut(int c, int packets) { var s0 = x.StreamOf(c); var s1 = new BetterRPF7.Core.Audio.XmaMusicAwc.XmaStream { SampleRate = s0.SampleRate }; s1.Packets.AddRange(s0.Packets.Take(packets)); s1.FrameCounts.AddRange(s0.FrameCounts.Take(packets)); return s1; }
            var shorter = x.Rebuild(new[] { Cut(0, 6000), Cut(1, 6000) }, out var n2);
            if (Environment.GetEnvironmentVariable("BETTERRPF7_DUMP_SHORT") is { Length: > 0 } ds) File.WriteAllBytes(ds, shorter);
            var x3 = BetterRPF7.Core.Audio.XmaMusicAwc.Parse(shorter);
            Check(x3.BlockCount < x.BlockCount && x3.BlockCount > 40, $"shorter channels give fewer blocks ({x3.BlockCount})");
            Check(x3.Channels[0].Packets.Count >= 5900 && x3.Channels[0].Packets.Take(5900).Zip(x.Channels[0].Packets).All(t => t.First.SequenceEqual(t.Second)) && x3.Channels[0].TotalFrames == x3.Channels[1].TotalFrames, "shorter channel 0 keeps its packets (only the last one may be shortened to equal the other channel)");
            Check(shorter.Length == 0x800 + x3.BlockCount * x3.BlockSize, "file size matches the new block count");
            // the chunk that follows the seek table (0x1F4..0x2E4 in the sample) moved with it, byte for byte
            int shift = 4 * (x3.BlockCount - x.BlockCount);
            Check(shorter.AsSpan(0x1F4 + shift, 0xF0).SequenceEqual(orig.AsSpan(0x1F4, 0xF0)), "the chunk after the seek table was relocated intact");
            for (int b = 0; b < x3.BlockCount; b += 1) if (BitConverter.ToUInt32(shorter.AsSpan(0x68 + 4 * b, 4).ToArray().Reverse().ToArray()) % 512 != 0) { Check(false, "seek table values are multiples of 512"); break; }
            var uneven = x.Rebuild(new[] { Cut(0, 6000), null }, out var n3);
            var x4 = BetterRPF7.Core.Audio.XmaMusicAwc.Parse(uneven);
            Check(x4.Channels[0].TotalFrames == x4.Channels[1].TotalFrames && n3.Length > 0, "channels of different length are cut to the same length (frame exact)");
            var longer = x.Rebuild(new[] { x.StreamOf(0), x.StreamOf(1) }, out _);
            Check(longer.AsSpan().SequenceEqual(rebuilt), "rebuilding twice gives the same bytes");
        }
        // 5) frame end bits: the game's packets follow the rule, and a stream with wrong bits gets corrected
        {
            bool RuleHolds(byte[] pk)
            {
                int fc = BetterRPF7.Core.Audio.XmaMusicAwc.FrameCount(pk), pos = 32;
                for (int i = 0; i < fc; i++)
                {
                    int len = 0; for (int b = 0; b < 15; b++) len = (len << 1) | ((pk[(pos + b) >> 3] >> (7 - ((pos + b) & 7))) & 1);
                    int end = pos + len - 1; bool bit = ((pk[end >> 3] >> (7 - (end & 7))) & 1) != 0;
                    if (bit != (i < fc - 1)) return false;
                    pos += len;
                }
                return true;
            }
            Check(x.Channels[0].Packets.Take(2000).All(RuleHolds), "every packet of the game's own file follows the frame end-bit rule");
            var broken = (byte[])x.Channels[0].Packets[5].Clone();
            int l0 = 0; for (int b = 0; b < 15; b++) l0 = (l0 << 1) | ((broken[(32 + b) >> 3] >> (7 - ((32 + b) & 7))) & 1);
            int e0 = 32 + l0 - 1; broken[e0 >> 3] &= (byte)~(0x80 >> (e0 & 7));            // first frame: end bit 1 -> 0
            Check(!RuleHolds(broken) && RuleHolds(BetterRPF7.Core.Audio.XmaMusicAwc.FixFrameEndBits(broken)), "a wrong frame end bit is detected and corrected");
            var bugPath = Environment.GetEnvironmentVariable("BETTERRPF7_BUG_AWC");
            if (bugPath is { Length: > 0 } && File.Exists(bugPath))
            {
                var bug = BetterRPF7.Core.Audio.XmaMusicAwc.Parse(File.ReadAllBytes(bugPath));
                int bad = bug.Channels.Sum(c => c.Packets.Count(pk => !RuleHolds(pk)));
                var fixedBytes = bug.Rebuild(new BetterRPF7.Core.Audio.XmaMusicAwc.XmaStream?[] { null, null }, out var fixNotes);
                var fx = BetterRPF7.Core.Audio.XmaMusicAwc.Parse(fixedBytes);
                Console.WriteLine($"   buggy AWC: {bad} packets broken -> {string.Join(" | ", fixNotes)}");
                Check(bad > 0 && fx.Channels.All(c => c.Packets.All(RuleHolds)), "the buggy AWC is repaired (all packets follow the rule afterwards)");
                if (Environment.GetEnvironmentVariable("BETTERRPF7_FIXED_OUT") is { Length: > 0 } fo) File.WriteAllBytes(fo, fixedBytes);
            }
        }
        // 6) stereo input: a 2-stream XMA2 splits into the two mono streams, and a stereo WAV into two mono WAVs
        {
            var l = x.StreamOf(0).Packets; var rr = x.StreamOf(1).Packets; int n2 = Math.Min(l.Count, rr.Count);
            var inter = new List<byte[]>(); for (int i = 0; i < n2; i++) { inter.Add(l[i]); inter.Add(rr[i]); }
            var riff2 = BetterRPF7.Core.Audio.XmaMusicAwc.BuildRiff(inter, 31999, 0);
            riff2[0x14 + 2] = 2;                                         // fmt: nChannels = 2 (NumStreams stays as written below)
            riff2[12 + 8 + 18] = 2;                                      // NumStreams = 2
            var two = BetterRPF7.Core.Audio.XmaMusicAwc.ReadXmaChannels(riff2, 31999);
            Check(two.Count == 2 && two[0].Packets.Zip(l).All(t => t.First.SequenceEqual(t.Second)) && two[1].Packets.Zip(rr).All(t => t.First.SequenceEqual(t.Second)), "a stereo XMA2 made of two mono streams gives left and right");
            riff2[12 + 8 + 18] = 1;                                      // one joint-stereo stream: must be refused, not mangled
            bool refused = false; try { BetterRPF7.Core.Audio.XmaMusicAwc.ReadXmaChannels(riff2, 31999); } catch (InvalidDataException) { refused = true; }
            Check(refused, "a joint-stereo XMA2 is refused with an explanation");

            var st = new byte[4 * 2 * 2]; for (int f = 0; f < 4; f++) { BitConverter.GetBytes((short)(100 + f)).CopyTo(st, f * 4); BitConverter.GetBytes((short)(-100 - f)).CopyTo(st, f * 4 + 2); }
            var stWav = new byte[44 + st.Length];
            System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(stWav, 0); BitConverter.GetBytes(36 + st.Length).CopyTo(stWav, 4);
            System.Text.Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(stWav, 8); BitConverter.GetBytes(16).CopyTo(stWav, 16);
            BitConverter.GetBytes((short)1).CopyTo(stWav, 20); BitConverter.GetBytes((short)2).CopyTo(stWav, 22); BitConverter.GetBytes(32000).CopyTo(stWav, 24);
            BitConverter.GetBytes(128000).CopyTo(stWav, 28); BitConverter.GetBytes((short)4).CopyTo(stWav, 32); BitConverter.GetBytes((short)16).CopyTo(stWav, 34);
            System.Text.Encoding.ASCII.GetBytes("data").CopyTo(stWav, 36); BitConverter.GetBytes(st.Length).CopyTo(stWav, 40); st.CopyTo(stWav, 44);
            string stPath = Path.Combine(Path.GetTempPath(), "st_test.wav"); File.WriteAllBytes(stPath, stWav);
            var monos = BetterRPF7.Core.Tools.AudioEncoders.SplitToMonoWavsAsync(stPath, null, null).GetAwaiter().GetResult();
            Check(monos.Count == 2 && BitConverter.ToInt16(monos[0], 44) == 100 && BitConverter.ToInt16(monos[1], 44) == -100, "a stereo WAV is split into left and right mono WAVs without any external tool");
        }
        Check(x.RebuildReproducesOriginal(out int oddBlocks) && oddBlocks <= 3, $"the safety check accepts the real file ({oddBlocks} odd block(s))");
        {
            // multichannel playback: 4 channels -> stereo downmix and single channel, streamed
            var pcm4 = new byte[6 * 4 * 2]; for (int f = 0; f < 6; f++) for (int c = 0; c < 4; c++) BitConverter.GetBytes((short)(f * 100 + c * 10)).CopyTo(pcm4, (f * 4 + c) * 2);
            var w4 = new byte[44 + pcm4.Length];
            System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(w4, 0); BitConverter.GetBytes(36 + pcm4.Length).CopyTo(w4, 4);
            System.Text.Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(w4, 8); BitConverter.GetBytes(16).CopyTo(w4, 16);
            BitConverter.GetBytes((short)1).CopyTo(w4, 20); BitConverter.GetBytes((short)4).CopyTo(w4, 22); BitConverter.GetBytes(32000).CopyTo(w4, 24);
            BitConverter.GetBytes(256000).CopyTo(w4, 28); BitConverter.GetBytes((short)8).CopyTo(w4, 32); BitConverter.GetBytes((short)16).CopyTo(w4, 34);
            System.Text.Encoding.ASCII.GetBytes("data").CopyTo(w4, 36); BitConverter.GetBytes(pcm4.Length).CopyTo(w4, 40); pcm4.CopyTo(w4, 44);
            string i4 = Path.Combine(Path.GetTempPath(), "mix4.wav"), o2 = Path.Combine(Path.GetTempPath(), "mix2.wav"), o1 = Path.Combine(Path.GetTempPath(), "mix1.wav");
            File.WriteAllBytes(i4, w4);
            Check(BetterRPF7.Core.Audio.WavTools.ChannelsOf(i4) == 4, "channel count of a WAV file is read from its header");
            BetterRPF7.Core.Audio.WavTools.MixTo(i4, o2, new[] { new[] { 0, 2 }, new[] { 1, 3 } });
            var st2 = File.ReadAllBytes(o2);
            Check(BetterRPF7.Core.Audio.WavTools.ChannelsOf(o2) == 2 && BitConverter.ToInt16(st2, 44 + 4 * 2) == (200 + 220) / 2 && BitConverter.ToInt16(st2, 44 + 4 * 2 + 2) == (210 + 230) / 2, "16-channel style mixes are downmixed to stereo for playback (even channels left, odd right)");
            BetterRPF7.Core.Audio.WavTools.MixTo(i4, o1, new[] { new[] { 3 } });
            Check(BitConverter.ToInt16(File.ReadAllBytes(o1), 44 + 5 * 2) == 530, "a single channel can be played on its own");
        }
        if (Environment.GetEnvironmentVariable("BETTERRPF7_SPAN_XMA") is { Length: > 0 } sp && File.Exists(sp))
        {
            var span = BetterRPF7.Core.Audio.XmaMusicAwc.ReadXma(File.ReadAllBytes(sp), 31999);
            int n = span.Packets.Count - 1;
            Check(n > 100 && Enumerable.Range(0, n).All(i => span.Packets[i].SequenceEqual(x.Channels[0].Packets[i])), "a stream whose frames cross packet boundaries is repacked to the game's self-contained packets");
        }
    }
}

Console.WriteLine("--- FXC shader files: PC, Xbox 360, PS3 (.cgx)");
{
    string sdir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "samples");
    foreach (var (file, plat) in new[] { ("capsule_PC.fxc", BetterRPF7.Core.Fxc.FxcPlatform.PC), ("capsule_Xbox_360.fxc", BetterRPF7.Core.Fxc.FxcPlatform.Xbox360), ("capsule_ps3.cgx", BetterRPF7.Core.Fxc.FxcPlatform.PS3) })
    {
        string path = Path.Combine(sdir, file);
        if (!File.Exists(path)) { Console.WriteLine($"SKIP {file} not found"); continue; }
        var fxBytes = File.ReadAllBytes(path);
        var fx = BetterRPF7.Core.Fxc.FxcContainer.Parse(fxBytes);
        Check(fx.Platform == plat, $"{file}: platform detected as {plat}");
        Check(fx.Write().AsSpan().SequenceEqual(fxBytes), $"{file}: {fx.ShaderCount} shaders, rewritten byte for byte");
        // unpack to a folder and pack again: identical; then replace one shader and check only that one changed
        string tmp = Path.Combine(Path.GetTempPath(), "fxc_" + Guid.NewGuid().ToString("N")); 
        var (man, nfiles) = BetterRPF7.Core.Fxc.FxcPackager.Unpack(fxBytes, tmp, file);
        Check(nfiles == fx.ShaderCount, $"{file}: unpacked {nfiles} shader files");
        Check(BetterRPF7.Core.Fxc.FxcPackager.Pack(man, out _).AsSpan().SequenceEqual(fxBytes), $"{file}: unpack + pack gives back the same bytes");
        var firstFile = Directory.GetFiles(Path.Combine(tmp, "VertexShader"), "001_*").First();
        var code = File.ReadAllBytes(firstFile); var newCode = code.Concat(new byte[plat == BetterRPF7.Core.Fxc.FxcPlatform.PS3 ? 16 : 4]).ToArray();
        if (plat == BetterRPF7.Core.Fxc.FxcPlatform.PC) { newCode = (byte[])code.Clone(); newCode[^1] ^= 0x55; }
        File.WriteAllBytes(firstFile, newCode);
        var repacked = BetterRPF7.Core.Fxc.FxcContainer.Parse(BetterRPF7.Core.Fxc.FxcPackager.Pack(man, out _));
        Check(repacked.Groups[0].Shaders[0].Code.SequenceEqual(newCode) && repacked.Groups[0].Shaders[1].Code.SequenceEqual(fx.Groups[0].Shaders[1].Code) && repacked.ShaderCount == fx.ShaderCount, $"{file}: a replaced shader is stored, the others are untouched");
        try { Directory.Delete(tmp, true); } catch { }
    }
}

Console.WriteLine("--- Audio .rel, big endian (Xbox 360 / PS3)");
{
    // reader / writer: every numeric type round-trips and matches the big-endian byte layout
    var msw = new MemoryStream(); var wr = new CodeWalker.GameFiles.BigEndianBinaryWriter(msw);
    wr.Write(0x01020304u); wr.Write((ushort)0xA1B2); wr.Write(-2); wr.Write(1.5f); wr.Write(0x0102030405060708UL); wr.Write(2.25);
    var wb = msw.ToArray();
    Check(wb.Take(4).SequenceEqual(new byte[] { 1, 2, 3, 4 }) && wb[4] == 0xA1 && wb[5] == 0xB2, "writer stores numbers big endian");
    var rd = new CodeWalker.GameFiles.BigEndianBinaryReader(new MemoryStream(wb));
    Check(rd.ReadUInt32() == 0x01020304u && rd.ReadUInt16() == 0xA1B2 && rd.ReadInt32() == -2 && rd.ReadSingle() == 1.5f && rd.ReadUInt64() == 0x0102030405060708UL && rd.ReadDouble() == 2.25, "reader reads them back");

    string rpath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "samples", "game_dat149_console.rel");
    if (!File.Exists(rpath)) Console.WriteLine("SKIP console .rel sample not found");
    else
    {
        var relRaw = File.ReadAllBytes(rpath);
        // the container exactly as RelFile.Load reads it, through the big-endian reader; then written back through the big-endian writer
        var br = new CodeWalker.GameFiles.BigEndianBinaryReader(new MemoryStream(relRaw));
        uint type = br.ReadUInt32(), dataLen = br.ReadUInt32(); var block = br.ReadBytes((int)dataLen);
        uint ntLen = br.ReadUInt32(), ntCount = br.ReadUInt32();
        var ntOffs = new uint[ntCount]; for (int i = 0; i < ntCount; i++) ntOffs[i] = br.ReadUInt32();
        var nameBytes = br.ReadBytes((int)ntLen > 4 ? (int)ntLen - 4 : 0);
        uint idxCount = br.ReadUInt32(); var idx = new (uint h, uint o, uint l)[idxCount];
        for (int i = 0; i < idxCount; i++) idx[i] = (br.ReadUInt32(), br.ReadUInt32(), br.ReadUInt32());
        uint htCount = br.ReadUInt32(); var ht = new uint[htCount]; for (int i = 0; i < htCount; i++) ht[i] = br.ReadUInt32();
        uint ptCount = br.ReadUInt32(); var pt = new uint[ptCount]; for (int i = 0; i < ptCount; i++) pt[i] = br.ReadUInt32();
        Check(type == 149 && br.BaseStream.Position == relRaw.Length, $"console dat149: {idxCount} index entries, {htCount} hash-table entries, container ends at the end of the file");
        Check(idx.All(e => (long)e.o + e.l <= dataLen), "every index entry lies inside the data block");
        var o = new MemoryStream(); var bw = new CodeWalker.GameFiles.BigEndianBinaryWriter(o);
        bw.Write(type); bw.Write(dataLen); bw.Write(block); bw.Write(ntLen); bw.Write(ntCount); foreach (var v in ntOffs) bw.Write(v); bw.Write(nameBytes);
        bw.Write(idxCount); foreach (var e in idx) { bw.Write(e.h); bw.Write(e.o); bw.Write(e.l); }
        bw.Write(htCount); foreach (var v in ht) bw.Write(v); bw.Write(ptCount); foreach (var v in pt) bw.Write(v);
        Check(o.ToArray().SequenceEqual(relRaw), "console .rel container is written back byte for byte");
    }
}

Console.WriteLine(failures == 0 ? "ALL TESTS PASSED" : $"{failures} FAILED");
return failures;

record Spec(string Name, int Kind /*0 dir,1 raw,2 compressed,3 resource*/, int[] Children, byte[]? Data = null,
            int UncompressedSize = 0, uint Sys = 0, uint Gfx = 0, bool Enc = false);
