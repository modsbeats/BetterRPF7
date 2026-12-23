using System.Xml;
using BetterRPF7.Core.Audio;
using BetterRPF7.Core.Model;
using System.IO;
using BetterRPF7.Core.Tools;
using CodeWalker.Core.Utils;
using CodeWalker.GameFiles;

namespace BetterRPF7.Services;

public sealed record XmlExportResult(string XmlText, string SuggestedFileName, List<string> Warnings);
public sealed record XmlImportResult(byte[] FileBytes, string SuggestedFileName, List<string> Warnings);

/// <summary>
/// Everything that moves a resource between platforms or to/from XML.
///   PC Legacy / PC Enhanced : CodeWalker reads it directly (CodeWalker detects Gen8 vs Gen9 from the resource).
///   Xbox 360 / PS3          : GTAConverter (normal mode) converts the whole resource to a PC Gen8 file first, so every
///                             PC feature (3D, textures, maps, typ, PSO, nodes, clips, XML) works on console data too.
///   PC -> console           : the reverse; XML import builds a Gen8 file with CodeWalker, then GTAConverter writes the
///                             Xbox 360 (LZX through xcompress) or PS3 (zlib) resource.
/// Types GTAConverter cannot convert in a direction are reported with its own message; nothing is silently faked.
/// </summary>
public sealed class XmlService
{
    private readonly AppSettings _settings;
    private readonly Action<string> _log;

    public XmlService(AppSettings settings, Action<string> log) { _settings = settings; _log = log; }

    public ResourceConverter Converter()
    {
        var exe = _settings.ToolPath(_settings.GtaConverterExe, "GTAConverter.exe");
        if (exe == "") throw new FileNotFoundException("GTAConverter.exe not found. Set it in Settings → Tools.");
        return new ResourceConverter(new GtaConverterBridge(exe) { HelperSourceDir = Path.Combine(AppContext.BaseDirectory, "tools") }, _log);
    }

    // ------------------------------------------------------------------ reading as a PC resource

    /// <summary>The node as a CodeWalker-readable PC resource (entry + decompressed payload). Console nodes are converted first.</summary>
    public async Task<(RpfFileEntry entry, byte[] data, List<string> warnings)> GetPcResourceAsync(RpfNode node, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        if (node.Platform is GamePlatform.PcLegacy or GamePlatform.PcEnhanced)
        {
            var cw = (CodeWalkerArchive)node.Archive!;
            var ed = cw.GetEntryAndData(node) ?? throw new InvalidDataException("Could not read " + node.Name);
            return (ed.entry, ed.data, warnings);
        }

        if (node.Kind != RpfNodeKind.Resource)    // binary files (AWC, text...) have no PC/console conversion
        {
            var raw = node.Archive!.Extract(node);
            string nm = node.Name;
            if (nm.EndsWith(".xpdb", StringComparison.OrdinalIgnoreCase) || nm.EndsWith(".cpdb", StringComparison.OrdinalIgnoreCase))
                nm = Path.ChangeExtension(nm, ".ypdb");                 // console pose-matcher files: same file, CodeWalker looks at the PC name
            if (LooksLikePso(raw) && !HasMetaName(nm)) nm = Path.ChangeExtension(nm, ".pso");      // a PSO is recognised by its "PSIN" magic, whatever the extension
            var fe = new RpfBinaryFileEntry { Name = nm, NameLower = nm.ToLowerInvariant() };
            return (fe, raw, warnings);
        }
        var res = await Converter().ConvertNodeAsync(node, GamePlatform.PcLegacy, ct);
        warnings.AddRange(res.Warnings);
        return FromPcContainer(res.Bytes, res.FileName, warnings);
    }

    public static (RpfFileEntry entry, byte[] data, List<string> warnings) FromPcContainer(byte[] container, string name, List<string> warnings)
    {
        var bytes = (byte[])container.Clone();
        var entry = RpfFile.CreateResourceFileEntry(ref bytes, 0);
        entry.Name = name; entry.NameLower = name.ToLowerInvariant();
        return (entry, ResourceBuilder.Decompress(bytes), warnings);
    }

    // ------------------------------------------------------------------ whole-file conversion

