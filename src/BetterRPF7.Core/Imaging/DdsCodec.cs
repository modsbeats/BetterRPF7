using System.Buffers.Binary;

namespace BetterRPF7.Core.Imaging;

/// <summary>Texture formats of GTA V resources (values match CodeWalker's TextureFormat / D3DFMT).</summary>
public enum TexFormat : uint
{
    A8R8G8B8 = 21, X8R8G8B8 = 22, A1R5G5B5 = 25, A8 = 28, A8B8G8R8 = 32, L8 = 50,
    DXT1 = 0x31545844, DXT3 = 0x33545844, DXT5 = 0x35545844, ATI1 = 0x31495441, ATI2 = 0x32495441, BC7 = 0x20374342
}

/// <summary>
/// Managed DDS toolbox used when CodeWalker's DDSIO cannot open a texture (and to compress PNG/JPG imports):
/// decode of every GTA V format except BC7 to BGRA, DXT1/DXT5/uncompressed encoding with mip chains, and a
/// plain legacy-header DDS writer/reader.
/// </summary>
public static class DdsCodec
{
    // ------------------------------------------------------------------ sizes
    public static bool IsBlock(TexFormat f) => f is TexFormat.DXT1 or TexFormat.DXT3 or TexFormat.DXT5 or TexFormat.ATI1 or TexFormat.ATI2 or TexFormat.BC7;
    public static int BlockBytes(TexFormat f) => f is TexFormat.DXT1 or TexFormat.ATI1 ? 8 : 16;
    public static int BytesPerPixel(TexFormat f) => f switch
    {
        TexFormat.A8R8G8B8 or TexFormat.X8R8G8B8 or TexFormat.A8B8G8R8 => 4,
        TexFormat.A1R5G5B5 => 2,
        TexFormat.A8 or TexFormat.L8 => 1,
        _ => 0
    };

    public static int LevelSize(TexFormat f, int w, int h) =>
        IsBlock(f) ? Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * BlockBytes(f) : w * h * BytesPerPixel(f);

    public static int MipCount(int w, int h) { int n = 1; while (w > 1 || h > 1) { w = Math.Max(1, w / 2); h = Math.Max(1, h / 2); n++; } return n; }

    // ------------------------------------------------------------------ decode (mip 0 → BGRA)
    public static byte[] DecodeToBgra(byte[] data, int width, int height, TexFormat fmt)
    {
        var px = new byte[width * height * 4];
        int need = LevelSize(fmt, width, height);
        if (data.Length < need) throw new InvalidDataException($"Texture data is {data.Length:N0} bytes but a {width}x{height} {fmt} level needs {need:N0}.");

        switch (fmt)
        {
            case TexFormat.A8R8G8B8: Array.Copy(data, px, px.Length); break;
            case TexFormat.X8R8G8B8: for (int i = 0; i < px.Length; i += 4) { px[i] = data[i]; px[i + 1] = data[i + 1]; px[i + 2] = data[i + 2]; px[i + 3] = 255; } break;
            case TexFormat.A8B8G8R8: for (int i = 0; i < px.Length; i += 4) { px[i] = data[i + 2]; px[i + 1] = data[i + 1]; px[i + 2] = data[i]; px[i + 3] = data[i + 3]; } break;
            case TexFormat.A8: for (int i = 0; i < width * height; i++) { px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = data[i]; px[i * 4 + 3] = 255; } break;
            case TexFormat.L8: for (int i = 0; i < width * height; i++) { px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = data[i]; px[i * 4 + 3] = 255; } break;
            case TexFormat.A1R5G5B5:
                for (int i = 0; i < width * height; i++)
                {
                    int v = data[i * 2] | data[i * 2 + 1] << 8;
                    px[i * 4] = (byte)((v & 31) * 255 / 31); px[i * 4 + 1] = (byte)((v >> 5 & 31) * 255 / 31);
                    px[i * 4 + 2] = (byte)((v >> 10 & 31) * 255 / 31); px[i * 4 + 3] = (byte)((v & 0x8000) != 0 ? 255 : 0);
                }
                break;
            case TexFormat.BC7: throw new NotSupportedException("BC7 textures cannot be decoded by the built-in decoder.");
            default: DecodeBlocks(data, width, height, fmt, px); break;
        }
        return px;
    }

