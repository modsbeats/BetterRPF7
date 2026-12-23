using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Ribbon;
using System.Windows.Media;
using BetterRPF7.Core;
using BetterRPF7.Views;
using BetterRPF7.Core.Audio;
using BetterRPF7.Core.Console;
using BetterRPF7.Core.Crypto;
using BetterRPF7.Core.Model;
using BetterRPF7.Core.Tools;
using BetterRPF7.Services;
using CodeWalker.GameFiles;
using CodeWalker.Utils;
using Microsoft.Win32;

namespace BetterRPF7;

public sealed class RpfRow
{
    public RpfNode Node { get; }
    public RpfRow(RpfNode n) => Node = n;
    public string Name => Node.Name;
    public string Type => Node.Kind switch { RpfNodeKind.Directory => "Folder", RpfNodeKind.Rpf => "RPF", _ => Node.Extension.TrimStart('.').ToUpperInvariant() };
    public string SizeText => Node.IsDirectoryLike ? "" : Format(Node.Size);
    public string StoredText => Node.IsDirectoryLike ? "" : Format(Node.CompressedSize);
    public string PlatformText => Node.Platform.DisplayName();
    public string VersionText => Node.Kind == RpfNodeKind.Resource ? Node.ResourceVersion.ToString() : "";
    private static string Format(long b) => b >= 1 << 20 ? $"{b / 1048576.0:F1} MB" : b >= 1024 ? $"{b / 1024.0:F1} KB" : $"{b} B";
}