    /// <summary>Complete resource file (RSC7 header + stored payload) of a node, in its own platform's layout.</summary>
    public byte[] GetContainer(RpfNode node)
    {
        if (node.Kind != RpfNodeKind.Resource) throw new NotSupportedException($"'{node.Name}' is not a resource file.");
        if (node.Platform.IsConsole()) return node.Archive!.ExtractRaw(node);

        var cw = (CodeWalkerArchive)node.Archive!;
        var ed = cw.GetEntryAndData(node) ?? throw new InvalidDataException("Could not read " + node.Name);
        return ResourceBuilder.AddResourceHeader((RpfResourceFileEntry)ed.entry, ResourceBuilder.Compress(ed.data));
    }

    /// <summary>Converts an opened node to any platform. PC Enhanced (Gen9) is produced from Gen8 with CodeWalker.Core.</summary>
    public async Task<ConvertResult> ConvertNodeAsync(RpfNode node, GamePlatform target, CancellationToken ct = default)
    {
        if (node.Platform == GamePlatform.PcEnhanced && target != GamePlatform.PcEnhanced)
            throw new NotSupportedException("Gen9 (Enhanced) resources cannot be converted back to Gen8 or to consoles: no converter exists for that direction.");
        var container = GetContainer(node);
        return await ConvertContainerAsync(container, node.Name, node.Platform, target, ct);
    }

    /// <summary>Converts a resource file from disk (platform taken from its .y??/.x??/.c?? extension).</summary>
    public async Task<ConvertResult> ConvertFileAsync(string path, GamePlatform target, CancellationToken ct = default)
    {
        var name = Path.GetFileName(path);
        return await ConvertContainerAsync(await File.ReadAllBytesAsync(path, ct), name, ResourceConverter.PlatformOfName(name), target, ct);
    }

    private async Task<ConvertResult> ConvertContainerAsync(byte[] container, string name, GamePlatform source, GamePlatform target, CancellationToken ct)
    {
        var warnings = new List<string>();
        bool toGen9 = target == GamePlatform.PcEnhanced;
        var step = toGen9 ? GamePlatform.PcLegacy : target;

        ConvertResult r;
        if (source is GamePlatform.PcLegacy or GamePlatform.PcEnhanced && step == GamePlatform.PcLegacy)
            r = new ConvertResult(container, ResourceConverter.NameFor(name, GamePlatform.PcLegacy), GamePlatform.PcLegacy, new List<string>());
        else
            r = await Converter().ConvertAsync(container, name, step, ct);
        warnings.AddRange(r.Warnings);

        if (!toGen9) return r with { Warnings = warnings };

        var ext = Path.GetExtension(r.FileName).ToLowerInvariant();
        var g9 = Gen9Converter.TryConvert(r.Bytes, ext, false);
        if (g9 == null) { warnings.Add($"'{ext}' has no Gen9 conversion in CodeWalker.Core; written as Gen8."); return r with { Warnings = warnings }; }
        warnings.Add("Converted Gen8 → Gen9 with CodeWalker.Core.");
        return new ConvertResult(g9, r.FileName, GamePlatform.PcEnhanced, warnings);
    }

    /// <summary>Takes a PC resource container produced by an edit (e.g. ytd.Save()) to the platform of the archive it goes back into.</summary>
    public async Task<ConvertResult> ToPlatformAsync(byte[] pcContainer, string pcName, GamePlatform target, CancellationToken ct = default)
    {
        if (target is GamePlatform.PcLegacy or GamePlatform.PcEnhanced)
            return new ConvertResult(pcContainer, pcName, target, new List<string>());   // stays in its own PC generation
        return await Converter().ConvertAsync(pcContainer, pcName, target, ct);
    }

    // ------------------------------------------------------------------ XML export / import