    private static void DecodeBlocks(byte[] d, int w, int h, TexFormat fmt, byte[] px)
    {
        int bw = (w + 3) / 4, bh = (h + 3) / 4, bb = BlockBytes(fmt);
        var block = new byte[64];       // 16 px * BGRA
        for (int by = 0; by < bh; by++)
            for (int bx = 0; bx < bw; bx++)
            {
                int o = (by * bw + bx) * bb;
                switch (fmt)
                {
                    case TexFormat.DXT1: DecodeColor(d, o, block, true); break;
                    case TexFormat.DXT3:
                        DecodeColor(d, o + 8, block, false);
                        for (int i = 0; i < 16; i++) { int a = (d[o + i / 2] >> ((i & 1) * 4)) & 15; block[i * 4 + 3] = (byte)(a * 17); }
                        break;
                    case TexFormat.DXT5:
                        DecodeColor(d, o + 8, block, false);
                        { var al = new byte[16]; DecodeAlphaBlock(d, o, al); for (int i = 0; i < 16; i++) block[i * 4 + 3] = al[i]; }
                        break;
                    case TexFormat.ATI1:
                        { var al = new byte[16]; DecodeAlphaBlock(d, o, al); for (int i = 0; i < 16; i++) { block[i * 4] = block[i * 4 + 1] = block[i * 4 + 2] = al[i]; block[i * 4 + 3] = 255; } }
                        break;
                    case TexFormat.ATI2:
                        {
                            var x = new byte[16]; var y = new byte[16];
                            DecodeAlphaBlock(d, o, x); DecodeAlphaBlock(d, o + 8, y);
                            for (int i = 0; i < 16; i++)
                            {
                                double nx = x[i] / 127.5 - 1, ny = y[i] / 127.5 - 1, nz = Math.Sqrt(Math.Max(0, 1 - nx * nx - ny * ny));
                                block[i * 4] = (byte)Math.Clamp((nz * 0.5 + 0.5) * 255, 0, 255); block[i * 4 + 1] = y[i]; block[i * 4 + 2] = x[i]; block[i * 4 + 3] = 255;
                            }
                        }
                        break;
                }
                for (int py = 0; py < 4; py++)
                    for (int pxl = 0; pxl < 4; pxl++)
                    {
                        int X = bx * 4 + pxl, Y = by * 4 + py;
                        if (X >= w || Y >= h) continue;
                        Array.Copy(block, (py * 4 + pxl) * 4, px, (Y * w + X) * 4, 4);
                    }
            }
    }

    private static void Rgb565(int c, out int r, out int g, out int b)
    {
        r = ((c >> 11) & 31); r = r << 3 | r >> 2;
        g = ((c >> 5) & 63); g = g << 2 | g >> 4;
        b = (c & 31); b = b << 3 | b >> 2;
    }