public partial class MainWindow : RibbonWindow
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly XmlService _xml;
    private readonly AudioService _audio;
    private readonly ObservableCollection<RpfRow> _rows = new();
    private readonly System.Windows.Media.MediaPlayer _player = new();
    private IRpfArchive? _archive;
    private string _archivePath = "";
    private bool _pcWarned, _autoSaving;
    private RpfNode? _dir;
    private string? _currentWav;
    private CancellationTokenSource? _previewCts;
    private CodeWalker.GameFiles.Skeleton? _lastSkeleton;
    private YtdFile? _ytd; private RpfNode? _ytdNode;
    private AwcFile? _awc; private AwcContainer? _cawc, _pcAwc; private AwcMusicInfo? _music; private XmaMusicAwc? _xmaMusic; private RpfNode? _awcNode; private byte[]? _awcData;
    private string _lastSkeletonName = "";

    public MainWindow()
    {
        InitializeComponent();
        FileList.ItemsSource = _rows;
        EnhancedBox.IsChecked = _settings.PcEnhanced;
        _xml = new XmlService(_settings, Log);
        _audio = new AudioService(_settings);
        AutoLoadKeys();
        var lzx = Path.Combine(AppContext.BaseDirectory, "tools", "LzxEncoderHelper.exe");
        if (File.Exists(lzx)) BetterRPF7.Core.Compression.XboxCompressor.HelperPath = lzx;
        _player.MediaFailed += (_, e) => { Log("Audio playback failed: " + e.ErrorException?.Message); StatusText.Text = "Audio playback failed: " + e.ErrorException?.Message; };
        AtomicFile.CleanTemp();
        AutoSaveBox.IsChecked = _settings.AutoSave;
        InitAudioTransport();
        CodeWalkerArchive.GtaFolderProvider = enh => _settings.GtaFolder(enh ? GamePlatform.PcEnhanced : GamePlatform.PcLegacy);
        CutPanel.ActionRequested += (a, asset) => _ = OnCutActionAsync(a, asset);
        Closed += (_, _) => { _folderWindow?.Close(); _settings.Save(); _player.Close(); _archive?.Dispose(); AtomicFile.CleanTemp(); };
    }

    // ------------------------------------------------------------------ plumbing
    private void Log(string s) => Dispatcher.InvokeAsync(() => { LogBox.AppendText(s + Environment.NewLine); LogBox.ScrollToEnd(); });
    private void Busy(bool on, string? status = null)
    {
        Progress.Visibility = on ? Visibility.Visible : Visibility.Hidden;
        Progress.IsIndeterminate = on;
        if (status != null) StatusText.Text = status;
    }

    private void AutoLoadKeys()
    {
        TryKey(GamePlatform.Xbox360, _settings.Xbox360KeyFile, "key_xbox360.dat");
        TryKey(GamePlatform.PS3, _settings.Ps3KeyFile, "key_ps3.dat");
    }
    private void TryKey(GamePlatform p, string configured, string bundled)
    {
        var path = File.Exists(configured) ? configured : Path.Combine(AppContext.BaseDirectory, "keys", bundled);
        if (!File.Exists(path)) return;
        try { KeyStore.LoadFromFile(p, path); Log($"Loaded {p.DisplayName()} key from {path}"); }
        catch (Exception ex) { Log($"Key error ({p}): {ex.Message}"); }
    }

    // ------------------------------------------------------------------ opening
    private void OnOpen(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "RPF archives (*.rpf)|*.rpf|All files|*.*" };
        if (dlg.ShowDialog() == true) _ = OpenArchiveAsync(dlg.FileName);
    }

    private RpfFolderWindow? _folderWindow;

    /// <summary>Folder finder: search every .rpf below a folder by name and open one.</summary>
    private void OnOpenFolder(object s, RoutedEventArgs e) => ShowFolderFinder(null);

    private void ShowFolderFinder(string? folder)
    {
        if (_folderWindow == null)
        {
            _folderWindow = new RpfFolderWindow(_settings, path => _ = OpenArchiveAsync(path)) { Owner = this };
            _folderWindow.Closed += (_, _) => _folderWindow = null;
            _folderWindow.Show();
        }
        else { if (_folderWindow.WindowState == WindowState.Minimized) _folderWindow.WindowState = WindowState.Normal; _folderWindow.Activate(); }
        if (folder != null) _folderWindow.ShowFolder(folder);
    }

    private void OnDrop(object s, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] f || f.Length == 0) return;
        if (f.Length == 1 && Directory.Exists(f[0])) { ShowFolderFinder(f[0]); return; }          // a folder: search its RPF files
        if (_archive == null || (f.Length == 1 && f[0].EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))) _ = OpenArchiveAsync(f[0]);
        else _ = AddFilesConvertedAsync(f);       // an archive is open: add the dropped files to the current folder
    }

    private async Task OpenArchiveAsync(string path, string? reselectPath = null)
    {
        try
        {
            Busy(true, "Opening " + Path.GetFileName(path) + "…");
            var sn = RpfSniffer.Sniff(path);
            Log($"{path}: {sn.Detail}");
            bool enhanced = EnhancedBox.IsChecked == true;
            IRpfArchive arch = await Task.Run<IRpfArchive>(() =>
            {
                switch (sn.Format)
                {
                    case RpfFormat.ConsoleRpf7:
                        return new ConsoleRpfArchive(path);
                    case RpfFormat.PcRpf7:
                        if (!IsOpenPcArchive(path))      // unencrypted (OPEN) archives, e.g. ones created here, need no keys
                            CodeWalkerArchive.EnsureKeys(_settings.GtaFolder(enhanced ? GamePlatform.PcEnhanced : GamePlatform.PcLegacy), enhanced, Log);
                        return new CodeWalkerArchive(path, enhanced, Log);
                    default:
                        throw new InvalidDataException(sn.Detail);
                }
            });
            _archive?.Dispose();
            _archive = arch; _archivePath = path; _pcWarned = false;
            Tree.ItemsSource = new[] { arch.Root };
            Title = $"BetterRPF7 — {Path.GetFileName(path)} [{arch.Platform.DisplayName()}]";
            _settings.AddRecent(path);
            var startDir = reselectPath != null ? arch.Root.FindByPath(reselectPath) : null;
            ShowDirectory(startDir is { IsDirectoryLike: true } ? startDir : arch.Root);
            Busy(false, $"{arch.Root.Descendants().Count():N0} entries — {arch.Platform.DisplayName()}");
        }
        catch (MissingKeyException ex) { Busy(false, "Missing key"); MessageBox.Show(ex.Message + "\n\nOpen Settings to load it.", "BetterRPF7"); }
        catch (Exception ex) { Busy(false, "Failed"); Log("ERROR: " + ex); MessageBox.Show(ex.Message, "Could not open archive"); }
    }

    private void OnEditionChanged(object s, RoutedEventArgs e) { _settings.PcEnhanced = EnhancedBox.IsChecked == true; _settings.Save(); }

    // ------------------------------------------------------------------ browsing
    private void OnTreeSelected(object s, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is RpfNode n) ShowDirectory(n);
    }

    private void ShowDirectory(RpfNode dir)
    {
        _dir = dir;
        RefreshList();
    }

    private void OnFilterChanged(object s, TextChangedEventArgs e) => RefreshList();

    private void RefreshList()
    {
        _rows.Clear();
        if (_dir == null) return;
        string f = SearchBox.Text?.Trim() ?? "";
        IEnumerable<RpfNode> src = f.Length == 0 ? _dir.Children : _dir.Descendants();
        foreach (var n in src.Where(n => f.Length == 0 || n.Name.Contains(f, StringComparison.OrdinalIgnoreCase))
                             .OrderByDescending(n => n.IsDirectoryLike).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
            _rows.Add(new RpfRow(n));
    }

    private void OnFileDoubleClick(object s, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (FileList.SelectedItem is RpfRow r && r.Node.IsDirectoryLike) ShowDirectory(r.Node);
    }

    private RpfNode? Selected => (FileList.SelectedItem as RpfRow)?.Node;

    // ------------------------------------------------------------------ preview
    private async void OnFileSelected(object s, SelectionChangedEventArgs e)
    {
        var n = Selected;
        if (n == null) return;
        InfoBox.Text = DescribeNode(n);
        if (n.IsDirectoryLike) return;

        _previewCts?.Cancel();
        var cts = _previewCts = new CancellationTokenSource();
        try
        {
            HexBox.Text = TextBox2.Text = "";
            Viewer.Clear("");
            StatusText.Text = "Reading " + n.Name + "…";
            byte[] data = await Task.Run(() => n.Archive!.Extract(n), cts.Token);
            if (cts.IsCancellationRequested) return;
            HexBox.Text = HexDump.Make(data);
            await PreviewByTypeAsync(n, data, cts.Token);
            StatusText.Text = n.Name;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log($"Preview of {n.Name}: {ex.Message}"); StatusText.Text = "Preview failed: " + ex.Message; }
    }

    private static readonly string[] TextExt = { ".txt", ".xml", ".meta", ".dat", ".ini", ".json", ".lua", ".csv", ".cfg", ".ide", ".ipl", ".ymt", ".rel", ".gxt2" };
    private static readonly string[] ModelExt = { ".ydr", ".ydd", ".yft" };
    private static readonly string[] AudioExt = { ".awc", ".wav", ".xma", ".mp3", ".ogg", ".at3" };
    private static readonly string[] MapExt = { ".ymap" };
    private static readonly string[] AnimExt = { ".ycd" };
    private static readonly string[] TexExt = { ".ytd" };
    private static readonly string[] BoundExt = { ".ybn" };
    private static readonly string[] NavExt = { ".ynv" };
    private static readonly string[] WaypointExt = { ".ywr" };
    private static readonly string[] VehicleRecExt = { ".yvr" };
    private static readonly string[] ExprExt = { ".yed" };
    private static readonly string[] NodeExt = { ".ynd" };
    private static readonly string[] TypExt = { ".ytyp" };
    private static readonly string[] VideoExt = { ".bik", ".bk2", ".mp4", ".wmv", ".avi", ".mov", ".webm" };
    private static readonly string[] ImageExt = { ".png", ".jpg", ".jpeg", ".bmp", ".dds" };
    // PSO / RBF / meta containers CodeWalker can turn into XML
    private static readonly string[] MetaExt = { ".ymt", ".ymf", ".ytyp", ".ymap", ".ynd", ".ynv", ".ytd", ".ycd", ".ybn", ".yed", ".ypdb", ".yld", ".yfd", ".ypt", ".yvr", ".ywr", ".ynv", ".pso", ".rbf", ".cut", ".dat", ".nametable", ".ydr", ".ydd", ".yft", ".mrf", ".rel" };

    private async Task PreviewByTypeAsync(RpfNode n, byte[] data, CancellationToken ct)
    {
        // console resources (.x?? / .c??) are previewed through their PC equivalent (.y??) after conversion
        string ext = n.Kind == RpfNodeKind.Resource && n.Extension.Length >= 4 && n.Extension[1] is 'x' or 'c'
            ? ".y" + n.Extension.Substring(2) : n.Extension;
        if (n.Kind != RpfNodeKind.Resource && ext is ".xpdb" or ".cpdb") ext = ".ypdb";          // console pose matcher files are plain data, same layout big endian
        bool plainXml = ext is ".ypdb" or ".mrf" or ".rel" or ".ymt" or ".ymf" or ".pso" or ".rbf";   // plain files (not RSC7) CodeWalker can also show as XML
        if (n.Kind != RpfNodeKind.Resource && !plainXml && data.Length >= 8 && XmlService.LooksLikePso(data) && n.Size <= 64L * 1024 * 1024) { plainXml = true; ext = ".pso"; }   // "PSIN" magic: a PSO whatever it is called
        if (Array.IndexOf(ModelExt, ext) >= 0)
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            object? file = Path.GetExtension(entry.Name).ToLowerInvariant() switch
            {
                ".ydr" => RpfFile.GetFile<YdrFile>(entry, payload),
                ".ydd" => RpfFile.GetFile<YddFile>(entry, payload),
                ".yft" => RpfFile.GetFile<YftFile>(entry, payload),
                _ => null
            };
            var sk = AnimationService.SkeletonOf(file);
            if (sk != null) { _lastSkeleton = sk; _lastSkeletonName = n.Name; AnimPanel.SetSkeleton(sk, n.Name); }
            var geos = file == null ? new List<GeoMesh>() : ModelService.Build(file);
            if (geos.Count == 0) Viewer.Clear("No geometry could be decoded.");
            else
            {
                var texs = file == null ? new Dictionary<string, System.Windows.Media.Imaging.BitmapSource>() : ModelService.EmbeddedTextures(file);
                foreach (var kv in await SiblingTexturesAsync(n, ct)) texs.TryAdd(kv.Key, kv.Value);
                Viewer.Show(geos, texs);
                AnimPanel.AddModel(n.Name, geos, texs);               // the Animations tab plays clips on this model too
                try { Viewer.SetBounds(file == null ? null : BoundsService.Build(file)); }   // collision stored in the model → "Bounds" button
                catch (Exception ex) { Log("Bounds of " + n.Name + ": " + ex.Message); }
                Preview.SelectedItem = TabNamed("3D");
            }
        }
        else if (Array.IndexOf(BoundExt, ext) >= 0)
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            var geos = BoundsService.Build(RpfFile.GetFile<YbnFile>(entry, payload));
            if (geos.Count == 0) Viewer.Clear("No collision geometry in this file.");
            else Viewer.Show(geos, null, $"collision: {geos.Count} bound(s)");
            Preview.SelectedItem = TabNamed("3D");
        }
        else if (ext == ".ybd")
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            var geos = BoundsService.Build(RpfFile.GetFile<YbdFile>(entry, payload));
            if (geos.Count == 0) Viewer.Clear("No collision geometry in this bound dictionary.");
            else Viewer.Show(geos, null, $"bound dictionary: {geos.Count} bound(s)");
            Preview.SelectedItem = TabNamed("3D");
        }
        else if (Array.IndexOf(NavExt, ext) >= 0)
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            var geos = NavService.Build(RpfFile.GetFile<YnvFile>(entry, payload));
            if (geos.Count == 0) Viewer.Clear("No nav mesh polygons in this file.");
            else Viewer.Show(geos, null, "nav mesh");
            Preview.SelectedItem = TabNamed("3D");
        }
        else if (Array.IndexOf(WaypointExt, ext) >= 0)
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            MapPanel.Show(RecordService.Waypoints(RpfFile.GetFile<YwrFile>(entry, payload)));
            Preview.SelectedItem = TabNamed("Map / Nodes");
        }
        else if (Array.IndexOf(VehicleRecExt, ext) >= 0)
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            MapPanel.Show(RecordService.VehiclePath(RpfFile.GetFile<YvrFile>(entry, payload)));
            Preview.SelectedItem = TabNamed("Map / Nodes");
        }
        else if (Array.IndexOf(ExprExt, ext) >= 0)
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            var names = RecordService.Expressions(RpfFile.GetFile<YedFile>(entry, payload));
            TypeList.Items.Clear();
            TypeList.Items.Add($"{names.Count} expressions");
            foreach (var nm in names) TypeList.Items.Add(nm);
            Preview.SelectedItem = TabNamed("Types / Meta");
        }
        else if (Array.IndexOf(MapExt, ext) >= 0)
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            var ymap = RpfFile.GetFile<YmapFile>(entry, payload);
            MapPanel.Show(ymap == null ? new List<(float x, float y, string name)>() : MapService.Entities(ymap));
            Preview.SelectedIndex = 6;
        }
        else if (Array.IndexOf(AnimExt, ext) >= 0)
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            var ycd = RpfFile.GetFile<YcdFile>(entry, payload);
            AnimPanel.SetClips(ycd == null ? new List<ClipItem>() : AnimationService.ListClips(ycd));
            AnimPanel.SetSkeleton(_lastSkeleton, _lastSkeletonName);
            Preview.SelectedIndex = 4;
        }
        else if (Array.IndexOf(TexExt, ext) >= 0)
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            var ytd = RpfFile.GetFile<YtdFile>(entry, payload);
            _ytd = ytd; _ytdNode = n;
            string? tw = n.Platform.IsConsole() ? "Converted from " + n.Platform.DisplayName() + " by GTAConverter (untiled, byte-swapped)." : null;
            TexPanel.Show(ytd == null ? new List<TexInfo>() : TextureService.Load(ytd), tw);
            Preview.SelectedItem = ((Preview.Items.Cast<TabItem>()).First(t => (string)t.Header == "Textures"));
        }
        else if (Array.IndexOf(ImageExt, ext) >= 0)
        {
            var list = new List<TexInfo>();
            if (ext == ".dds") list.Add(TextureService.FromDds(n.Name, data));
            else
            {
                var img = TextureService.FromImageFile(data);
                list.Add(new TexInfo(n.Name, img?.PixelWidth ?? 0, img?.PixelHeight ?? 0, ext.TrimStart('.'), 1, img, img == null ? "Unsupported image" : null));
            }
            TexPanel.Show(list);
            Preview.SelectedItem = ((Preview.Items.Cast<TabItem>()).First(t => (string)t.Header == "Textures"));
        }
        else if (Array.IndexOf(NodeExt, ext) >= 0)
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            var ynd = RpfFile.GetFile<YndFile>(entry, payload);
            var pts = new List<(float, float, string)>();
            if (ynd?.Nodes != null) foreach (var nd in ynd.Nodes) pts.Add((nd.Position.X, nd.Position.Y, "node " + nd.NodeID));
            MapPanel.Show(pts);
            Preview.SelectedIndex = 6;
        }
        else if (Array.IndexOf(TypExt, ext) >= 0)
        {
            var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
            foreach (var w in warn) Log(w);
            var ytyp = RpfFile.GetFile<YtypFile>(entry, payload);
            TypeList.Items.Clear();
            if (ytyp?.AllArchetypes != null)
                foreach (var a in ytyp.AllArchetypes)
                    TypeList.Items.Add($"{a.Name}   [{a.Type}]   dict: {a.DrawableDict}   tex: {a.TextureDict}");
            TypeList.Items.Insert(0, $"{TypeList.Items.Count} archetypes");
            Preview.SelectedItem = ((Preview.Items.Cast<TabItem>()).First(t => (string)t.Header == "Types / Meta"));
        }
        else if (ext == ".cut")
        {
            CutPanel.Message("Reading " + n.Name + "…");
            var info = await Task.Run(() => CutsceneService.Analyze(n, data, _archive!.Root), ct);
            CutPanel.Show(info);
            if (info.Parsed && !n.Platform.IsConsole())
            {
                try { var xr = await _xml.ExportAsync(n, ct); TextBox2.Text = xr.XmlText; }
                catch (Exception ex) when (ex is not OperationCanceledException) { TextBox2.Text = "(no XML view: " + ex.Message + ")"; }
            }
            Preview.SelectedItem = TabNamed("Cutscene");
        }
        else if (Array.IndexOf(VideoExt, ext) >= 0)
        {
            await VideoView.LoadAsync(n.Name, data, _settings.FfmpegExe);
            Preview.SelectedItem = ((Preview.Items.Cast<TabItem>()).First(t => (string)t.Header == "Video"));
        }
        else if (Array.IndexOf(AudioExt, ext) >= 0)
        {
            Preview.SelectedItem = TabNamed("Audio");
            _awc = null; _cawc = null; _pcAwc = null; _music = null; _xmaMusic = null; _awcNode = n; _awcData = data; _currentWav = null; _loadedWav = null;
            if (ext == ".awc")
            {
                if (n.Platform.IsConsole())
                {
                    try { _cawc = AwcContainer.Parse(data); }                       // PS3 = MP3 streams, Xbox 360 = XMA2 streams
                    catch (NotSupportedException) { Log($"ℹ {n.Name}: streamed music / encrypted AWC — opened read-only (play and export of the full mix and its channels)."); }
                    catch (Exception ex) { Log($"AWC ({n.Name}): {ex.Message}"); }
                }
                else
                {
                    try
                    {
                        var fe = new RpfBinaryFileEntry { Name = n.Name, NameLower = n.Name.ToLowerInvariant() };
                        _awc = RpfFile.GetFile<AwcFile>(fe, data);
                        if (_awc?.Streams == null || _awc.Streams.Length == 0)
                            Log($"CodeWalker could not read {n.Name}: {(string.IsNullOrEmpty(_awc?.ErrorMessage) ? "no streams" : _awc!.ErrorMessage)}");
                    }
                    catch (Exception ex) { Log($"AWC parse ({n.Name}): {ex.Message}"); }
                    if (_awc?.Streams == null || _awc.Streams.Length == 0)
                    {
                        try { _pcAwc = AwcContainer.Parse(data); }                      // built-in reader: PC sound packs (PCM / IMA ADPCM)
                        catch (Exception ex) { Log($"Built-in AWC reader ({n.Name}): {ex.Message}"); }
                    }
                }
            }
            if (ext == ".awc" && _cawc == null && _pcAwc == null && (_awc?.Streams == null || _awc.Streams.Length == 0))
                _music = AwcMusicInfo.TryRead(data);                                // streamed music: channels interleaved in one blocked chunk
            if (_music != null && n.Platform.IsConsole() && _music.Channels.Count > 0)
            {
                try { _xmaMusic = await Task.Run(() => XmaMusicAwc.Parse(data), ct); }          // Xbox 360 XMA2: channels can be exported / replaced
                catch (Exception ex) when (ex is not OperationCanceledException) { _xmaMusic = null; Log($"ℹ {n.Name}: channel editing not available ({ex.Message})"); }
            }
            if (_cawc != null)
                AudioList.ShowItems(ConsoleAudioItems(_cawc), $"{n.Platform.DisplayName()} sound pack: {_cawc.Streams.Count} stream(s), audio is {ConsoleAudio.ExtensionFor(n.Platform).TrimStart('.').ToUpperInvariant()}.");
            else if (_awc?.Streams != null && _awc.Streams.Length > 0) AudioList.Show(_awc);
            else if (_pcAwc != null) AudioList.ShowItems(ConsoleAudioItems(_pcAwc), "Read by the built-in AWC reader (play and export only).");
            else if (_music != null)
            {
                var mi = _music;
                string summary = $"{n.Platform.DisplayName()} music AWC: {mi.Channels.Count} channel(s), {mi.SampleRate} Hz, {mi.MaxSamples / (double)Math.Max(1, mi.SampleRate):F1} s, {mi.Channels[0].CodecName}{(mi.Encrypted ? ", ENCRYPTED" : "")}. Channels are interleaved in one blocked stream, so playback and export use the full mix.";
                AudioList.ShowItems(MusicItems(mi), summary + "\nDecoding with vgmstream…");
                AudioDurText.Text = FormatTime(mi.MaxSamples / (double)Math.Max(1, mi.SampleRate)); AudioPosText.Text = FormatTime(0);
                try
                {
                    var (wav, info) = await _audio.DecodeAsync(n.Name, data, null, ct);
                    _currentWav = wav; AudioList.SetInfo(summary + "\n\n" + info);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { Log("Music AWC decode: " + ex.Message); AudioList.SetInfo(summary + "\n\nvgmstream could not decode it:\n" + ex.Message); }
            }
            else
            {
                AudioList.Message("Decoding with vgmstream…");
                var (wav, info) = await _audio.DecodeAsync(n.Name, data, null, ct);
                _currentWav = wav; AudioList.Message(info);
            }
        }
        else if (Array.IndexOf(TextExt, ext) >= 0 && HexDump.LooksLikeText(data))
        {
            TextBox2.Text = System.Text.Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 2_000_000));
            Preview.SelectedIndex = 2;
        }

        // Any PC resource CodeWalker can serialise (PSO / meta / typ / nodes / …) also gets its XML in the Text tab.
        if ((n.Kind == RpfNodeKind.Resource || plainXml) && Array.IndexOf(MetaExt, ext) >= 0 && ext is not (".ydr" or ".ydd" or ".yft" or ".ytd" or ".ybn" or ".ynv"))
        {
            try
            {
                var r = await _xml.ExportAsync(n, ct);
                TextBox2.Text = r.XmlText;
                if (Preview.SelectedIndex <= 1) Preview.SelectedIndex = 2;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { TextBox2.Text = "(no XML view: " + ex.Message + ")"; }
        }
    }

    // ------------------------------------------------------------------ cutscenes
    /// <summary>Shows a node's folder and selects it in the file list (which previews it).</summary>
    private void SelectNode(RpfNode node)
    {
        if (_archive == null) return;
        SearchBox.Text = "";
        ShowDirectory(node.Parent ?? _archive.Root);
        var row = _rows.FirstOrDefault(r => ReferenceEquals(r.Node, node));
        if (row != null) { FileList.SelectedItem = row; FileList.ScrollIntoView(row); }
    }

    private async Task OnCutActionAsync(CutAction action, CutAsset? asset)
    {
        try
        {
            switch (action)
            {
                case CutAction.Open when asset?.Node != null:
                    SelectNode(asset.Node);
                    break;
                case CutAction.Play when asset?.Node != null:
                {
                    var node = asset.Node;
                    SelectNode(node);
                    for (int i = 0; i < 300 && !ReferenceEquals(_awcNode, node); i++) await Task.Delay(100);   // wait for the preview to open the AWC
                    await Task.Delay(400);
                    OnPlay(this, new RoutedEventArgs());
                    break;
                }
                case CutAction.LoadModel when asset?.Node != null:
                    Busy(true, "Loading " + asset.Node.Name + "…");
                    await LoadAnimationModelAsync(asset.Node, true, CancellationToken.None);
                    Busy(false, asset.Node.Name + " added to the Animations tab");
                    Preview.SelectedItem = TabNamed("Animations");
                    break;
                case CutAction.LoadAll:
                    await LoadCutsceneIntoAnimationsAsync();
                    break;
            }
        }
        catch (Exception ex) { Busy(false, "Failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Cutscene"); }
    }

    /// <summary>Builds a model from a node and adds it to the animation viewer. Returns false when it was skipped.</summary>
    private async Task<bool> LoadAnimationModelAsync(RpfNode n, bool allowNewSkeleton, CancellationToken ct)
    {
        var (entry, payload, warn) = await _xml.GetPcResourceAsync(n, ct);
        foreach (var w in warn) Log(w);
        object? file = Path.GetExtension(entry.Name).ToLowerInvariant() switch
        {
            ".ydr" => RpfFile.GetFile<YdrFile>(entry, payload),
            ".ydd" => RpfFile.GetFile<YddFile>(entry, payload),
            ".yft" => RpfFile.GetFile<YftFile>(entry, payload),
            _ => null
        };
        if (file == null) return false;
        var sk = AnimationService.SkeletonOf(file);
        if (sk != null)
        {
            if (!allowNewSkeleton && _lastSkeleton != null && !ReferenceEquals(sk, _lastSkeleton))
            {
                Log($"{n.Name} has its own skeleton; it was not combined with the current one.");
                return false;
            }
            _lastSkeleton = sk; _lastSkeletonName = n.Name; AnimPanel.SetSkeleton(sk, n.Name);
        }
        var geos = ModelService.Build(file);
        if (geos.Count == 0) return false;
        var texs = ModelService.EmbeddedTextures(file);
        foreach (var kv in await SiblingTexturesAsync(n, ct)) texs.TryAdd(kv.Key, kv.Value);
        AnimPanel.AddModel(n.Name, geos, texs);
        return true;
    }

    /// <summary>All models of the cutscene found in the archive (skeleton models first) plus the clips of its animation dictionaries.</summary>
    private async Task LoadCutsceneIntoAnimationsAsync()
    {
        var assets = CutPanel.Assets.Where(a => a.Node != null).ToList();
        var models = assets.Where(a => a.Kind == CutAssetKind.Model).Select(a => a.Node!).Distinct()
                           .OrderBy(m => m.Extension is ".yft" or ".xft" or ".cft" ? 0 : m.Extension is ".ydd" or ".xdd" or ".cdd" ? 1 : 2).ToList();
        var anims = assets.Where(a => a.Kind == CutAssetKind.Animation).Select(a => a.Node!).Distinct().Take(12).ToList();
        if (models.Count == 0 && anims.Count == 0) { MessageBox.Show("This cutscene has no models or animations in the opened archive."); return; }

        Busy(true, "Loading cutscene models and animations…");
        AnimPanel.ClearModels();
        int ok = 0; bool first = true;
        foreach (var m in models.Take(40))
        {
            try { if (await LoadAnimationModelAsync(m, first, CancellationToken.None)) { ok++; first = false; } }
            catch (Exception ex) { Log($"{m.Name}: {ex.Message}"); }
        }
        var clips = new List<ClipItem>();
        foreach (var a in anims)
        {
            try
            {
                var (entry, payload, warn) = await _xml.GetPcResourceAsync(a, CancellationToken.None);
                var ycd = RpfFile.GetFile<YcdFile>(entry, payload);
                if (ycd != null) clips.AddRange(AnimationService.ListClips(ycd));
            }
            catch (Exception ex) { Log($"{a.Name}: {ex.Message}"); }
        }
        AnimPanel.SetClips(clips);
        Busy(false, $"{ok} model(s) and {clips.Count} clip(s) loaded from the cutscene");
        Preview.SelectedItem = TabNamed("Animations");
    }

    private static string DescribeNode(RpfNode n) =>
        $"Name:      {n.Name}\nPath:      {n.FullPath}\nKind:      {n.Kind}\nPlatform:  {n.Platform.DisplayName()}\n" +
        $"Size:      {n.Size:N0}\nStored:    {n.CompressedSize:N0}\nOffset:    0x{n.Offset:X}\n" +
        $"Compressed: {n.IsCompressed}   Encrypted: {n.IsEncrypted}\n" +
        (n.Kind == RpfNodeKind.Resource ? $"RSC version: {n.ResourceVersion}\nSystem flags:   0x{n.SystemFlags:X8}\nGraphics flags: 0x{n.GraphicsFlags:X8}\n" : "");

    private async void OnPlay(object s, RoutedEventArgs e)
    {
        try
        {
            var path = await PrepareSelectedWavAsync();
            if (path == null) return;
            if (string.Equals(path, _loadedWav, StringComparison.OrdinalIgnoreCase) && AudioSeek.IsEnabled) _player.Play();   // resume after Pause / Stop
            else { _loadedWav = path; _player.Open(new Uri(path)); _player.Play(); }
        }
        catch (Exception ex) { Log("Play: " + ex.Message); MessageBox.Show(ex.Message, "Audio"); }
    }

    /// <summary>
    /// WAV of the selected AWC stream. PC: CodeWalker first, then the built-in decoder (PCM / IMA ADPCM), then vgmstream.
    /// Console: vgmstream (MP3 / XMA2). When everything fails the message lists what each step said.
    /// </summary>
    private async Task<byte[]?> SelectedWavBytesAsync(int index)
    {
        if (_awcNode == null || _awcData == null) return null;
        if (_music != null && _currentWav != null && File.Exists(_currentWav)) return await File.ReadAllBytesAsync(_currentWav);
        var errors = new List<string>();
        bool console = _awcNode.Platform.IsConsole();

        if (!console && _awc?.Streams != null && index >= 0 && index < _awc.Streams.Length)
        {
            try { var w = _awc.Streams[index].GetWavFile(); if (w != null && w.Length > 44) return w; errors.Add("CodeWalker: empty audio"); }
            catch (Exception ex) { errors.Add("CodeWalker: " + ex.Message); }
        }
        if (!console)
        {
            try
            {
                var c = _pcAwc ?? AwcContainer.Parse(_awcData);
                if (index >= 0 && index < c.Streams.Count) return AwcPcDecoder.ToWav(c, c.Streams[index]);
                errors.Add("built-in decoder: stream index out of range");
            }
            catch (Exception ex) { errors.Add("built-in decoder: " + ex.Message); }
        }
        try
        {
            bool listed = _awc?.Streams != null || _cawc != null || _pcAwc != null;
            var (wav, _) = await _audio.DecodeAsync(_awcNode.Name, _awcData, index >= 0 && listed ? index + 1 : null);
            return await File.ReadAllBytesAsync(wav);
        }
        catch (Exception ex) { errors.Add("vgmstream: " + ex.Message); }
        throw new InvalidOperationException("This audio could not be decoded.\n" + string.Join("\n", errors));
    }

    /// <summary>
    /// Music mixes can have many channels (16 here) and Windows cannot play that: the full mix row plays a stereo downmix
    /// (even channels left, odd right), a channel row plays that channel alone. The files are made once per AWC and reused.
    /// </summary>
    private async Task<string?> PrepareMusicWavAsync()
    {
        var full = _currentWav;
        if (full == null || !File.Exists(full)) return full;
        int chans = WavTools.ChannelsOf(full);
        int sel = AudioList.SelectedIndex - 1;                          // -1 = full mix row (or nothing selected)
        if (chans <= 0) return full;
        if (sel < 0 && chans <= 2) return full;
        if (sel >= chans) sel = -1;
        string dir = Path.GetDirectoryName(full)!;
        string name = Path.GetFileNameWithoutExtension(full) + (sel < 0 ? "_stereo.wav" : $"_ch{sel}.wav");
        string target = Path.Combine(dir, name);
        if (!File.Exists(target) || new FileInfo(target).Length < 100)
        {
            Busy(true, sel < 0 ? "Preparing a stereo mix to play…" : $"Preparing channel {sel}…");
            try
            {
                int[][] outputs = sel >= 0 ? new[] { new[] { sel } }
                    : new[] { Enumerable.Range(0, chans).Where(i => i % 2 == 0).ToArray(), Enumerable.Range(0, chans).Where(i => i % 2 == 1).ToArray() };
                await Task.Run(() => WavTools.MixTo(full, target, outputs));
            }
            catch (Exception ex) { Log("Could not prepare the audio to play: " + ex.Message); return full; }
            finally { Busy(false, ""); }
        }
        return target;
    }

    private async Task<string?> PrepareSelectedWavAsync()
    {
        if (_music != null) return await PrepareMusicWavAsync();
        if ((_awc?.Streams != null || _cawc != null || _pcAwc != null) && AudioList.SelectedIndex >= 0)
        {
            var bytes = await SelectedWavBytesAsync(AudioList.SelectedIndex);
            if (bytes == null) return null;
            var tmp = Path.Combine(Path.GetTempPath(), "BetterRPF7", Guid.NewGuid().ToString("N") + ".wav");
            Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
            await File.WriteAllBytesAsync(tmp, bytes);
            return tmp;
        }
        return _currentWav;
    }

    // ------------------------------------------------------------------ audio transport: position, duration, volume
    private System.Windows.Threading.DispatcherTimer? _audioTimer;
    private bool _seeking, _updatingSeek;
    private string? _loadedWav;

    private void InitAudioTransport()
    {
        _player.Volume = AudioVolume.Value;
        _player.MediaOpened += (_, _) =>
        {
            double d = _player.NaturalDuration.HasTimeSpan ? _player.NaturalDuration.TimeSpan.TotalSeconds : 0;
            _updatingSeek = true;
            AudioSeek.Maximum = Math.Max(0.01, d); AudioSeek.Value = 0; AudioSeek.IsEnabled = d > 0;
            _updatingSeek = false;
            AudioDurText.Text = FormatTime(d); AudioPosText.Text = FormatTime(0);
        };
        _player.MediaEnded += (_, _) =>
        {
            _player.Stop(); _player.Position = TimeSpan.Zero;
            _updatingSeek = true; AudioSeek.Value = 0; _updatingSeek = false; AudioPosText.Text = FormatTime(0);
        };
        _audioTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _audioTimer.Tick += (_, _) =>
        {
            if (_seeking || !AudioSeek.IsEnabled) return;
            double t = _player.Position.TotalSeconds;
            _updatingSeek = true; AudioSeek.Value = Math.Min(t, AudioSeek.Maximum); _updatingSeek = false;
            AudioPosText.Text = FormatTime(t);
        };
        _audioTimer.Start();
    }

    private static string FormatTime(double sec)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, sec));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    private void OnSeekDown(object s, System.Windows.Input.MouseButtonEventArgs e) => _seeking = true;
    private void OnSeekUp(object s, System.Windows.Input.MouseButtonEventArgs e)
    {
        _seeking = false;
        _player.Position = TimeSpan.FromSeconds(AudioSeek.Value);
        AudioPosText.Text = FormatTime(AudioSeek.Value);
    }
    private void OnSeekChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSeek || AudioPosText == null) return;
        AudioPosText.Text = FormatTime(AudioSeek.Value);
        if (!_seeking) _player.Position = TimeSpan.FromSeconds(AudioSeek.Value);        // keyboard / programmatic change
    }
    private void OnVolumeChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded && AudioVolText == null) return;
        _player.Volume = AudioVolume.Value;
        if (AudioVolText != null) AudioVolText.Text = $"{(int)Math.Round(AudioVolume.Value * 100)}%";
    }
    private void OnPause(object s, RoutedEventArgs e) => _player.Pause();

    private void OnStop(object s, RoutedEventArgs e)
    {
        _player.Stop(); _player.Position = TimeSpan.Zero;
        _updatingSeek = true; AudioSeek.Value = 0; _updatingSeek = false; AudioPosText.Text = FormatTime(0);
    }

    // ------------------------------------------------------------------ extraction
    private void OnExtract(object s, RoutedEventArgs e)
    {
        var n = Selected;
        if (n == null || n.IsDirectoryLike) { MessageBox.Show("Select a file first."); return; }
        var dlg = new SaveFileDialog { FileName = n.Name };
        if (dlg.ShowDialog() != true) return;
        try { File.WriteAllBytes(dlg.FileName, n.Archive!.Extract(n)); Log("Extracted → " + dlg.FileName); }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
    }

    private void OnExtractRaw(object s, RoutedEventArgs e)
    {
        var n = Selected;
        if (n == null || n.IsDirectoryLike) { MessageBox.Show("Select a file first."); return; }
        var dlg = new SaveFileDialog { FileName = n.Name };
        if (dlg.ShowDialog() != true) return;
        try { File.WriteAllBytes(dlg.FileName, n.Archive!.ExtractRaw(n)); Log("Extracted raw → " + dlg.FileName); }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
    }

    private async void OnExtractFolder(object s, RoutedEventArgs e)
    {
        var dir = _dir; if (dir == null) return;
        var dlg = new OpenFolderDialog { Title = "Extract into…" };
        if (dlg.ShowDialog() != true) return;
        string root = dlg.FolderName;
        Busy(true, "Extracting…");
        int ok = 0, fail = 0;
        await Task.Run(() =>
        {
            foreach (var n in dir.Descendants().Where(x => !x.IsDirectoryLike))
            {
                try
                {
                    var rel = n.FullPath.Substring(dir.FullPath.Length).TrimStart('\\');
                    var dest = Path.Combine(root, dir.Name, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.WriteAllBytes(dest, n.Archive!.Extract(n)); ok++;
                }
                catch (Exception ex) { fail++; Log($"{n.FullPath}: {ex.Message}"); }
            }
        });
        Busy(false, $"Extracted {ok:N0} files, {fail:N0} failed");
    }

    // ------------------------------------------------------------------ XML / conversion
    private async void OnExportXml(object s, RoutedEventArgs e)
    {
        var n = Selected;
        if (n == null || n.IsDirectoryLike) { MessageBox.Show("Select a resource file first."); return; }
        try
        {
            Busy(true, "Exporting XML…");
            var r = await _xml.ExportAsync(n);
            foreach (var w in r.Warnings) Log("⚠ " + w);
            TextBox2.Text = r.XmlText; Preview.SelectedIndex = 2;
            var dlg = new SaveFileDialog { FileName = r.SuggestedFileName, Filter = "XML|*.xml|All|*.*" };
            if (dlg.ShowDialog() == true) { File.WriteAllText(dlg.FileName, r.XmlText); Log("XML → " + dlg.FileName); }
            Busy(false, "XML exported");
        }
        catch (Exception ex) { Busy(false, "XML export failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Export XML"); }
    }

    private GamePlatform SelectedTarget() =>
        TgtEnhanced.IsChecked == true ? GamePlatform.PcEnhanced :
        TgtXbox.IsChecked == true ? GamePlatform.Xbox360 :
        TgtPs3.IsChecked == true ? GamePlatform.PS3 : GamePlatform.PcLegacy;

    private async void OnImportXml(object s, RoutedEventArgs e)
    {
        var open = new OpenFileDialog { Filter = "CodeWalker XML (*.xml)|*.xml" };
        if (open.ShowDialog() != true) return;
        try
        {
            Busy(true, "Building resource from XML…");
            var target = SelectedTarget();
            var r = await _xml.ImportAsync(open.FileName, target);
            foreach (var w in r.Warnings) Log("⚠ " + w);
            var save = new SaveFileDialog { FileName = r.SuggestedFileName };
            if (save.ShowDialog() == true) { File.WriteAllBytes(save.FileName, r.FileBytes); Log($"{target.DisplayName()} file → {save.FileName}"); }
            Busy(false, "XML imported");
        }
        catch (Exception ex) { Busy(false, "Import failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Import XML"); }
    }

    private IEnumerable<RpfNode> SelectedResources() =>
        FileList.SelectedItems.Cast<RpfRow>().Select(r => r.Node).Where(n => n.Kind == RpfNodeKind.Resource);

    /// <summary>Converts the selected resource files to the platform chosen in the ribbon and saves them to a folder.</summary>
    private async void OnConvertSelected(object s, RoutedEventArgs e)
    {
        var nodes = SelectedResources().ToList();
        if (nodes.Count == 0) { MessageBox.Show("Select one or more resource files (.y?? / .x?? / .c??)."); return; }
        var dlg = new OpenFolderDialog { Title = "Save converted files to…" };
        if (dlg.ShowDialog() != true) return;
        var target = SelectedTarget();
        int ok = 0, fail = 0;
        Busy(true, "Converting…");
        foreach (var n in nodes)
        {
            try
            {
                var r = await _xml.ConvertNodeAsync(n, target);
                foreach (var w in r.Warnings) Log($"⚠ {n.Name}: {w}");
                await File.WriteAllBytesAsync(Path.Combine(dlg.FolderName, r.FileName), r.Bytes);
                Log($"{n.Name} → {r.FileName} ({target.DisplayName()})"); ok++;
            }
            catch (Exception ex) { fail++; Log($"ERROR {n.Name}: {ex.Message}"); }
        }
        Busy(false, $"Converted {ok}, failed {fail}");
    }

    /// <summary>Converts resource files from disk (any platform) to the platform chosen in the ribbon.</summary>
    private async void OnConvertFiles(object s, RoutedEventArgs e)
    {
        var open = new OpenFileDialog { Multiselect = true, Title = "Resource files to convert", Filter = "GTA V resources|*.y*;*.x*;*.c*|All files|*.*" };
        if (open.ShowDialog() != true) return;
        var dlg = new OpenFolderDialog { Title = "Save converted files to…" };
        if (dlg.ShowDialog() != true) return;
        var target = SelectedTarget();
        int ok = 0, fail = 0;
        Busy(true, "Converting…");
        foreach (var f in open.FileNames)
        {
            try
            {
                var r = await _xml.ConvertFileAsync(f, target);
                foreach (var w in r.Warnings) Log($"⚠ {Path.GetFileName(f)}: {w}");
                await File.WriteAllBytesAsync(Path.Combine(dlg.FolderName, r.FileName), r.Bytes);
                Log($"{Path.GetFileName(f)} → {r.FileName}"); ok++;
            }
            catch (Exception ex) { fail++; Log($"ERROR {Path.GetFileName(f)}: {ex.Message}"); }
        }
        Busy(false, $"Converted {ok}, failed {fail}");
    }

    // ------------------------------------------------------------------ editing
    private IRpfEditor? Editor => _archive as IRpfEditor;

    private bool RequireEditor()
    {
        if (Editor != null) return true;
        MessageBox.Show("Open an archive first."); return false;
    }

    /// <summary>PC edits (CodeWalker) are written straight into the file, so keep a .bak of the original once.</summary>
    private static bool IsOpenPcArchive(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var h = new byte[16];
            return fs.Read(h, 0, 16) == 16 && BitConverter.ToUInt32(h, 12) == 0x4E45504F;
        }
        catch { return false; }
    }

    /// <summary>PC archives are edited in place by CodeWalker; no backup copy is made (it would double the disk usage).</summary>
    private bool PrepareForEdit()
    {
        if (!RequireEditor()) return false;
        if (Editor!.WritesInPlace && !_pcWarned)
        {
            if (MessageBox.Show("PC archives are modified in place and no backup copy is kept.\n\nContinue?", "BetterRPF7", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return false;
            _pcWarned = true;
        }
        return true;
    }

    private void AfterEdit(string? reselectPath = null)
    {
        if (_archive == null) return;
        var root = _archive.Root;
        Tree.ItemsSource = new[] { root };
        var dir = (reselectPath != null ? root.FindByPath(reselectPath) : null) ?? (_dir != null ? root.FindByPath(_dir.FullPath) : null) ?? root;
        ShowDirectory(dir.IsDirectoryLike ? dir : root);
        Title = $"BetterRPF7 — {Path.GetFileName(_archivePath)} [{_archive.Platform.DisplayName()}]" + (Editor!.IsModified && !Editor.WritesInPlace ? " *" : "");
        if (_settings.AutoSave && !Editor.WritesInPlace) _ = SaveInPlaceAsync(dir.FullPath);    // console edit mode: write every change to the file
    }

    private void OnAutoSaveChanged(object s, RoutedEventArgs e) { _settings.AutoSave = AutoSaveBox.IsChecked == true; _settings.Save(); if (_settings.AutoSave) OnSave(s, e); }

    private void OnSave(object s, RoutedEventArgs e) => _ = SaveInPlaceAsync(null);

    /// <summary>
    /// Console archives are edited in memory: this writes them back to their own file (atomically, no .bak left behind)
    /// and reopens the result so offsets are fresh. PC archives are already written by CodeWalker with every edit.
    /// </summary>
    private async Task SaveInPlaceAsync(string? reselectPath)
    {
        if (_archive is not ConsoleRpfArchive cra || !cra.IsModified || _autoSaving) return;
        _autoSaving = true;
        string path = _archivePath, reselect = reselectPath ?? _dir?.FullPath ?? cra.Root.FullPath;
        try
        {
            Busy(true, "Saving " + Path.GetFileName(path) + "…");
            byte[] bytes = await Task.Run(() => ConsoleRpfWriter.Build(cra.Root));      // read everything while the source is still open
            cra.Dispose(); _archive = null;
            await Task.Run(() => AtomicFile.Write(path, bytes));
            Log($"Saved {Path.GetFileName(path)} ({bytes.Length:N0} bytes)");
        }
        catch (Exception ex) { Log("ERROR saving: " + ex.Message); MessageBox.Show(ex.Message, "Save"); }
        finally
        {
            _autoSaving = false;
            await OpenArchiveAsync(path, reselect);
        }
    }

    // ------------------------------------------------------------------ new RPF
    private async void OnNewRpf(object s, RoutedEventArgs e)
    {
        var plat = NewRpfWindow.Ask(this);
        if (plat == null) return;
        var dlg = new SaveFileDialog { Filter = "RPF archive (*.rpf)|*.rpf", FileName = "new.rpf", OverwritePrompt = true };
        if (dlg.ShowDialog() != true) return;
        try
        {
            if (File.Exists(dlg.FileName)) File.Delete(dlg.FileName);
            if (plat.Value.IsConsole()) { using var _ = ConsoleRpfArchive.CreateNew(dlg.FileName, plat.Value); }
            else CodeWalkerArchive.CreateNewFile(dlg.FileName);
            Log($"Created {dlg.FileName} ({plat.Value.DisplayName()})");
            EnhancedBox.IsChecked = plat == GamePlatform.PcEnhanced;
            await OpenArchiveAsync(dlg.FileName);
        }
        catch (MissingKeyException ex) { MessageBox.Show(ex.Message + "\n\nLoad the key in Settings first.", "New RPF"); }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "New RPF"); }
    }

    private void OnNewNestedRpf(object s, RoutedEventArgs e)
    {
        if (_dir == null || !RequireEditor()) return;
        var name = PromptWindow.Ask(this, "New RPF", "Name of the new RPF inside " + _dir.Name + ":", "new.rpf");
        if (string.IsNullOrWhiteSpace(name) || !PrepareForEdit()) return;
        try { string p = _dir.FullPath; Editor!.AddRpf(_archive!.Root.FindByPath(p) ?? _dir, name.Trim()); AfterEdit(p); }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "New RPF"); }
    }

    private void OnReplace(object s, RoutedEventArgs e)
    {
        var n = Selected;
        if (n == null || n.IsDirectoryLike && n.Kind == RpfNodeKind.Directory) { MessageBox.Show("Select a file to replace."); return; }
        var dlg = new OpenFileDialog { Title = $"Replace {n.Name} with…" };
        if (dlg.ShowDialog() != true || !PrepareForEdit()) return;
        try
        {
            var bytes = File.ReadAllBytes(dlg.FileName);
            Editor!.ReplaceFile(n, bytes);
            Log($"Replaced {n.Name} ({bytes.Length:N0} bytes)");
            AfterEdit(n.Parent?.FullPath);
        }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Replace"); }
    }

    private void OnAddFiles(object s, RoutedEventArgs e)
    {
        if (_dir == null || !RequireEditor()) return;
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Add files to " + _dir.Name };
        if (dlg.ShowDialog() != true || !PrepareForEdit()) return;
        string path = _dir.FullPath;
        foreach (var f in dlg.FileNames)
        {
            try
            {
                var target = _archive!.Root.FindByPath(path) ?? _dir;
                Editor!.AddFile(target, Path.GetFileName(f), File.ReadAllBytes(f));
                Log("Added " + Path.GetFileName(f));
            }
            catch (Exception ex) { Log($"ERROR adding {Path.GetFileName(f)}: {ex.Message}"); }
        }
        AfterEdit(path);
    }

    /// <summary>Adds files of ANY platform to the open archive, converting each to the archive's platform first.</summary>
    private async void OnAddConverted(object s, RoutedEventArgs e)
    {
        if (_dir == null || _archive == null || !RequireEditor()) return;
        var dlg = new OpenFileDialog { Multiselect = true, Title = $"Add to {_dir.Name} (converted to {_archive.Platform.DisplayName()})" };
        if (dlg.ShowDialog() == true) await AddFilesConvertedAsync(dlg.FileNames);
    }

    /// <summary>Adds files of any kind to the current folder; resource files (.y?? / .x?? / .c??) of another platform are converted first.</summary>
    private async Task AddFilesConvertedAsync(IEnumerable<string> files)
    {
        if (_dir == null || _archive == null || !RequireEditor() || !PrepareForEdit()) return;
        string path = _dir.FullPath;
        int ok = 0, fail = 0;
        Busy(true, "Converting and adding…");
        foreach (var f in files)
        {
            try
            {
                var name = Path.GetFileName(f);
                byte[] bytes; string finalName = name;
                var srcPlat = ResourceConverter.PlatformOfName(name);
                bool looksResource = srcPlat != GamePlatform.Unknown && File.ReadAllBytes(f) is { Length: > 16 } head
                                     && (head[0] == 0x52 || head[0] == 0x37);       // 'R'SC7 or '7'CSR
                if (looksResource)
                {
                    var r = await _xml.ConvertFileAsync(f, _archive.Platform);
                    foreach (var w in r.Warnings) Log($"⚠ {name}: {w}");
                    bytes = r.Bytes; finalName = r.FileName;
                }
                else bytes = await File.ReadAllBytesAsync(f);

                var target = _archive.Root.FindByPath(path) ?? _dir;
                var existing = target.Children.FirstOrDefault(c => string.Equals(c.Name, finalName, StringComparison.OrdinalIgnoreCase));
                if (existing != null) Editor!.ReplaceFile(existing, bytes); else Editor!.AddFile(target, finalName, bytes);
                Log($"{(existing != null ? "Replaced" : "Added")} {finalName}"); ok++;
            }
            catch (Exception ex) { fail++; Log($"ERROR {Path.GetFileName(f)}: {ex.Message}"); }
        }
        AfterEdit(path);
        Busy(false, $"Added {ok}, failed {fail}");
    }

    private void OnNewFolder(object s, RoutedEventArgs e)
    {
        if (_dir == null || !RequireEditor()) return;
        var name = PromptWindow.Ask(this, "New folder", "Folder name:", "");
        if (string.IsNullOrWhiteSpace(name) || !PrepareForEdit()) return;
        try { string p = _dir.FullPath; Editor!.AddFolder(_archive!.Root.FindByPath(p) ?? _dir, name.Trim()); AfterEdit(p); }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message); }
    }

    private void OnRename(object s, RoutedEventArgs e)
    {
        var n = Selected;
        if (n == null) { MessageBox.Show("Select an entry first."); return; }
        var name = PromptWindow.Ask(this, "Rename", "New name:", n.Name);
        if (string.IsNullOrWhiteSpace(name) || name == n.Name || !PrepareForEdit()) return;
        try { string p = n.Parent?.FullPath ?? _archive!.Root.FullPath; Editor!.Rename(n, name.Trim()); AfterEdit(p); }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message); }
    }

    private void OnDelete(object s, RoutedEventArgs e)
    {
        var n = Selected;
        if (n == null) { MessageBox.Show("Select an entry first."); return; }
        if (MessageBox.Show($"Delete '{n.Name}'?", "BetterRPF7", MessageBoxButton.OKCancel) != MessageBoxResult.OK || !PrepareForEdit()) return;
        try { string p = n.Parent?.FullPath ?? _archive!.Root.FullPath; Editor!.Delete(n); Log("Deleted " + n.Name); AfterEdit(p); }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message); }
    }

    private void OnSaveAs(object s, RoutedEventArgs e)
    {
        if (!RequireEditor()) return;
        var dlg = new SaveFileDialog { FileName = Path.GetFileName(_archivePath), Filter = "RPF archive (*.rpf)|*.rpf" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            Busy(true, "Writing archive…");
            Editor!.SaveAs(dlg.FileName);
            Busy(false, "Saved " + dlg.FileName);
            Log("Saved → " + dlg.FileName);
        }
        catch (Exception ex) { Busy(false, "Save failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Save"); }
    }

    /// <summary>XML → resource for the archive's own platform → replace the selected file (or add next to it).</summary>
    /// <summary>
    /// Imports one or more CodeWalker XML files into the archive. Each file replaces the file of the same name in the open folder
    /// (or anywhere below it when the name is unique); with a single XML and a file selected in the list, the selected file is
    /// replaced instead, keeping its name. Anything else is added to the open folder.
    /// </summary>
    private async void OnImportXmlIntoArchive(object s, RoutedEventArgs e)
    {
        if (_archive == null || _dir == null || !RequireEditor()) return;
        var open = new OpenFileDialog { Filter = "CodeWalker XML (*.xml)|*.xml", Multiselect = true, Title = "Import XML (replaces the file with the same name, or the selected file)" };
        if (open.ShowDialog() != true || !PrepareForEdit()) return;
        var selected = Selected is { IsDirectoryLike: false } sel ? sel : null;
        string p = _dir.FullPath;
        int replaced = 0, added = 0, failed = 0;
        try
        {
            Busy(true, "Building resources from XML…");
            foreach (var xmlPath in open.FileNames)
            {
                try
                {
                    var r = await _xml.ImportAsync(xmlPath, _archive.Platform);
                    foreach (var w in r.Warnings) Log("⚠ " + w);

                    RpfNode? existing = _dir.Children.FirstOrDefault(c => !c.IsDirectoryLike && string.Equals(c.Name, r.SuggestedFileName, StringComparison.OrdinalIgnoreCase));
                    if (existing == null)
                    {
                        var below = _dir.Descendants().Where(c => !c.IsDirectoryLike && string.Equals(c.Name, r.SuggestedFileName, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
                        if (below.Count == 1) existing = below[0];
                    }
                    if (existing == null && open.FileNames.Length == 1 && selected != null)
                    {
                        if (MessageBox.Show($"No file named '{r.SuggestedFileName}' was found.\n\nReplace the selected file '{selected.Name}' with the contents of this XML?",
                                "Import XML", MessageBoxButton.YesNo) == MessageBoxResult.Yes) existing = selected;
                    }

                    if (existing != null) { Editor!.ReplaceFile(existing, r.FileBytes); replaced++; Log($"Replaced {existing.Name} from {Path.GetFileName(xmlPath)}"); }
                    else { Editor!.AddFile(_dir, r.SuggestedFileName, r.FileBytes); added++; Log($"Added {r.SuggestedFileName} from {Path.GetFileName(xmlPath)}"); }
                }
                catch (Exception ex) { failed++; Log($"{Path.GetFileName(xmlPath)}: {ex.Message}"); }
            }
            AfterEdit(p);
            Busy(false, $"XML import: {replaced} replaced, {added} added" + (failed > 0 ? $", {failed} failed (see log)" : ""));
            if (failed > 0) MessageBox.Show($"{failed} XML file(s) could not be imported; details are in the log.", "Import XML");
        }
        catch (Exception ex) { Busy(false, "Import failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Import XML"); }
    }

    // ------------------------------------------------------------------ helpers for the new viewers
    private TabItem TabNamed(string header) => Preview.Items.Cast<TabItem>().First(t => (string)t.Header == header);

    /// <summary>Textures for a model: the sibling texture dictionary in the same folder (name.ytd, name_hi.ytd, name+hi.ytd …).</summary>
    private async Task<Dictionary<string, System.Windows.Media.Imaging.BitmapSource>> SiblingTexturesAsync(RpfNode model, CancellationToken ct)
    {
        var res = new Dictionary<string, System.Windows.Media.Imaging.BitmapSource>();
        var parent = model.Parent;
        if (parent == null) return res;
        string stem = Path.GetFileNameWithoutExtension(model.Name);
        var wanted = new[] { stem, stem + "+hi", stem + "_hi", stem.EndsWith("_hi") ? stem[..^3] : stem + "hi" }.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var c in parent.Children.Where(c => c.Kind == RpfNodeKind.Resource && c.Extension.Length == 4 && c.Extension.EndsWith("td")))
        {
            if (!wanted.Contains(Path.GetFileNameWithoutExtension(c.Name), StringComparer.OrdinalIgnoreCase)) continue;
            try
            {
                var (entry, payload, _) = await _xml.GetPcResourceAsync(c, ct);
                foreach (var kv in ModelService.FromYtd(RpfFile.GetFile<YtdFile>(entry, payload))) res.TryAdd(kv.Key, kv.Value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log($"Texture dictionary {c.Name}: {ex.Message}"); }
        }
        return res;
    }

    // ------------------------------------------------------------------ textures: export / replace / add / delete / XML
    private bool YtdReady(out List<Texture> textures)
    {
        textures = _ytd?.TextureDict?.Textures?.data_items?.ToList() ?? new();
        if (_ytd == null || _ytdNode == null) { MessageBox.Show("Open a texture dictionary (.ytd / .xtd / .ctd) first."); return false; }
        return true;
    }

    private void OnTexExport(object s, RoutedEventArgs e)
    {
        if (!YtdReady(out var tex)) return;
        int i = TexPanel.SelectedIndex;
        if (i < 0 || i >= tex.Count) { MessageBox.Show("Select a texture."); return; }
        var dlg = new SaveFileDialog { FileName = tex[i].Name + ".dds", Filter = "DDS|*.dds" };
        if (dlg.ShowDialog() != true) return;
        try { File.WriteAllBytes(dlg.FileName, DDSIO.GetDDSFile(tex[i])); Log("Texture → " + dlg.FileName); }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
    }

    private void OnTexExportAll(object s, RoutedEventArgs e)
    {
        if (!YtdReady(out var tex)) return;
        var dlg = new OpenFolderDialog { Title = "Export all textures to…" };
        if (dlg.ShowDialog() != true) return;
        string dir = Path.Combine(dlg.FolderName, Path.GetFileNameWithoutExtension(_ytdNode!.Name));
        Directory.CreateDirectory(dir);
        int ok = 0;
        foreach (var t in tex)
        {
            try { File.WriteAllBytes(Path.Combine(dir, t.Name + ".dds"), DDSIO.GetDDSFile(t)); ok++; }
            catch (Exception ex) { Log($"{t.Name}: {ex.Message}"); }
        }
        Log($"Exported {ok}/{tex.Count} textures → {dir}");
    }

    /// <summary>DDS files are used as they are; PNG / JPG / BMP are compressed to DXT1 (opaque) or DXT5 (alpha) with a full mip chain.</summary>
    private static Texture LoadReplacementTexture(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (!Path.GetExtension(path).Equals(".dds", StringComparison.OrdinalIgnoreCase)) bytes = TextureService.BuildDdsFromImage(bytes);
        return DDSIO.GetTexture(bytes);
    }

    private async Task CommitYtdAsync(string what)
    {
        var node = _ytdNode!; var ytd = _ytd!;
        var bytes = ytd.Save();
        string pcName = node.Platform.IsConsole() ? ResourceConverter.NameFor(node.Name, GamePlatform.PcLegacy) : node.Name;
        var r = await _xml.ToPlatformAsync(bytes, pcName, _archive!.Platform);
        foreach (var w in r.Warnings) Log("⚠ " + w);
        string parent = node.Parent?.FullPath ?? _archive.Root.FullPath;
        Editor!.ReplaceFile(node, r.Bytes);
        Log($"{what}: {node.Name} rewritten ({r.Bytes.Length:N0} bytes, {_archive.Platform.DisplayName()})");
        _ytd = null; _ytdNode = null;
        AfterEdit(parent);
    }

    private async void OnTexReplace(object s, RoutedEventArgs e)
    {
        if (!YtdReady(out var tex) || !PrepareForEdit()) return;
        int i = TexPanel.SelectedIndex;
        if (i < 0 || i >= tex.Count) { MessageBox.Show("Select the texture to replace."); return; }
        var open = new OpenFileDialog { Filter = "Images|*.dds;*.png;*.jpg;*.jpeg;*.bmp", Title = "Replace " + tex[i].Name };
        if (open.ShowDialog() != true) return;
        try
        {
            Busy(true, "Replacing texture…");
            var nt = LoadReplacementTexture(open.FileName);
            nt.Name = tex[i].Name; nt.NameHash = tex[i].NameHash;
            tex[i] = nt;
            _ytd!.TextureDict.BuildFromTextureList(tex);
            await CommitYtdAsync("Texture replaced");
            Busy(false, "Texture replaced");
        }
        catch (Exception ex) { Busy(false, "Replace failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Replace texture"); }
    }

    private async void OnTexAdd(object s, RoutedEventArgs e)
    {
        if (!YtdReady(out var tex) || !PrepareForEdit()) return;
        var open = new OpenFileDialog { Filter = "Images|*.dds;*.png;*.jpg;*.jpeg;*.bmp", Title = "Add texture" };
        if (open.ShowDialog() != true) return;
        var name = PromptWindow.Ask(this, "Add texture", "Texture name:", Path.GetFileNameWithoutExtension(open.FileName));
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            Busy(true, "Adding texture…");
            var nt = LoadReplacementTexture(open.FileName);
            nt.Name = name.Trim(); nt.NameHash = JenkHash.GenHash(nt.Name.ToLowerInvariant());
            tex.Add(nt);
            _ytd!.TextureDict.BuildFromTextureList(tex);
            await CommitYtdAsync("Texture added");
            Busy(false, "Texture added");
        }
        catch (Exception ex) { Busy(false, "Add failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Add texture"); }
    }

    private async void OnTexDelete(object s, RoutedEventArgs e)
    {
        if (!YtdReady(out var tex) || !PrepareForEdit()) return;
        int i = TexPanel.SelectedIndex;
        if (i < 0 || i >= tex.Count) { MessageBox.Show("Select a texture."); return; }
        if (MessageBox.Show($"Delete texture '{tex[i].Name}'?", "BetterRPF7", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        try
        {
            tex.RemoveAt(i);
            _ytd!.TextureDict.BuildFromTextureList(tex);
            await CommitYtdAsync("Texture deleted");
        }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message); }
    }

    /// <summary>
    /// CodeWalker layout: &lt;chosen folder&gt;\name.ytd.xml plus &lt;chosen folder&gt;\name\*.dds (a folder named like the dictionary).
    /// </summary>
    private async void OnTexExportXml(object s, RoutedEventArgs e)
    {
        if (_ytdNode == null) { MessageBox.Show("Open a texture dictionary first."); return; }
        var dlg = new OpenFolderDialog { Title = "Export XML + textures to…" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            Busy(true, "Exporting…");
            string shortName = Path.GetFileNameWithoutExtension(_ytdNode.Name);
            string texFolder = Path.Combine(dlg.FolderName, shortName);
            var r = await _xml.ExportAsync(_ytdNode, default, texFolder);
            foreach (var w in r.Warnings) Log("⚠ " + w);
            await File.WriteAllTextAsync(Path.Combine(dlg.FolderName, r.SuggestedFileName), r.XmlText);
            int n = Directory.Exists(texFolder) ? Directory.GetFiles(texFolder, "*.dds").Length : 0;
            Busy(false, $"Exported {r.SuggestedFileName} + {n} texture(s)");
            Log($"XML → {Path.Combine(dlg.FolderName, r.SuggestedFileName)}; textures → {texFolder}");
        }
        catch (Exception ex) { Busy(false, "Export failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Export XML"); }
    }

    private async void OnTexImportXml(object s, RoutedEventArgs e)
    {
        if (_ytdNode == null || _archive == null) { MessageBox.Show("Open the texture dictionary to replace first."); return; }
        var open = new OpenFileDialog { Filter = "Texture dictionary XML (*.ytd.xml)|*.xml", Title = "Import XML (the folder named like the dictionary must be next to it)" };
        if (open.ShowDialog() != true || !PrepareForEdit()) return;
        try
        {
            Busy(true, "Building texture dictionary…");
            var r = await _xml.ImportAsync(open.FileName, _archive.Platform);
            foreach (var w in r.Warnings) Log("⚠ " + w);
            string parent = _ytdNode.Parent?.FullPath ?? _archive.Root.FullPath;
            Editor!.ReplaceFile(_ytdNode, r.FileBytes);
            _ytd = null; _ytdNode = null;
            AfterEdit(parent);
            Busy(false, "Texture dictionary imported");
        }
        catch (Exception ex) { Busy(false, "Import failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Import XML"); }
    }

    // ------------------------------------------------------------------ audio: export / replace / XML
    private async void OnAudioExport(object s, RoutedEventArgs e)
    {
        if (_awcNode == null) { MessageBox.Show("Open an audio file (.awc) first."); return; }
        int i = AudioList.SelectedIndex;
        var name = (_awc?.Streams != null && i >= 0) ? _awc.Streams[i].Name
                 : ((_cawc ?? _pcAwc) != null && i >= 0) ? $"{Path.GetFileNameWithoutExtension(_awcNode.Name)}_{(_cawc ?? _pcAwc)!.Streams[i].Id:X8}"
                 : Path.GetFileNameWithoutExtension(_awcNode.Name);
        var dlg = new SaveFileDialog { FileName = name + ".wav", Filter = "WAV|*.wav" };
        if (dlg.ShowDialog() != true) return;
        try { Busy(true, "Exporting…"); var b = await SelectedWavBytesAsync(i); if (b != null) await File.WriteAllBytesAsync(dlg.FileName, b); Busy(false, "Saved " + dlg.FileName); }
        catch (Exception ex) { Busy(false, "Export failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message); }
    }

    private async void OnAudioExportAll(object s, RoutedEventArgs e)
    {
        if (_awcNode == null || (_awc?.Streams == null && _cawc == null && _pcAwc == null && _music == null)) { MessageBox.Show("Open an audio container (.awc) first."); return; }
        var dlg = new OpenFolderDialog { Title = "Export all streams to…" };
        if (dlg.ShowDialog() != true) return;
        string dir = Path.Combine(dlg.FolderName, Path.GetFileNameWithoutExtension(_awcNode.Name));
        Directory.CreateDirectory(dir);
        int ok = 0;
        Busy(true, "Exporting…");
        int total = _music != null ? 1 : (_cawc ?? _pcAwc)?.Streams.Count ?? _awc!.Streams.Length;
        for (int i = 0; i < total; i++)
        {
            string nm = _music != null ? Path.GetFileNameWithoutExtension(_awcNode.Name) : (_cawc ?? _pcAwc) != null ? $"{(_cawc ?? _pcAwc)!.Streams[i].Id:X8}" : _awc!.Streams[i].Name;
            try { var b = await SelectedWavBytesAsync(i); if (b != null) { await File.WriteAllBytesAsync(Path.Combine(dir, nm + ".wav"), b); ok++; } }
            catch (Exception ex) { Log($"{nm}: {ex.Message}"); }
        }
        Busy(false, $"Exported {ok}/{total} streams");
    }

    /// <summary>Streamed music mixes and read-only (built-in reader) containers have no per-stream editing.</summary>
    private bool NoStreamEdit => (_music != null && _xmaMusic == null) || (_pcAwc != null && _cawc == null && _awc?.Streams == null);

    // ------------------------------------------------------------------ shader files (.fxc PC / Xbox 360, .cgx PS3)
    private void OnUnpackFxc(object s, RoutedEventArgs e)
    {
        var n = Selected;
        if (n == null || n.IsDirectoryLike) { MessageBox.Show("Select a shader file (.fxc / .cgx) first."); return; }
        try
        {
            var data = n.Archive!.Extract(n);
            var dlg = new OpenFolderDialog { Title = "Unpack " + n.Name + " into…" };
            if (dlg.ShowDialog() != true) return;
            string folder = Path.Combine(dlg.FolderName, Path.GetFileNameWithoutExtension(n.Name) + "_" + Path.GetExtension(n.Name).TrimStart('.') + "_unpacked");
            var (manifest, files) = Core.Fxc.FxcPackager.Unpack(data, folder, n.Name);
            Log($"{n.Name}: {files} shader file(s) → {folder}");
            StatusText.Text = $"{files} shaders unpacked. Edit the files and use “Pack shader folder…”.";
        }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Unpack shader file"); }
    }

    private void OnPackFxc(object s, RoutedEventArgs e)
    {
        var open = new OpenFileDialog { Filter = "Unpacked shader manifest (manifest.xml)|manifest.xml|XML|*.xml", Title = "Choose the manifest.xml of an unpacked shader folder" };
        if (open.ShowDialog() != true) return;
        try
        {
            var bytes = Core.Fxc.FxcPackager.Pack(open.FileName, out var name);
            if (_archive == null || _dir == null)
            {
                var save = new SaveFileDialog { FileName = name, Filter = "Shader file|*.fxc;*.cgx|All files|*.*" };
                if (save.ShowDialog() != true) return;
                File.WriteAllBytes(save.FileName, bytes); Log($"Shader file written → {save.FileName} ({bytes.Length:N0} bytes)"); return;
            }
            if (!RequireEditor() || !PrepareForEdit()) return;
            string parent = _dir.FullPath;
            var existing = _dir.Descendants().Where(c => !c.IsDirectoryLike && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            RpfNode? target = existing.Count == 1 ? existing[0] : null;
            if (target == null && Selected is { IsDirectoryLike: false } sel && Path.GetExtension(sel.Name).ToLowerInvariant() is ".fxc" or ".cgx"
                && MessageBox.Show($"No '{name}' in this folder. Replace the selected file '{sel.Name}' with the packed shaders?", "Pack shader folder", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                target = sel;
            if (target != null) { Editor!.ReplaceFile(target, bytes); Log($"Replaced {target.Name} ({bytes.Length:N0} bytes)"); }
            else { Editor!.AddFile(_dir, name, bytes); Log($"Added {name} ({bytes.Length:N0} bytes)"); }
            AfterEdit(parent);
        }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Pack shader folder"); }
    }

    // ------------------------------------------------------------------ Xbox 360 streamed music (XMA2) channels
    private async Task CommitAwcBytesAsync(byte[] bytes, string what)
    {
        var node = _awcNode!;
        string parent = node.Parent?.FullPath ?? _archive!.Root.FullPath;
        Editor!.ReplaceFile(node, bytes);
        Log($"{what}: {node.Name} rewritten ({bytes.Length:N0} bytes)");
        _awc = null; _cawc = null; _pcAwc = null; _music = null; _xmaMusic = null; _awcNode = null;
        AfterEdit(parent);
        await Task.CompletedTask;
    }

    /// <summary>
    /// The mono XMA2 stream(s) of a file: an .xma (mono, or stereo made of two mono streams) is used as is; any other audio (WAV, MP3...) has its
    /// channels separated and each one encoded as its own mono XMA2 with xma2encode (Settings). A stereo file therefore gives two streams.
    /// </summary>
    private async Task<List<XmaMusicAwc.XmaStream>> LoadXmaStreamsAsync(string path, int sampleRate, int maxChannels)
    {
        List<XmaMusicAwc.XmaStream> streams;
        if (Path.GetExtension(path).ToLowerInvariant() is ".xma" or ".xma2")
        {
            var bytes = await File.ReadAllBytesAsync(path);
            streams = await Task.Run(() => XmaMusicAwc.ReadXmaChannels(bytes, sampleRate));
        }
        else
        {
            var xma = _settings.ToolPath(_settings.Xma2EncodeExe, "xma2encode.exe");
            var encoded = await AudioEncoders.EncodeChannelsToXmaAsync(path, _settings.FfmpegExe, xma == "" ? null : xma, sampleRate, maxChannels, Log);
            streams = await Task.Run(() => encoded.Select(b => XmaMusicAwc.ReadXma(b, sampleRate)).ToList());
        }
        foreach (var st in streams) foreach (var line in st.Info) Log("ℹ " + Path.GetFileName(path) + " — " + line);
        return streams;
    }

    private async Task ReplaceXmaChannelAsync()
    {
        var x = _xmaMusic!;
        int ch = AudioList.SelectedIndex - 1;                          // row 0 is the full mix, rows 1.. are the channels
        var open = new OpenFileDialog
        {
            Filter = "Audio or XMA2 (*.wav;*.xma;*.mp3;*.ogg;*.flac)|*.xma;*.xma2;*.wav;*.mp3;*.ogg;*.flac|All files|*.*",
            Title = (ch >= 0 && ch < x.Channels.Count ? $"Audio for channel {ch}" : "Audio for the whole mix") +
                    ": a stereo file fills left → channel 0 and right → channel 1; a mono file fills the selected channel (all channels if none is selected)"
        };
        if (open.ShowDialog() != true || !PrepareForEdit()) return;
        try
        {
            Busy(true, "Checking that this file can be rebuilt safely…");
            if (!await Task.Run(() => x.RebuildReproducesOriginal(out _)))
            {
                Busy(false, "Editing not possible");
                MessageBox.Show($"This file ({x.Channels.Count} channels, blocks of {x.BlockSize:N0} bytes) uses a block layout that the program cannot reproduce exactly, so replacing a channel could damage it.\n\nPlaying and exporting its channels still works.", "Replace channel");
                return;
            }
            Busy(true, "Reading XMA2 and rebuilding the blocks…");
            var rep = new XmaMusicAwc.XmaStream?[x.Channels.Count];
            var streams = await LoadXmaStreamsAsync(open.FileName, x.Channels[Math.Max(0, ch)].SampleRate, x.Channels.Count);
            string what;
            if (streams.Count >= 2)
            {
                for (int i = 0; i < Math.Min(streams.Count, rep.Length); i++) rep[i] = streams[i];
                what = $"{Math.Min(streams.Count, rep.Length)} channels replaced (left → channel 0, right → channel 1)";
            }
            else if (ch >= 0 && ch < rep.Length) { rep[ch] = streams[0]; what = $"Channel {ch} (0x{x.Channels[ch].Hash:X8}) replaced"; }
            else { for (int i = 0; i < rep.Length; i++) rep[i] = streams[0]; what = "All channels replaced with the mono audio"; }
            var bytes = await Task.Run(() => x.Rebuild(rep, out _notesTmp));
            foreach (var n in _notesTmp) Log("ℹ " + n);
            await CommitAwcBytesAsync(bytes, what);
            Busy(false, what);
        }
        catch (Exception ex) { Busy(false, "Replace failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Replace channel"); }
    }
    private string[] _notesTmp = Array.Empty<string>();

    private async Task ExportXmaChannelsAsync()
    {
        var x = _xmaMusic!;
        string baseName = Path.GetFileNameWithoutExtension(_awcNode!.Name);
        try
        {
            int ch = AudioList.SelectedIndex - 1;
            if (ch >= 0 && ch < x.Channels.Count)
            {
                var dlg = new SaveFileDialog { FileName = $"{baseName}_{x.Channels[ch].Hash:X8}.xma", Filter = "XMA2|*.xma" };
                if (dlg.ShowDialog() != true) return;
                await File.WriteAllBytesAsync(dlg.FileName, x.ExportChannelXma(ch));
                Log("Channel → " + dlg.FileName);
            }
            else
            {
                var dlg = new OpenFolderDialog { Title = "Export every channel (.xma) to…" };
                if (dlg.ShowDialog() != true) return;
                for (int i = 0; i < x.Channels.Count; i++)
                    await File.WriteAllBytesAsync(Path.Combine(dlg.FolderName, $"{baseName}_{x.Channels[i].Hash:X8}.xma"), x.ExportChannelXma(i));
                Log($"{x.Channels.Count} channel(s) → {dlg.FolderName}");
            }
        }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Export raw"); }
    }

    private async Task ImportXmaXmlAsync()
    {
        var x = _xmaMusic!;
        var open = new OpenFileDialog { Filter = "AWC XML (*.xml)|*.xml", Title = "Import XML (the channel .xma files must sit in the folder next to it)" };
        if (open.ShowDialog() != true || !PrepareForEdit()) return;
        try
        {
            Busy(true, "Checking that this file can be rebuilt safely…");
            if (!await Task.Run(() => x.RebuildReproducesOriginal(out _)))
            {
                Busy(false, "Editing not possible");
                MessageBox.Show("This file uses a block layout that the program cannot reproduce exactly, so importing channels could damage it.", "Import XML");
                return;
            }
            Busy(true, "Reading channels…");
            var doc = System.Xml.Linq.XDocument.Load(open.FileName);
            string xmlDir = Path.GetDirectoryName(open.FileName)!;
            string awcBase = Path.GetFileNameWithoutExtension(doc.Root?.Attribute("Name")?.Value ?? _awcNode!.Name);
            string[] dirs = { Path.Combine(xmlDir, awcBase), xmlDir };
            var rep = new XmaMusicAwc.XmaStream?[x.Channels.Count]; int changed = 0;
            foreach (var item in doc.Descendants("Item"))
            {
                string? hs = item.Attribute("Hash")?.Value, file = item.Attribute("File")?.Value;
                if (hs == null || file == null) continue;
                uint hash = Convert.ToUInt32(hs.Replace("0x", ""), 16);
                int ci = x.Channels.ToList().FindIndex(c => c.Hash == hash);
                if (ci < 0) continue;
                string stem = Path.GetFileNameWithoutExtension(file);
                string? path = dirs.SelectMany(d => new[] { file, stem + ".wav", stem + ".mp3", stem + ".ogg", stem + ".flac" }.Select(f => Path.Combine(d, f))).FirstOrDefault(File.Exists);
                if (path == null) { Log($"⚠ {file} not found: channel {ci} kept."); continue; }
                var all = await LoadXmaStreamsAsync(path, x.Channels[ci].SampleRate, x.Channels.Count);
                var s = all[Math.Min(ci, all.Count - 1)];                 // stereo file: channel 0 takes left, channel 1 takes right
                bool same = s.Packets.Count == x.Channels[ci].Packets.Count && s.Packets.Zip(x.Channels[ci].Packets).All(t => t.First.AsSpan().SequenceEqual(t.Second));
                if (same) continue;                                       // unchanged
                rep[ci] = s; changed++; Log($"Channel {ci}: new audio from {Path.GetFileName(path)}");
            }
            if (changed == 0) { Busy(false, "Nothing changed"); MessageBox.Show("None of the channel files differs from the audio in the AWC, so nothing was changed."); return; }
            var bytes = await Task.Run(() => x.Rebuild(rep, out _notesTmp));
            foreach (var n in _notesTmp) Log("ℹ " + n);
            await CommitAwcBytesAsync(bytes, $"{changed} channel(s) imported");
            Busy(false, $"{changed} channel(s) imported");
        }
        catch (Exception ex) { Busy(false, "Import failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Import XML"); }
    }

    /// <summary>Explains why the open AWC cannot be edited stream by stream and offers to replace the whole file instead.</summary>
    private void ExplainNoStreamEdit()
    {
        string why = _music != null
            ? $"This is a streamed music AWC ({_music.Channels.Count} channels interleaved in one blocked {_music.Channels[0].CodecName} stream). " +
              "Single channels cannot be replaced, added or deleted, and BetterRPF7 has no encoder able to rebuild that stream."
            : "This container was read by the built-in reader, which can play and export it but not edit it.";
        var r = MessageBox.Show(why + "\n\nDo you want to replace the whole .awc file with another one instead (for example one you built with your own tools)?",
            "Audio", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (r == MessageBoxResult.Yes && _awcNode != null) { SelectNode(_awcNode); OnReplace(this, new RoutedEventArgs()); }
    }

    private async void OnAudioReplace(object s, RoutedEventArgs e)
    {
        if (_awcNode != null && NoStreamEdit) { ExplainNoStreamEdit(); return; }
        if (_xmaMusic != null && _awcNode != null) { await ReplaceXmaChannelAsync(); return; }
        if (_cawc != null && _awcNode != null) { await ReplaceConsoleStreamAsync(); return; }
        if (_awc?.Streams == null || _awcNode == null) { MessageBox.Show("Open an audio container (.awc) first."); return; }
        int i = AudioList.SelectedIndex;
        if (i < 0) { MessageBox.Show("Select a stream."); return; }
        var open = new OpenFileDialog { Filter = "WAV (mono, 16-bit PCM)|*.wav" };
        if (open.ShowDialog() != true || !PrepareForEdit()) return;
        try
        {
            _awc.Streams[i].ParseWavFile(File.ReadAllBytes(open.FileName));
            var data = _awc.Save();
            string parent = _awcNode.Parent?.FullPath ?? _archive!.Root.FullPath;
            Editor!.ReplaceFile(_awcNode, data);
            Log($"Stream {_awc.Streams[i].Name} replaced; {_awcNode.Name} rewritten ({data.Length:N0} bytes)");
            _awc = null; _awcNode = null;
            AfterEdit(parent);
        }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Replace stream"); }
    }

    private async void OnAudioAdd(object s, RoutedEventArgs e)
    {
        if (_awcNode == null || _archive == null) { MessageBox.Show("Open an audio container (.awc) first."); return; }
        if (NoStreamEdit) { ExplainNoStreamEdit(); return; }
        if (_xmaMusic != null) { MessageBox.Show("Channels cannot be added to or deleted from a streamed music AWC (every block holds all channels).\n\nSelect a channel and use Replace to swap its audio."); return; }
        if (_cawc != null) { await AddConsoleStreamAsync(); return; }
        var open = new OpenFileDialog { Filter = "WAV (mono, 16-bit PCM)|*.wav", Title = "WAV to add as a new stream" };
        if (open.ShowDialog() != true) return;
        var name = PromptWindow.Ask(this, "Add stream", "Stream name:", Path.GetFileNameWithoutExtension(open.FileName));
        if (string.IsNullOrWhiteSpace(name) || !PrepareForEdit()) return;
        try
        {
            Busy(true, "Adding stream…");
            var data = await _xml.AddAwcStreamAsync(_awcNode, open.FileName, name.Trim(), _archive.Platform);
            string parent = _awcNode.Parent?.FullPath ?? _archive.Root.FullPath;
            Editor!.ReplaceFile(_awcNode, data);
            _awc = null; _awcNode = null;
            AfterEdit(parent);
            Busy(false, "Stream added");
            Log($"Stream '{name.Trim()}' added ({data.Length:N0} bytes)");
        }
        catch (Exception ex) { Busy(false, "Add failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Add stream"); }
    }

    // ------------------------------------------------------------------ console sound packs: PS3 = MP3, Xbox 360 = XMA2
    private const string AudioFilter = "Audio|*.wav;*.mp3;*.xma;*.ogg;*.flac;*.m4a;*.aac|All files|*.*";

    private static List<AudioItem> MusicItems(AwcMusicInfo mi)
    {
        var res = new List<AudioItem> { new("▶ Full mix (all channels)", mi.SampleRate, (int)mi.MaxSamples, $"{mi.Channels.Count} ch  {mi.Channels[0].CodecName}  {mi.DataSize:N0} bytes", 0) };
        for (int i = 0; i < mi.Channels.Count; i++)
        {
            var c = mi.Channels[i];
            res.Add(new AudioItem($"   channel {i}: 0x{c.Hash:X8}", c.SampleRate, (int)c.Samples, c.CodecName, i + 1));
        }
        return res;
    }

    private static List<AudioItem> ConsoleAudioItems(AwcContainer awc)
    {
        var res = new List<AudioItem>();
        for (int i = 0; i < awc.Streams.Count; i++)
        {
            var st = awc.Streams[i]; var f = awc.FormatOf(st);
            string codec = f == null ? "?" : f.Codec switch { AwcCodec.Mpeg => "MP3", AwcCodec.Xma2 => "XMA2", AwcCodec.Pcm => "PCM", AwcCodec.Ima => "ADPCM", _ => $"0x{f.Codec:X2}" };
            res.Add(new AudioItem($"0x{st.Id:X8}", f?.SampleRate ?? 0, (int)(f?.Samples ?? 0), $"{codec}  {st.Audio?.Length ?? 0:N0} bytes", i));
        }
        return res;
    }

    private async Task<ConsoleAudioStream> EncodeConsoleAudioAsync(string path)
    {
        var plat = _awcNode!.Platform;
        var xma = _settings.ToolPath(_settings.Xma2EncodeExe, "xma2encode.exe");
        var encoded = await AudioEncoders.EncodeForPlatformAsync(path, plat, _settings.FfmpegExe, xma == "" ? null : xma, Log);
        return ConsoleAudio.Build(plat, encoded);
    }

    private async Task CommitConsoleAwcAsync(string what)
    {
        var node = _awcNode!;
        string parent = node.Parent?.FullPath ?? _archive!.Root.FullPath;
        var bytes = _cawc!.ToBytes();
        Editor!.ReplaceFile(node, bytes);
        Log($"{what}: {node.Name} rewritten ({bytes.Length:N0} bytes)");
        _awc = null; _cawc = null; _awcNode = null;
        AfterEdit(parent);
        await Task.CompletedTask;
    }

    private async Task ReplaceConsoleStreamAsync()
    {
        int i = AudioList.SelectedIndex;
        if (i < 0 || i >= _cawc!.Streams.Count) { MessageBox.Show("Select a stream."); return; }
        var open = new OpenFileDialog { Filter = AudioFilter, Title = $"Audio for the stream ({ConsoleAudio.ExtensionFor(_awcNode!.Platform)} is used as is, other formats are converted)" };
        if (open.ShowDialog() != true || !PrepareForEdit()) return;
        try
        {
            Busy(true, "Encoding audio…");
            var a = await EncodeConsoleAudioAsync(open.FileName);
            var st = _cawc.Streams[i];
            var old = _cawc.FormatOf(st);
            if (old != null && old.Peak.HasValue) a.Format.Peak = old.Peak;
            _cawc.SetAudio(st, a.Format, a.Data, a.SeekTable);
            await CommitConsoleAwcAsync($"Stream 0x{st.Id:X8} replaced");
            Busy(false, "Stream replaced");
        }
        catch (Exception ex) { Busy(false, "Replace failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Replace stream"); }
    }

    private async Task AddConsoleStreamAsync()
    {
        var open = new OpenFileDialog { Filter = AudioFilter, Title = $"Audio to add ({ConsoleAudio.ExtensionFor(_awcNode!.Platform)} is used as is, other formats are converted)" };
        if (open.ShowDialog() != true) return;
        var name = PromptWindow.Ask(this, "Add stream", "Stream name (hashed to the stream id):", Path.GetFileNameWithoutExtension(open.FileName));
        if (string.IsNullOrWhiteSpace(name) || !PrepareForEdit()) return;
        try
        {
            Busy(true, "Encoding audio…");
            var a = await EncodeConsoleAudioAsync(open.FileName);
            _cawc!.AddStream(AwcContainer.HashName(name.Trim()), a.Format, a.Data, a.SeekTable);
            await CommitConsoleAwcAsync($"Stream '{name.Trim()}' added");
            Busy(false, "Stream added");
        }
        catch (Exception ex) { Busy(false, "Add failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Add stream"); }
    }

    private async void OnAudioDelete(object s, RoutedEventArgs e)
    {
        if (_awcNode != null && NoStreamEdit) { ExplainNoStreamEdit(); return; }
        if (_xmaMusic != null) { MessageBox.Show("Channels cannot be added to or deleted from a streamed music AWC (every block holds all channels).\n\nSelect a channel and use Replace to swap its audio."); return; }
        if (_cawc == null || _awcNode == null) { MessageBox.Show("Open a console sound pack (.awc) first."); return; }
        int i = AudioList.SelectedIndex;
        if (i < 0 || i >= _cawc.Streams.Count) { MessageBox.Show("Select a stream."); return; }
        if (MessageBox.Show($"Delete stream 0x{_cawc.Streams[i].Id:X8}?", "BetterRPF7", MessageBoxButton.OKCancel) != MessageBoxResult.OK || !PrepareForEdit()) return;
        try { var st = _cawc.Streams[i]; _cawc.Streams.Remove(st); await CommitConsoleAwcAsync($"Stream 0x{st.Id:X8} deleted"); }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message); }
    }

    /// <summary>The audio exactly as stored: .mp3 on PS3, RIFF .xma on Xbox 360.</summary>
    private async void OnAudioExportRaw(object s, RoutedEventArgs e)
    {
        if (_xmaMusic != null && _awcNode != null) { await ExportXmaChannelsAsync(); return; }
        if (_cawc == null || _awcNode == null) { MessageBox.Show("Open a console sound pack (.awc) first."); return; }
        int i = AudioList.SelectedIndex;
        if (i < 0 || i >= _cawc.Streams.Count) { MessageBox.Show("Select a stream."); return; }
        var st = _cawc.Streams[i];
        string ext = ConsoleAudio.ExtensionFor(_awcNode.Platform);
        var dlg = new SaveFileDialog { FileName = $"{Path.GetFileNameWithoutExtension(_awcNode.Name)}_{st.Id:X8}{ext}", Filter = $"{ext.TrimStart('.').ToUpperInvariant()}|*{ext}" };
        if (dlg.ShowDialog() != true) return;
        try { await File.WriteAllBytesAsync(dlg.FileName, ConsoleAudio.ExportRaw(_cawc, st)); Log("Stream → " + dlg.FileName); }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Export raw"); }
    }

    private async void OnAudioExportXml(object s, RoutedEventArgs e)
    {
        if (_awcNode == null) { MessageBox.Show("Open an audio container (.awc) first."); return; }
        var dlg = new OpenFolderDialog { Title = "Export XML + WAV files to…" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            Busy(true, "Exporting…");
            string wavFolder = Path.Combine(dlg.FolderName, Path.GetFileNameWithoutExtension(_awcNode.Name));
            // per-stream WAVs: CodeWalker, then vgmstream by sub-song (not for music, where it can only give the full mix), then the built-in decoder
            Func<int, Task<byte[]?>>? provider = _music != null ? null : i => SelectedWavBytesAsync(i);
            // music / cutscene mixes (e.g. mex_final_mix_32.awc): the full mix decoded by vgmstream is split into one WAV per channel
            byte[]? fullMix = null;
            if (_music != null)
            {
                try
                {
                    string? wavPath = _currentWav;
                    if (wavPath == null || !File.Exists(wavPath)) { var (w, _) = await _audio.DecodeAsync(_awcNode.Name, _awcData ?? _awcNode.Archive!.Extract(_awcNode), null, CancellationToken.None); wavPath = w; }
                    if (wavPath != null && File.Exists(wavPath)) fullMix = await File.ReadAllBytesAsync(wavPath);
                }
                catch (Exception ex) { Log("Music AWC decode: " + ex.Message); }
            }
            var r = await _xml.ExportAwcAsync(_awcNode, wavFolder, provider, CancellationToken.None, fullMix);
            foreach (var w in r.Warnings) Log((w.StartsWith("Note:") ? "ℹ " : "⚠ ") + w);
            if (_xmaMusic != null)
            {
                // the original XMA2 channels: these are what "Import XML + folder" reads back
                Directory.CreateDirectory(wavFolder);
                for (int ci = 0; ci < _xmaMusic.Channels.Count; ci++)
                    await File.WriteAllBytesAsync(Path.Combine(wavFolder, $"{_xmaMusic.Channels[ci].Hash:X8}.xma"), _xmaMusic.ExportChannelXma(ci));
                r = r with { XmlText = XmlService.BuildXmaMusicXml(_awcNode.Name, _awcNode.Platform, _xmaMusic) };
                Log("ℹ Channel files (.xma) written next to the WAVs. Edit / replace them and use Import XML + folder to rebuild the AWC.");
            }
            Directory.CreateDirectory(dlg.FolderName);
            await File.WriteAllTextAsync(Path.Combine(dlg.FolderName, r.SuggestedFileName), r.XmlText);
            int n = Directory.Exists(wavFolder) ? Directory.GetFiles(wavFolder).Length : 0;
            Busy(false, $"Exported {r.SuggestedFileName} + {n} audio file(s)");
            Log($"AWC XML → {Path.Combine(dlg.FolderName, r.SuggestedFileName)}; audio → {wavFolder}");
        }
        catch (Exception ex) { Busy(false, "Export failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Export XML"); }
    }

    private async void OnAudioImportXml(object s, RoutedEventArgs e)
    {
        if (_awcNode == null || _archive == null) { MessageBox.Show("Open an audio container (.awc) first."); return; }
        if (_xmaMusic != null) { await ImportXmaXmlAsync(); return; }
        if (_music != null || _archive.Platform.IsConsole())
        {
            MessageBox.Show("Console and streamed-music AWC files cannot be rebuilt from XML: that needs an XMA2 / MP3 / console-ADPCM encoder, which BetterRPF7 does not have.\n\n" +
                "The XML written for these files is a listing of the streams. What you can do:\n" +
                " • console sound packs: select a stream and use Replace with an already encoded .xma (Xbox 360) or .mp3 (PS3);\n" +
                " • any AWC: replace the whole file with Edit ▸ Replace.", "Import XML");
            return;
        }
        var open = new OpenFileDialog { Filter = "AWC XML (*.awc.xml)|*.xml", Title = "Import XML (the WAV folder must sit next to it)" };
        if (open.ShowDialog() != true || !PrepareForEdit()) return;
        try
        {
            var r = await _xml.ImportAsync(open.FileName, _archive.Platform);
            string parent = _awcNode.Parent?.FullPath ?? _archive.Root.FullPath;
            Editor!.ReplaceFile(_awcNode, r.FileBytes);
            _awc = null; _awcNode = null;
            AfterEdit(parent);
            Log("AWC rebuilt from XML");
        }
        catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Import XML"); }
    }

    // ------------------------------------------------------------------ edited XML (meta / PSO / ymap / ytyp / …) back into the archive
    private async void OnApplyXml(object s, RoutedEventArgs e)
    {
        var n = Selected;
        if (n == null || n.Kind != RpfNodeKind.Resource || _archive == null) { MessageBox.Show("Select the resource whose XML you edited in the Text / XML tab."); return; }
        if (string.IsNullOrWhiteSpace(TextBox2.Text) || !TextBox2.Text.TrimStart().StartsWith("<")) { MessageBox.Show("The Text / XML tab does not hold XML."); return; }
        if (!PrepareForEdit()) return;
        try
        {
            Busy(true, "Building resource from edited XML…");
            string pcName = n.Platform.IsConsole() ? ResourceConverter.NameFor(n.Name, GamePlatform.PcLegacy) : n.Name;
            var dir = Path.Combine(Path.GetTempPath(), "BetterRPF7", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var xmlPath = Path.Combine(dir, pcName + ".xml");
            await File.WriteAllTextAsync(xmlPath, TextBox2.Text);
            var r = await _xml.ImportAsync(xmlPath, _archive.Platform);
            foreach (var w in r.Warnings) Log("⚠ " + w);
            string parent = n.Parent?.FullPath ?? _archive.Root.FullPath;
            Editor!.ReplaceFile(n, r.FileBytes);
            Log($"{n.Name} rebuilt from edited XML ({r.FileBytes.Length:N0} bytes)");
            AfterEdit(parent);
            Busy(false, "XML applied");
        }
        catch (Exception ex) { Busy(false, "Apply failed"); Log("ERROR: " + ex.Message); MessageBox.Show(ex.Message, "Apply XML"); }
    }

    // ------------------------------------------------------------------ misc
    private void OnSettings(object s, RoutedEventArgs e)
    {
        new SettingsWindow(_settings) { Owner = this }.ShowDialog();
        AutoLoadKeys();
    }
    private void OnToggleLog(object s, RoutedEventArgs e) => LogBox.Visibility = LogToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    private void OnExit(object s, RoutedEventArgs e) => Close();
}