    /// <param name="outputFolder">When set (textures, audio), CodeWalker also writes the DDS / WAV files into outputFolder\&lt;shortname&gt;.</param>
    public async Task<XmlExportResult> ExportAsync(RpfNode node, CancellationToken ct = default, string outputFolder = "")
    {
        var (entry, data, warnings) = await GetPcResourceAsync(node, ct);
        if (entry.Name.EndsWith(".rel", StringComparison.OrdinalIgnoreCase)) CheckRel(entry.Name, data);
        string xml, fn;
        try { xml = MetaXml.GetXml(entry, data, out fn, outputFolder); }
        catch (NullReferenceException)
        {
            if (entry.Name.EndsWith(".awc", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Note: CodeWalker cannot serialise '{entry.Name}' (console / XMA / music stream), so a stream listing was written instead; it cannot be imported back.");
                return new XmlExportResult(BuildAwcListingXml(entry.Name, data, node.Platform), entry.Name + ".xml", warnings);
            }
            throw new InvalidOperationException($"CodeWalker could not serialise '{entry.Name}': it met a stream or chunk it cannot handle.");
        }
        if (string.IsNullOrEmpty(xml)) throw new NotSupportedException($"CodeWalker has no XML exporter for '{Path.GetExtension(entry.Name)}'.");

        // CodeWalker swallows errors while writing DDS files; make sure every texture really is in the folder.
        if (!string.IsNullOrEmpty(outputFolder) && Path.GetExtension(entry.Name).Equals(".ytd", StringComparison.OrdinalIgnoreCase))
        {
            var ytd = RpfFile.GetFile<YtdFile>(entry, data);
            var items = ytd?.TextureDict?.Textures?.data_items;
            if (items != null)
            {
                Directory.CreateDirectory(outputFolder);
                foreach (var t in items)
                {
                    var path = Path.Combine(outputFolder, t.Name + ".dds");
                    if (File.Exists(path) && new FileInfo(path).Length > 128) continue;
                    try { File.WriteAllBytes(path, TextureService.GetDdsBytes(t)); warnings.Add($"{t.Name}.dds written with the built-in DDS writer."); }
                    catch (Exception ex) { warnings.Add($"{t.Name}: could not be exported ({ex.Message})"); }
                }
            }
        }
        return new XmlExportResult(xml, fn, warnings);
    }

    /// <summary>Builds a resource for <paramref name="target"/> from a CodeWalker XML file.</summary>
    public async Task<XmlImportResult> ImportAsync(string xmlPath, GamePlatform target, CancellationToken ct = default)
    {
        var doc = new XmlDocument();
        doc.Load(xmlPath);

        string lower = Path.GetFileName(xmlPath).ToLowerInvariant();
        var fmt = XmlMeta.GetXMLFormat(lower, out int trim);
        string baseName = Path.GetFileName(xmlPath);
        baseName = baseName.Substring(0, baseName.Length - trim);           // "x.ydr.xml" -> "x.ydr"
        // CodeWalker's convention: textures / audio live in <folder of the xml>\<file name without extension>
        string assetFolder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(xmlPath)) ?? "", Path.GetFileNameWithoutExtension(baseName));
        if (fmt == MetaFormat.Ytd)
        {
            var missing = new List<string>();
            foreach (XmlNode fnNode in doc.SelectNodes("//FileName") ?? throw new InvalidDataException("Invalid XML"))
                if (!File.Exists(Path.Combine(assetFolder, fnNode.InnerText.Trim()))) missing.Add(fnNode.InnerText.Trim());
            if (missing.Count > 0)
                throw new FileNotFoundException($"{missing.Count} texture file(s) are missing in '{assetFolder}': {string.Join(", ", missing.Take(6))}{(missing.Count > 6 ? ", …" : "")}.\nThe DDS files must be in a folder named like the dictionary, next to the XML.");
        }
        if (fmt is MetaFormat.AudioRel or MetaFormat.Ypdb or MetaFormat.Mrf) ForceByteOrder(doc, target.IsConsole());   // consoles store these big endian
        byte[]? pc = XmlMeta.GetData(doc, fmt, assetFolder);                // Gen8 PC resource file
        if (pc == null) throw new InvalidDataException("CodeWalker could not build a file from this XML.");

        // Files that are not RSC7 resources (AWC, audio .rel, pose matcher, move network, shaders, PSO...): nothing to convert through
        // GTAConverter. The ones that exist on consoles in big-endian get the byte order of the platform asked for.
        if (fmt is MetaFormat.Awc or MetaFormat.AudioRel or MetaFormat.Ypdb or MetaFormat.Mrf or MetaFormat.Fxc or MetaFormat.Heightmap or MetaFormat.CacheFile or MetaFormat.PSO)
        {
            var warn = new List<string>();
            string outName = baseName;
            if (fmt == MetaFormat.Ypdb && target.IsConsole()) outName = Path.ChangeExtension(baseName, target == GamePlatform.Xbox360 ? ".xpdb" : ".cpdb");
            if (fmt == MetaFormat.Fxc && target.IsConsole()) warn.Add("The XML of a PC shader file builds a PC (DXBC) shader file; console shaders are replaced with the Unpack / Pack shader tools.");
            return new XmlImportResult(pc, outName, warn);
        }