    private static void DecodeColor(byte[] d, int o, byte[] block, bool dxt1)
    {
        int c0 = d[o] | d[o + 1] << 8, c1 = d[o + 2] | d[o + 3] << 8;
        Rgb565(c0, out int r0, out int g0, out int b0); Rgb565(c1, out int r1, out int g1, out int b1);
        var pal = new int[4, 4];
        pal[0, 0] = r0; pal[0, 1] = g0; pal[0, 2] = b0; pal[0, 3] = 255;
        pal[1, 0] = r1; pal[1, 1] = g1; pal[1, 2] = b1; pal[1, 3] = 255;
        if (c0 > c1 || !dxt1)
        {
            pal[2, 0] = (2 * r0 + r1) / 3; pal[2, 1] = (2 * g0 + g1) / 3; pal[2, 2] = (2 * b0 + b1) / 3; pal[2, 3] = 255;
            pal[3, 0] = (r0 + 2 * r1) / 3; pal[3, 1] = (g0 + 2 * g1) / 3; pal[3, 2] = (b0 + 2 * b1) / 3; pal[3, 3] = 255;
        }
        else
        {
            pal[2, 0] = (r0 + r1) / 2; pal[2, 1] = (g0 + g1) / 2; pal[2, 2] = (b0 + b1) / 2; pal[2, 3] = 255;
            pal[3, 0] = pal[3, 1] = pal[3, 2] = pal[3, 3] = 0;
        }
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o + 4));
        for (int i = 0; i < 16; i++)
        {
            int idx = (int)(bits >> (2 * i) & 3);
            block[i * 4] = (byte)pal[idx, 2]; block[i * 4 + 1] = (byte)pal[idx, 1]; block[i * 4 + 2] = (byte)pal[idx, 0]; block[i * 4 + 3] = (byte)pal[idx, 3];
        }
    }

    private static void DecodeAlphaBlock(byte[] d, int o, byte[] outv)
    {
        int a0 = d[o], a1 = d[o + 1];
        var v = new int[8]; v[0] = a0; v[1] = a1;
        if (a0 > a1) for (int i = 1; i <= 6; i++) v[1 + i] = ((7 - i) * a0 + i * a1) / 7;
        else { for (int i = 1; i <= 4; i++) v[1 + i] = ((5 - i) * a0 + i * a1) / 5; v[6] = 0; v[7] = 255; }
        ulong bits = 0;
        for (int i = 0; i < 6; i++) bits |= (ulong)d[o + 2 + i] << (8 * i);
        for (int i = 0; i < 16; i++) outv[i] = (byte)v[(int)(bits >> (3 * i) & 7)];
    }

    // ------------------------------------------------------------------ encode (BGRA → DXT1 / DXT5 / A8R8G8B8, with mips)
    public static (byte[] data, int levels) Encode(byte[] bgra, int width, int height, TexFormat fmt, bool mips)
    {
        if (fmt is not (TexFormat.DXT1 or TexFormat.DXT5 or TexFormat.A8R8G8B8))
            throw new NotSupportedException($"Encoding {fmt} is not supported (use DXT1, DXT5 or A8R8G8B8).");

        var ms = new MemoryStream();
        var cur = bgra; int w = width, h = height, levels = 0;
        while (true)
        {
            var enc = fmt == TexFormat.A8R8G8B8 ? cur : EncodeBlocks(cur, w, h, fmt);
            ms.Write(enc, 0, enc.Length); levels++;
            if (!mips || (w == 1 && h == 1)) break;
            (cur, w, h) = Downsample(cur, w, h);
        }
        return (ms.ToArray(), levels);
    }

    private static (byte[] px, int w, int h) Downsample(byte[] src, int w, int h)
    {
        int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
        var dst = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
                for (int c = 0; c < 4; c++)
                {
                    int x0 = Math.Min(w - 1, x * 2), x1 = Math.Min(w - 1, x * 2 + 1), y0 = Math.Min(h - 1, y * 2), y1 = Math.Min(h - 1, y * 2 + 1);
                    dst[(y * nw + x) * 4 + c] = (byte)((src[(y0 * w + x0) * 4 + c] + src[(y0 * w + x1) * 4 + c] + src[(y1 * w + x0) * 4 + c] + src[(y1 * w + x1) * 4 + c] + 2) / 4);
                }
        return (dst, nw, nh);
    }

    private static byte[] EncodeBlocks(byte[] px, int w, int h, TexFormat fmt)
    {
        int bw = Math.Max(1, (w + 3) / 4), bh = Math.Max(1, (h + 3) / 4), bb = BlockBytes(fmt);
        var res = new byte[bw * bh * bb];
        var blk = new byte[64];
        for (int by = 0; by < bh; by++)
            for (int bx = 0; bx < bw; bx++)
            {
                for (int py = 0; py < 4; py++)
                    for (int pxl = 0; pxl < 4; pxl++)
                    {
                        int X = Math.Min(w - 1, bx * 4 + pxl), Y = Math.Min(h - 1, by * 4 + py);
                        Array.Copy(px, (Y * w + X) * 4, blk, (py * 4 + pxl) * 4, 4);
                    }
                int o = (by * bw + bx) * bb;
                if (fmt == TexFormat.DXT5) { EncodeAlpha(blk, res, o); EncodeColor(blk, res, o + 8); }
                else EncodeColor(blk, res, o);
            }
        return res;
    }

    private static int To565(int r, int g, int b) => (r * 31 + 127) / 255 << 11 | (g * 63 + 127) / 255 << 5 | (b * 31 + 127) / 255;

    private static void EncodeColor(byte[] blk, byte[] dst, int o)
    {
        int minR = 255, minG = 255, minB = 255, maxR = 0, maxG = 0, maxB = 0;
        for (int i = 0; i < 16; i++)
        {
            int b = blk[i * 4], g = blk[i * 4 + 1], r = blk[i * 4 + 2];
            minR = Math.Min(minR, r); minG = Math.Min(minG, g); minB = Math.Min(minB, b);
            maxR = Math.Max(maxR, r); maxG = Math.Max(maxG, g); maxB = Math.Max(maxB, b);
        }
        int ir = (maxR - minR) >> 4, ig = (maxG - minG) >> 4, ib = (maxB - minB) >> 4;      // inset the box a little
        maxR -= ir; maxG -= ig; maxB -= ib; minR += ir; minG += ig; minB += ib;
        int c0 = To565(maxR, maxG, maxB), c1 = To565(minR, minG, minB);
        if (c0 < c1) (c0, c1) = (c1, c0);
        uint bits = 0;
        if (c0 != c1)
        {
            Rgb565(c0, out int r0, out int g0, out int b0); Rgb565(c1, out int r1, out int g1, out int b1);
            var pr = new[] { r0, r1, (2 * r0 + r1) / 3, (r0 + 2 * r1) / 3 };
            var pg = new[] { g0, g1, (2 * g0 + g1) / 3, (g0 + 2 * g1) / 3 };
            var pb = new[] { b0, b1, (2 * b0 + b1) / 3, (b0 + 2 * b1) / 3 };
            for (int i = 0; i < 16; i++)
            {
                int b = blk[i * 4], g = blk[i * 4 + 1], r = blk[i * 4 + 2], best = 0, bd = int.MaxValue;
                for (int k = 0; k < 4; k++)
                {
                    int dr = r - pr[k], dg = g - pg[k], db = b - pb[k], dd = dr * dr + dg * dg + db * db;
                    if (dd < bd) { bd = dd; best = k; }
                }
                bits |= (uint)best << (2 * i);
            }
        }
        dst[o] = (byte)c0; dst[o + 1] = (byte)(c0 >> 8); dst[o + 2] = (byte)c1; dst[o + 3] = (byte)(c1 >> 8);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.AsSpan(o + 4), bits);
    }

    private static void EncodeAlpha(byte[] blk, byte[] dst, int o)
    {
        int mn = 255, mx = 0;
        for (int i = 0; i < 16; i++) { int a = blk[i * 4 + 3]; mn = Math.Min(mn, a); mx = Math.Max(mx, a); }
        var v = new int[8]; v[0] = mx; v[1] = mn;                           // a0 > a1: 8 interpolated values
        for (int i = 1; i <= 6; i++) v[1 + i] = ((7 - i) * mx + i * mn) / 7;
        ulong bits = 0;
        if (mx != mn)
            for (int i = 0; i < 16; i++)
            {
                int a = blk[i * 4 + 3], best = 0, bd = int.MaxValue;
                for (int k = 0; k < 8; k++) { int dd = Math.Abs(a - v[k]); if (dd < bd) { bd = dd; best = k; } }
                bits |= (ulong)best << (3 * i);
            }
        dst[o] = (byte)mx; dst[o + 1] = (byte)mn;
        for (int i = 0; i < 6; i++) dst[o + 2 + i] = (byte)(bits >> (8 * i));
    }

    // ------------------------------------------------------------------ DDS container (legacy header)
    public static byte[] WriteDds(int width, int height, int levels, TexFormat fmt, byte[] data)
    {
        var ms = new MemoryStream(); var bw = new BinaryWriter(ms);
        bool block = IsBlock(fmt);
        uint flags = 0x1 | 0x2 | 0x4 | 0x1000 | (block ? 0x80000u : 0x8u) | (levels > 1 ? 0x20000u : 0u);
        bw.Write(0x20534444); bw.Write(124); bw.Write(flags); bw.Write(height); bw.Write(width);
        bw.Write(block ? LevelSize(fmt, width, height) : width * BytesPerPixel(fmt));
        bw.Write(0); bw.Write(levels);
        for (int i = 0; i < 11; i++) bw.Write(0);
        bw.Write(32);
        switch (fmt)
        {
            case TexFormat.A8R8G8B8: bw.Write(0x41); bw.Write(0); bw.Write(32); bw.Write(0x00FF0000); bw.Write(0x0000FF00); bw.Write(0x000000FF); bw.Write(unchecked((int)0xFF000000)); break;
            case TexFormat.X8R8G8B8: bw.Write(0x40); bw.Write(0); bw.Write(32); bw.Write(0x00FF0000); bw.Write(0x0000FF00); bw.Write(0x000000FF); bw.Write(0); break;
            case TexFormat.A8B8G8R8: bw.Write(0x41); bw.Write(0); bw.Write(32); bw.Write(0x000000FF); bw.Write(0x0000FF00); bw.Write(0x00FF0000); bw.Write(unchecked((int)0xFF000000)); break;
            case TexFormat.A1R5G5B5: bw.Write(0x41); bw.Write(0); bw.Write(16); bw.Write(0x7C00); bw.Write(0x03E0); bw.Write(0x001F); bw.Write(0x8000); break;
            case TexFormat.A8: bw.Write(0x2); bw.Write(0); bw.Write(8); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0xFF); break;
            case TexFormat.L8: bw.Write(0x20000); bw.Write(0); bw.Write(8); bw.Write(0xFF); bw.Write(0); bw.Write(0); bw.Write(0); break;
            default: bw.Write(0x4); bw.Write((uint)fmt); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); break;   // FourCC
        }
        bw.Write(0x1000 | (levels > 1 ? 0x400008 : 0)); bw.Write(0); bw.Write(0); bw.Write(0);   // caps, caps2..4
        bw.Write(0);                                                                      // reserved2
        bw.Write(data);
        return ms.ToArray();
    }

    /// <summary>Reads width/height/levels/format and the raw level data of a legacy-header DDS written by <see cref="WriteDds"/> (or DXT/uncompressed DDS files in general).</summary>
    public static (int w, int h, int levels, TexFormat fmt, byte[] data) ReadDds(byte[] dds)
    {
        if (dds.Length < 128 || BinaryPrimitives.ReadUInt32LittleEndian(dds) != 0x20534444) throw new InvalidDataException("Not a DDS file.");
        int h = BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(12)), w = BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(16));
        int levels = Math.Max(1, BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(28)));
        uint pfFlags = BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(80)), four = BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(84));
        int bits = BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(88));
        TexFormat f;
        if ((pfFlags & 4) != 0) f = (TexFormat)four;
        else if ((pfFlags & 0x2) != 0) f = TexFormat.A8;
        else if ((pfFlags & 0x20000) != 0) f = TexFormat.L8;
        else if (bits == 16) f = TexFormat.A1R5G5B5;
        else f = (pfFlags & 1) != 0 ? TexFormat.A8R8G8B8 : TexFormat.X8R8G8B8;
        return (w, h, levels, f, dds.AsSpan(128).ToArray());
    }
}
