using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using BetterRPF7.Core;
using BetterRPF7.Core.Model;
using BetterRPF7.Services;
using Microsoft.Win32;

namespace BetterRPF7.Views;

/// <summary>One .rpf file found in the folder being searched.</summary>
public sealed class RpfFileItem : INotifyPropertyChanged
{
    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    public string Folder { get; init; } = "";
    public long SizeBytes { get; init; }
    public string SizeText => SizeBytes >= 1L << 30 ? $"{SizeBytes / (double)(1L << 30):F2} GB" : SizeBytes >= 1L << 20 ? $"{SizeBytes / (double)(1L << 20):F1} MB" : $"{SizeBytes / 1024.0:F0} KB";
    private string _platform = "…";
    public string Platform { get => _platform; set { _platform = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Platform))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// "Open folder": pick a folder (the game folder, a mods folder...), see every .rpf below it and find one by typing part of its name or path.
/// Double-click (or Enter / the Open button) opens the archive in the main window; this window stays open to open the next one.
/// </summary>
public sealed class RpfFolderWindow : Window
{
    private readonly AppSettings _settings;
    private readonly Action<string> _open;
    private readonly ObservableCollection<RpfFileItem> _all = new();
    private readonly ICollectionView _view;
    private readonly TextBox _folderBox = new() { VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
    private readonly TextBox _filterBox = new() { VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Words from the name or the folder; all of them must match" };
    private readonly CheckBox _sub = new() { Content = "Include subfolders", IsChecked = true, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly ListView _list = new();
    private readonly TextBlock _status = new() { Margin = new Thickness(0, 6, 0, 0) };
    private CancellationTokenSource? _cts;
    private string _sortKey = nameof(RpfFileItem.Name); private ListSortDirection _sortDir = ListSortDirection.Ascending;

    public RpfFolderWindow(AppSettings settings, Action<string> open)
    {
        _settings = settings; _open = open;
        Title = "Open folder — find RPF files"; Width = 980; Height = 620; MinWidth = 640; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new Grid { Margin = new Thickness(10) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var browse = new Button { Content = "Browse…", Padding = new Thickness(12, 3, 12, 3) };
        var rescan = new Button { Content = "Rescan", Padding = new Thickness(12, 3, 12, 3), Margin = new Thickness(6, 0, 0, 0) };
        DockPanel.SetDock(rescan, Dock.Right); DockPanel.SetDock(browse, Dock.Right); DockPanel.SetDock(_sub, Dock.Right);
        top.Children.Add(rescan); top.Children.Add(browse); top.Children.Add(_sub); top.Children.Add(_folderBox);
        Grid.SetRow(top, 0); root.Children.Add(top);

        var fbar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var lbl = new TextBlock { Text = "Search", VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(lbl, Dock.Left);
        fbar.Children.Add(lbl); fbar.Children.Add(_filterBox);
        Grid.SetRow(fbar, 1); root.Children.Add(fbar);

        var gv = new GridView();
        void Col(string header, string path, double w) => gv.Columns.Add(new GridViewColumn { Header = new GridViewColumnHeader { Content = header, Tag = path }, DisplayMemberBinding = new Binding(path), Width = w });
        Col("Name", nameof(RpfFileItem.Name), 250); Col("Platform", nameof(RpfFileItem.Platform), 110); Col("Size", nameof(RpfFileItem.SizeText), 80); Col("Folder", nameof(RpfFileItem.Folder), 480);
        _list.View = gv; _list.ItemsSource = _all; _list.SelectionMode = SelectionMode.Single;
        Grid.SetRow(_list, 2); root.Children.Add(_list);

        var bottom = new DockPanel();
        var openBtn = new Button { Content = "Open", Padding = new Thickness(18, 3, 18, 3), IsDefault = true };
        DockPanel.SetDock(openBtn, Dock.Right);
        bottom.Children.Add(openBtn); bottom.Children.Add(_status);
        Grid.SetRow(bottom, 3); root.Children.Add(bottom);
        Content = root;

        _view = CollectionViewSource.GetDefaultView(_all);
        _view.Filter = o => Matches((RpfFileItem)o);
        _view.SortDescriptions.Add(new SortDescription(_sortKey, _sortDir));

        browse.Click += (_, _) => Browse();
        rescan.Click += (_, _) => Scan(_folderBox.Text);
        openBtn.Click += (_, _) => OpenSelected();
        _folderBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) Scan(_folderBox.Text); };
        _filterBox.TextChanged += (_, _) => { _view.Refresh(); UpdateStatus(); };
        _filterBox.KeyDown += (_, e) => { if (e.Key == Key.Down && _list.Items.Count > 0) { _list.SelectedIndex = Math.Max(0, _list.SelectedIndex); (_list.ItemContainerGenerator.ContainerFromIndex(_list.SelectedIndex) as ListViewItem)?.Focus(); } };
        _sub.Click += (_, _) => Scan(_folderBox.Text);
        _list.MouseDoubleClick += (_, e) => { if (e.OriginalSource is FrameworkElement fe && fe.DataContext is RpfFileItem) OpenSelected(); };
        _list.KeyDown += (_, e) => { if (e.Key == Key.Enter) OpenSelected(); };
        _list.AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(OnHeaderClick));
        Closed += (_, _) => _cts?.Cancel();
        Loaded += (_, _) => { _filterBox.Focus(); if (!string.IsNullOrWhiteSpace(_folderBox.Text)) Scan(_folderBox.Text); };

        _folderBox.Text = settings.LastRpfFolder;
    }

    /// <summary>Shows the window on a folder (used when a folder is dropped on the main window).</summary>
    public void ShowFolder(string folder) { _folderBox.Text = folder; Scan(folder); }

    private void Browse()
    {
        var dlg = new OpenFolderDialog { Title = "Folder to search for .rpf files" };
        if (Directory.Exists(_folderBox.Text)) dlg.InitialDirectory = _folderBox.Text;
        if (dlg.ShowDialog() == true) { _folderBox.Text = dlg.FolderName; Scan(dlg.FolderName); }
    }

    private bool Matches(RpfFileItem it)
    {
        var words = _filterBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var w in words)
            if (it.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) < 0 && it.Folder.IndexOf(w, StringComparison.OrdinalIgnoreCase) < 0) return false;
        return true;
    }