        var r = await ConvertContainerAsync(pc, baseName, GamePlatform.PcLegacy, target, ct);
        return new XmlImportResult(r.Bytes, r.FileName, r.Warnings);
    }

    /// <summary>PSO files (.ymt, .ymf, .pso...) start with the 4 characters "PSIN"; their numbers are big endian on every platform.</summary>
    public static bool LooksLikePso(byte[] d) => d.Length >= 8 && d[0] == (byte)'P' && d[1] == (byte)'S' && d[2] == (byte)'I' && d[3] == (byte)'N';

    private static bool HasMetaName(string name) =>
        name.EndsWith(".ymt", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ymf", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".pso", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".ymap", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ytyp", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".cut", StringComparison.OrdinalIgnoreCase);

    /// <summary>Sets &lt;BigEndian value="..."/&gt; at the root of an XML of a file that exists in both byte orders (audio .rel, .ypdb, .mrf).</summary>
    private static void ForceByteOrder(XmlDocument doc, bool bigEndian)
    {
        var root = doc.DocumentElement; if (root == null) return;
        var node = root.SelectSingleNode("BigEndian") as XmlElement;
        if (node == null)
        {
            if (!bigEndian) return;
            node = doc.CreateElement("BigEndian"); root.AppendChild(node);
        }
        node.SetAttribute("value", bigEndian ? "true" : "false");
    }

    // ------------------------------------------------------------------ audio: XML + WAV folder

    /// <summary>
    /// AWC export that cannot crash on undecodable streams. CodeWalker's own exporter calls GetWavFile() for every stream outside
    /// its try/catch and throws NullReferenceException on codecs it cannot decode (XMA, MP3, damaged chunks). Here the XML is
    /// written without audio and each WAV is produced separately: CodeWalker first, then <paramref name="wavProvider"/>
    /// (e.g. vgmstream), then the built-in PCM / IMA decoder. Streams nothing can decode are reported as warnings.
    /// </summary>
    public async Task<XmlExportResult> ExportAwcAsync(RpfNode node, string wavFolder, Func<int, Task<byte[]?>>? wavProvider = null, CancellationToken ct = default, byte[]? fullMixWav = null)
    {
        var warnings = new List<string>();
        var data = node.Archive!.Extract(node);

        // 1. XML text. CodeWalker's AWC serialiser throws on console files, XMA / MP3 streams and music (multichannel) containers:
        //    in that case write our own listing of the streams instead of failing the whole export.
        XmlExportResult r;
        try { r = await ExportAsync(node, ct, ""); warnings.AddRange(r.Warnings); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"Note: CodeWalker cannot write the XML of '{node.Name}' ({ex.Message}), so a stream listing was written instead (it documents the file; it cannot be imported back). The audio files were exported normally.");
            r = new XmlExportResult(BuildAwcListingXml(node.Name, data, node.Platform), node.Name + ".xml", warnings);
        }

        AwcFile? awc = null;
        if (!node.Platform.IsConsole())
        {
            try { awc = RpfFile.GetFile<AwcFile>(new RpfBinaryFileEntry { Name = node.Name, NameLower = node.Name.ToLowerInvariant() }, data); }
            catch (Exception ex) { warnings.Add("CodeWalker could not list the streams: " + ex.Message); }
        }

        AwcContainer? fallback = null;
        try { fallback = AwcContainer.Parse(data); } catch { /* music / encrypted: handled below */ }

        Directory.CreateDirectory(wavFolder);

        // 2a. CodeWalker listed the streams (PC sound packs)
        if (awc?.Streams != null && awc.Streams.Length > 0)
        {
            for (int i = 0; i < awc.Streams.Length; i++)
            {
                var st = awc.Streams[i];
                if (st == null || st.Hash == 0) continue;                       // the multichannel container itself has no audio file
                string baseName = (st.Name ?? "0x0").Replace("/", "").Replace("\\", "");
                byte[]? bytes = null; string fname;
                if (st.MidiChunk != null) { fname = baseName + ".midi"; bytes = st.MidiChunk.Data; }
                else
                {
                    fname = baseName + ".wav";
                    try { var w = st.GetWavFile(); if (w != null && w.Length > 44) bytes = w; } catch { }
                    if (bytes == null && wavProvider != null) { try { bytes = await wavProvider(i); } catch { } }
                    if (bytes == null && fallback != null && i < fallback.Streams.Count) { try { bytes = AwcPcDecoder.ToWav(fallback, fallback.Streams[i]); } catch { } }
                }
                if (bytes == null || bytes.Length == 0) { warnings.Add($"{fname}: this stream could not be decoded, its audio file was not written."); continue; }
                await File.WriteAllBytesAsync(Path.Combine(wavFolder, fname), bytes, ct);
            }
            return r with { Warnings = warnings };
        }

        // 2b. console sound pack (PS3 MP3 / Xbox 360 XMA2 streams): one WAV per stream through the provider (vgmstream)
        if (fallback != null && fallback.Streams.Count > 0)
        {
            for (int i = 0; i < fallback.Streams.Count; i++)
            {
                string fname = $"{fallback.Streams[i].Id:X8}.wav";
                byte[]? bytes = null;
                if (wavProvider != null) { try { bytes = await wavProvider(i); } catch (Exception ex) { warnings.Add($"{fname}: {ex.Message}"); } }
                if (bytes == null) { try { bytes = AwcPcDecoder.ToWav(fallback, fallback.Streams[i]); } catch { } }
                if (bytes == null || bytes.Length == 0) { warnings.Add($"{fname}: this stream could not be decoded (needs vgmstream), its audio file was not written."); continue; }
                await File.WriteAllBytesAsync(Path.Combine(wavFolder, fname), bytes, ct);
            }
            return r with { Warnings = warnings };
        }

        // 2c. streamed music / cutscene mix (several channels interleaved in one blocked stream): full mix + one mono WAV per channel
        var music = AwcMusicInfo.TryRead(data);
        if (music != null)
        {
            string shortName = Path.GetFileNameWithoutExtension(node.Name);
            if (fullMixWav == null || fullMixWav.Length < 44)
            {
                warnings.Add("The full mix could not be decoded (vgmstream is needed for XMA2 / MP3 music), so no audio file was written.");
                return r with { Warnings = warnings };
            }
            await File.WriteAllBytesAsync(Path.Combine(wavFolder, shortName + "_fullmix.wav"), fullMixWav, ct);
            var split = WavTools.SplitChannels(fullMixWav);
            if (split == null) warnings.Add("The decoded mix is not 16-bit PCM, so only the full mix was written.");
            else if (split.Count != music.Channels.Count)
                warnings.Add($"The mix has {split.Count} audio channel(s) but the file describes {music.Channels.Count}: only the full mix was written.");
            else
                for (int c = 0; c < split.Count; c++)
                    await File.WriteAllBytesAsync(Path.Combine(wavFolder, $"{music.Channels[c].Hash:X8}_ch{c}.wav"), split[c], ct);
            return r with { Warnings = warnings };
        }

        warnings.Add("No streams could be listed, so only the XML was written.");
        return r with { Warnings = warnings };
    }

    /// <summary>
    /// Audio .rel files: PC (little endian) and console (big endian, Xbox 360 / PS3) are both read by CodeWalker's RelFile. Say clearly when the
    /// bytes are neither (for example an entry exported raw from a PC archive that is still encrypted).
    /// </summary>
    private static void CheckRel(string name, byte[] data)
    {
        if (data.Length < 16) throw new InvalidDataException($"'{name}' is too small to be a .rel file.");
        uint le = BitConverter.ToUInt32(data, 0), be = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data);
        bool Plausible(uint v) => v is > 0 and < 2000;                         // the first word is the file type (4, 54, 149...)
        if (Plausible(le) || Plausible(be)) return;
        throw new InvalidDataException($"'{name}' does not look like a .rel file: its first word is 0x{le:X8}. It is probably still encrypted (a PC archive entry exported raw): extract it from the archive with the keys loaded, or use the normal Extract command.");
    }

    /// <summary>XML of a streamed XMA2 music AWC: one item per channel with the .xma file that "Import XML + folder" reads back.</summary>
    public static string BuildXmaMusicXml(string name, GamePlatform platform, XmaMusicAwc x)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine($"<AwcMusic Name=\"{System.Security.SecurityElement.Escape(name)}\" Platform=\"{platform.DisplayName()}\" Codec=\"XMA2\" BlockSize=\"{x.BlockSize}\" BlockCount=\"{x.BlockCount}\">");
        sb.AppendLine("  <!-- Replace a channel file with another mono XMA2 (.xma) and use Import XML + folder. Unchanged channels are kept as they are. -->");
        sb.AppendLine("  <Channels>");
        foreach (var c in x.Channels)
            sb.AppendLine($"    <Item Hash=\"0x{c.Hash:X8}\" SampleRate=\"{c.SampleRate}\" Samples=\"{c.Samples}\" Frames=\"{c.TotalFrames}\" File=\"{c.Hash:X8}.xma\" />");
        sb.AppendLine("  </Channels>");
        sb.AppendLine("</AwcMusic>");
        return sb.ToString();
    }

    /// <summary>Plain XML description of an AWC (stream ids, codecs, lengths) for files CodeWalker cannot serialise.</summary>
    public static string BuildAwcListingXml(string name, byte[] data, GamePlatform platform)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine($"<AwcListing Name=\"{System.Security.SecurityElement.Escape(name)}\" Platform=\"{platform.DisplayName()}\" Note=\"Written by BetterRPF7; CodeWalker cannot serialise this file. Informational only.\">");
        try
        {
            var pack = AwcContainer.Parse(data);
            sb.AppendLine($"  <Kind>SoundPack</Kind>");
            sb.AppendLine($"  <ByteOrder>{(pack.BigEndian ? "BigEndian" : "LittleEndian")}</ByteOrder>");
            sb.AppendLine("  <Streams>");
            foreach (var st in pack.Streams)
            {
                var f = pack.FormatOf(st);
                sb.AppendLine($"    <Item Id=\"0x{st.Id:X8}\" Codec=\"0x{(f?.Codec ?? 0):X2}\" SampleRate=\"{f?.SampleRate ?? 0}\" Samples=\"{f?.Samples ?? 0}\" Chunks=\"{st.Chunks.Count}\" FileName=\"{st.Id:X8}.wav\" />");
            }
            sb.AppendLine("  </Streams>");
        }
        catch
        {
            var m = AwcMusicInfo.TryRead(data);
            if (m != null)
            {
                sb.AppendLine("  <Kind>Music</Kind>");
                sb.AppendLine($"  <ByteOrder>{(m.BigEndian ? "BigEndian" : "LittleEndian")}</ByteOrder>");
                sb.AppendLine($"  <Encrypted>{m.Encrypted.ToString().ToLowerInvariant()}</Encrypted>");
                sb.AppendLine($"  <BlockCount>{m.BlockCount}</BlockCount>");
                sb.AppendLine("  <Channels>");
                foreach (var c in m.Channels)
                    sb.AppendLine($"    <Item Hash=\"0x{c.Hash:X8}\" Codec=\"{c.CodecName}\" SampleRate=\"{c.SampleRate}\" Samples=\"{c.Samples}\" />");
                sb.AppendLine("  </Channels>");
            }
            else sb.AppendLine("  <Kind>Unknown</Kind>");
        }
        sb.AppendLine("</AwcListing>");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ audio: add a new stream to an AWC

    /// <summary>
    /// Adds a stream built from a mono 16-bit PCM WAV: the AWC is exported to XML (with its WAV files), an item is cloned
    /// from an existing stream, renamed to point at the new WAV, and the AWC is rebuilt through CodeWalker's XML importer.
    /// </summary>
    public async Task<byte[]> AddAwcStreamAsync(RpfNode awcNode, string wavPath, string streamName, GamePlatform archivePlatform, CancellationToken ct = default)
    {
        if (archivePlatform.IsConsole()) throw new NotSupportedException("Adding streams is available for PC AWC files only.");
        string root = Path.Combine(Path.GetTempPath(), "BetterRPF7", Guid.NewGuid().ToString("N"));
        string shortName = Path.GetFileNameWithoutExtension(awcNode.Name);
        string folder = Path.Combine(root, shortName);
        Directory.CreateDirectory(folder);

        var exp = await ExportAwcAsync(awcNode, folder, null, ct);
        var doc = new XmlDocument(); doc.LoadXml(exp.XmlText);
        XmlNode? template = null;
        foreach (XmlNode item in doc.SelectNodes("//Streams/Item")!)
            if (item.SelectSingleNode("FileName") != null && item.SelectSingleNode("FileName")!.InnerText.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) { template = item; break; }
        if (template == null) throw new InvalidDataException("This AWC has no plain stream to use as a template for the new one.");

        string safe = string.Concat(streamName.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch) && ch != '/' && ch != '\\'));
        if (safe.Length == 0) throw new ArgumentException("Invalid stream name.");
        var clone = template.CloneNode(true);
        clone.SelectSingleNode("Name")!.InnerText = safe;
        clone.SelectSingleNode("FileName")!.InnerText = safe + ".wav";
        template.ParentNode!.AppendChild(clone);
        File.Copy(wavPath, Path.Combine(folder, safe + ".wav"), true);

        string xmlPath = Path.Combine(root, shortName + ".awc.xml");
        doc.Save(xmlPath);
        var r = await ImportAsync(xmlPath, archivePlatform, ct);
        try { Directory.Delete(root, true); } catch { }
        return r.FileBytes;
    }
}
