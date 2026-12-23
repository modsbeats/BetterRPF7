using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using BetterRPF7.Core.Imaging;
using CodeWalker.GameFiles;
using CodeWalker.Utils;

namespace BetterRPF7.Services;

public sealed record TexInfo(string Name, int Width, int Height, string Format, int Mips, BitmapSource? Image, string? Error)
{
    public override string ToString() => Error == null ? $"{Name}  ({Width}×{Height} {Format})" : $"{Name}  (error)";
}

public static class TextureService
{
    public static List<TexInfo> Load(YtdFile ytd)
    {
        var res = new List<TexInfo>();
        var items = ytd.TextureDict?.Textures?.data_items;
        if (items == null) return res;
        foreach (var t in items) res.Add(Decode(t));
        return res;
    }

    /// <summary>Decodes a standalone .dds file.</summary>
    public static TexInfo FromDds(string name, byte[] dds)
    {
        try { return Decode(DDSIO.GetTexture(dds), name); }
        catch (Exception ex) { return new TexInfo(name, 0, 0, "?", 0, null, ex.Message); }
    }

    public static TexInfo Decode(Texture t, string? nameOverride = null)
    {
        string name = nameOverride ?? t.Name ?? "(unnamed)";
        string? firstError = null;
        try
        {
            int w = t.Width, h = t.Height;
            var px = DDSIO.GetPixels(t, 0);                 // 32-bit BGRA
            if (px == null || px.Length < w * h * 4) throw new InvalidDataException("Pixel buffer smaller than expected.");
            return Make(name, t, w, h, px, null);
        }
        catch (Exception ex) { firstError = ex.Message; }

        // CodeWalker could not open it: decode the raw level data ourselves
        try
        {
            var data = t.Data?.FullData ?? throw new InvalidDataException("The texture has no pixel data.");
            var px = DdsCodec.DecodeToBgra(data, t.Width, t.Height, (TexFormat)(uint)t.Format);
            return Make(name, t, t.Width, t.Height, px, null);
        }
        catch (Exception ex)
        {
            return new TexInfo(name, t.Width, t.Height, t.Format.ToString(), t.Levels, null, $"{ex.Message} (CodeWalker: {firstError})");
        }
    }

    private static TexInfo Make(string name, Texture t, int w, int h, byte[] px, string? err)
    {
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
        bmp.Freeze();
        return new TexInfo(name, w, h, t.Format.ToString(), t.Levels, bmp, err);
    }

    /// <summary>DDS bytes of a texture; when DDSIO fails the stored level data is wrapped in a plain DDS header.</summary>
    public static byte[] GetDdsBytes(Texture t)
    {
        try { var d = DDSIO.GetDDSFile(t); if (d != null && d.Length > 128) return d; }
        catch { /* fall through */ }
        var data = t.Data?.FullData ?? throw new InvalidDataException($"Texture '{t.Name}' has no pixel data.");
        return DdsCodec.WriteDds(t.Width, t.Height, Math.Max(1, (int)t.Levels), (TexFormat)(uint)t.Format, data);
    }

    /// <summary>
    /// Turns PNG / JPG / BMP into a compressed DDS with a full mip chain: DXT5 when the image has transparency, DXT1 otherwise.
    /// </summary>
    public static byte[] BuildDdsFromImage(byte[] imageFile)
    {
        var src = FromImageFile(imageFile) ?? throw new InvalidDataException("Unsupported image file.");
        var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight;
        var px = new byte[w * h * 4];
        bgra.CopyPixels(px, w * 4, 0);
        bool alpha = false;
        for (int i = 3; i < px.Length; i += 4) if (px[i] < 255) { alpha = true; break; }
        var fmt = alpha ? TexFormat.DXT5 : TexFormat.DXT1;
        var (data, levels) = DdsCodec.Encode(px, w, h, fmt, true);
        return DdsCodec.WriteDds(w, h, levels, fmt, data);
    }

    public static BitmapSource? ToBitmapSource(byte[] data) => FromImageFile(data);

    public static BitmapSource? FromImageFile(byte[] data)
    {
        try
        {
            var bd = BitmapDecoder.Create(new MemoryStream(data), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var f = bd.Frames[0]; f.Freeze(); return f;
        }
        catch { return null; }
    }
}