    private void UpdateStatus()
    {
        int shown = _list.Items.Count;
        _status.Text = _all.Count == 0 ? "No .rpf files found." : shown == _all.Count ? $"{_all.Count} RPF file(s)." : $"{shown} of {_all.Count} RPF file(s) match.";
    }

    private void OnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader h || h.Tag is not string key) return;
        if (key == nameof(RpfFileItem.SizeText)) key = nameof(RpfFileItem.SizeBytes);
        _sortDir = key == _sortKey && _sortDir == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        _sortKey = key;
        _view.SortDescriptions.Clear(); _view.SortDescriptions.Add(new SortDescription(key, _sortDir));
    }

    private void OpenSelected()
    {
        if (_list.SelectedItem is not RpfFileItem it) { _status.Text = "Select an archive first."; return; }
        _open(it.FullPath);
        _status.Text = "Opening " + it.Name + "…";
    }

    private async void Scan(string folder)
    {
        folder = (folder ?? "").Trim().Trim('"');
        _cts?.Cancel();
        if (!Directory.Exists(folder)) { _all.Clear(); _status.Text = string.IsNullOrEmpty(folder) ? "Choose a folder with Browse…" : "Folder not found."; return; }
        _settings.LastRpfFolder = folder; try { _settings.Save(); } catch { }
        var cts = _cts = new CancellationTokenSource(); var ct = cts.Token;
        _all.Clear(); _status.Text = "Scanning…";
        bool recurse = _sub.IsChecked == true;
        try
        {
            var found = await Task.Run(() =>
            {
                var list = new List<RpfFileItem>();
                var opt = new EnumerationOptions { RecurseSubdirectories = recurse, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var path in Directory.EnumerateFiles(folder, "*.rpf", opt))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var fi = new FileInfo(path);
                        string rel = Path.GetDirectoryName(Path.GetRelativePath(folder, path)) ?? "";
                        list.Add(new RpfFileItem { Name = fi.Name, FullPath = path, SizeBytes = fi.Length, Folder = string.IsNullOrEmpty(rel) ? "." : rel });
                    }
                    catch (Exception) { /* a file that vanished or cannot be read: skip it */ }
                }
                return list;
            }, ct);
            if (ct.IsCancellationRequested) return;
            foreach (var it in found) _all.Add(it);
            UpdateStatus();
            // what kind of RPF each one is: the first 16 bytes of every file, read in the background
            await Task.Run(() =>
            {
                foreach (var it in found)
                {
                    if (ct.IsCancellationRequested) return;
                    string text;
                    try { var r = RpfSniffer.Sniff(it.FullPath); text = r.Format == RpfFormat.NotRpf ? "not an RPF7" : r.Platform.DisplayName(); }
                    catch (Exception) { text = "unreadable"; }
                    Dispatcher.InvokeAsync(() => it.Platform = text);
                }
            }, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _status.Text = "Scan failed: " + ex.Message; }
    }
}
