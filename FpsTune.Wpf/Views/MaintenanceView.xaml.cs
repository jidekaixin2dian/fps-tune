using System.IO;
using System.Windows;
using System.Windows.Controls;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class MaintenanceView : UserControl
{
    private readonly ShaderCacheService _service = ShaderCacheService.ForCurrentUser();
    private ShaderCacheService.Preview? _preview;
    private bool _busy;
    private sealed record FolderRow(string Name, string Amount, string Path);
    internal void OpenTuningAudio(bool restore)
    {
        AudioNav.IsChecked = true;
        if (restore) TuningAudio.RevealRestore();
        else AudioSection.ScrollToHome();
    }

    public MaintenanceView() : this(new MemoryCleanupService()) { }
    internal MaintenanceView(MemoryCleanupService memory, BackgroundMemoryService? background = null)
    {
        _memory = memory;
        _background = background ?? new();
        InitializeComponent();
        HealthPanel.ReadMemory = _memory.Read;
        InitializeMemory();
        InitializeInputQueue();
        Loaded += async (_, _) => { await RefreshSnapshotAsync(); await RefreshDiskHealthAsync(); };
    }
    private bool _diskHealthBusy;
    private sealed record DiskHealthView(string Name, string Size, string Summary, string Detail);
    private async Task RefreshDiskHealthAsync()
    {
        if (_diskHealthBusy) return;
        _diskHealthBusy = true; DiskHealthRefresh.IsEnabled = false;
        DiskHealthStatus.Text = Str.T("Str.DiskHealthLoading");
        try
        {
            var snapshot = await Task.Run(DiskHealthService.Read);
            DiskHealthList.ItemsSource = snapshot.Disks.Select(d => new DiskHealthView(d.Name,
                DiskHealthService.FormatSize(d.SizeBytes), d.Bus + " · " + d.Health, d.Detail)).ToList();
            DiskHealthStatus.Text = snapshot.Error is { } error ? error : snapshot.Boundary;
        }
        catch (Exception ex) { DiskHealthStatus.Text = PrivacyScrub.Sanitize(ex.Message); }
        finally { _diskHealthBusy = false; DiskHealthRefresh.IsEnabled = true; }
    }
    private async void DiskHealthRefresh_Click(object sender, RoutedEventArgs e) => await RefreshDiskHealthAsync();
    private bool _snapshotBusy;
    private sealed record DriveRow(string Name, string Amount, double UsedPercent, bool LowSpace);
    private sealed record ProcessRow(string Name, int Pid, string Amount);
    private void Section_Checked(object sender, RoutedEventArgs e)
    {
        if (StorageSection is null || sender is not RadioButton { Tag: string tag }) return;
        FrameworkElement[] sections = [StorageSection, ProcessesSection, TroubleshootSection, AudioSection, NetworkSection, SensitivitySection, InputSection, HealthSection];
        for (var i = 0; i < sections.Length; i++)
            sections[i].Visibility = tag == i.ToString() ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "4" && NetworkSection.Content is null) NetworkSection.Content = new NetworkToolsPanel();
        foreach (var section in sections.Where(s => s.Visibility == Visibility.Visible)) Controls.UiMotion.Enter(section);
        if (tag == "1" && IsLoaded) { _ = RefreshMemoryAppsAsync(); _ = RefreshMemoryLiveAsync(); }
    }
    private void Health_Click(object sender, RoutedEventArgs e) => HealthNav.IsChecked = true;
    internal void OpenMemoryTool(string target)
    {
        if (target == "health") HealthNav.IsChecked = true;
        else ProcessesNav.IsChecked = true;
    }
    internal void OpenNetworkTool(string target)
    {
        NetworkNav.IsChecked = true;
        if (NetworkSection.Content is NetworkToolsPanel panel) panel.ShowPorts(target == "ports");
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (HealthNav.IsChecked == true) await HealthPanel.RefreshAsync();
        else await RefreshSnapshotAsync();
    }
    private async Task RefreshSnapshotAsync()
    {
        if (_snapshotBusy || _busy) return;
        _snapshotBusy = true;
        SetMemoryBusy(true);
        SnapshotStatus.Text = Str.T("Str.MaintenanceLoading");
        try
        {
            var snapshot = await Task.Run(() => (Drives: MaintenanceService.ReadDrives(), Processes: MaintenanceService.ReadProcesses()));
            Drives.ItemsSource = snapshot.Drives.Items.Select(d => new DriveRow(d.Name,
                Str.T("Str.MaintenanceFree", $"{d.Available / (1024d * 1024 * 1024):F1} GiB", $"{d.Total / (1024d * 1024 * 1024):F1} GiB"), d.UsedPercent, d.LowSpace));
            Processes.ItemsSource = snapshot.Processes.Items.Select(p => new ProcessRow(p.Name, p.Pid, Size(p.WorkingSet)));
            NoDrives.Visibility = snapshot.Drives.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            NoProcesses.Visibility = snapshot.Processes.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SnapshotStatus.Text = Str.T("Str.MaintenanceReady", DateTime.Now.ToString("HH:mm:ss"), snapshot.Drives.Unavailable + snapshot.Processes.Unavailable);
            try { ShowMemory(await Task.Run(_memory.Read)); }
            catch (Exception ex) { ShowMemoryUnavailable(ex.Message); }
        }
        catch (Exception ex) { SnapshotStatus.Text = PrivacyScrub.Sanitize(ex.Message); }
        finally { _snapshotBusy = false; SetMemoryBusy(false); }
    }
    private void OpenTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } button) return;
        try
        {
            MaintenanceService.Open(id);
            ToolStatus.Text = Str.T("Str.MaintenanceOpened", button.ToolTip ?? button.Content);
        }
        catch (Exception ex) { ToolStatus.Text = PrivacyScrub.Sanitize(ex.Message); }
    }
    private static string Size(long bytes) => $"{bytes / (1024d * 1024):F1} MiB";
    private sealed record BgRow(string Name, int Pid, string Value);
    private bool _bgCheckBusy;
    private async void BgCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_bgCheckBusy || _busy) return;
        _bgCheckBusy = true;
        BgCheckButton.IsEnabled = false;
        BgCheckStatus.Text = Str.T("Str.BgCheckRunning", (int)BackgroundResourceCheck.Window.TotalSeconds);
        try
        {
            var result = await Task.Run(() => BackgroundResourceCheck.RunAsync(CancellationToken.None));
            BgCpuList.ItemsSource = result.TopCpu.Select(s => new BgRow(s.Name, s.Pid, Str.T("Str.BgCheckCpuValue", s.CpuPercent)));
            BgDiskList.ItemsSource = result.TopDisk.Select(s => new BgRow(s.Name, s.Pid, Str.T("Str.BgCheckDiskValue", s.DiskBytesPerSecond!.Value)));
            BgCpuTitle.Visibility = result.TopCpu.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            BgCpuList.Visibility = result.TopCpu.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            BgDiskTitle.Visibility = result.TopDisk.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            BgDiskList.Visibility = result.TopDisk.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            BgNetworkText.Visibility = Visibility.Visible;
            BgNetworkText.Text = result.NetworkAvailable
                ? Str.T("Str.BgCheckNetwork", result.NetworkBytesPerSecond / 1024.0)
                : Str.T("Str.BgCheckNetworkUnavailable");
            BgCheckStatus.Text = Str.T("Str.BgCheckDone", result.SampleSeconds, result.ProcessCount, result.Unavailable);
        }
        catch (Exception ex) { BgCheckStatus.Text = PrivacyScrub.Sanitize(ex.Message); }
        finally { _bgCheckBusy = false; BgCheckButton.IsEnabled = true; }
    }
    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true; ScanButton.IsEnabled = CleanButton.IsEnabled = false;
        _preview = null;
        Summary.Text = Str.T("Str.CacheScanning");
        try
        {
            _preview = await Task.Run(_service.Scan);
            Summary.Text = Str.T("Str.CacheSummary", _preview.Entries.Count, Size(_preview.Bytes));
            Folders.ItemsSource = _preview.Folders.Select(f => new FolderRow(Path.GetFileName(f.Path), Str.T("Str.CacheSummary", f.Files, Size(f.Bytes)), f.Path));
            Skipped.Text = _preview.Truncated ? Str.T("Str.CacheTruncated") : Str.T("Str.CacheSkipped", _preview.Skipped.Count);
            CleanButton.IsEnabled = !_preview.Truncated && _preview.Entries.Count > 0;
        }
        catch (Exception ex) { Summary.Text = PrivacyScrub.Sanitize(ex.Message); }
        finally { _busy = false; ScanButton.IsEnabled = true; }
    }
    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _preview is null) return;
        if (App.SessionService.IsRunning) { Summary.Text = Str.T("Str.CacheBusy"); return; }
        if (!DialogService.Confirm(Str.T("Str.ShaderCache"),
            Str.T("Str.CacheConfirm", _preview.Entries.Count, Size(_preview.Bytes)), confirmText: Str.T("Str.CacheClean"))) return;
        _busy = true; ScanButton.IsEnabled = CleanButton.IsEnabled = false;
        var preview = _preview; _preview = null;
        try
        {
            var result = await Task.Run(() => _service.Clean(preview));
            Summary.Text = Str.T("Str.CacheCleaned", result.Deleted, Size(result.Bytes), result.Skipped.Count);
            Folders.ItemsSource = null;
            Skipped.Text = result.Skipped.Count == 0 ? "" : Str.T("Str.CacheSkipped", result.Skipped.Count);
        }
        catch (Exception ex) { Summary.Text = PrivacyScrub.Sanitize(ex.Message); }
        finally { _busy = false; ScanButton.IsEnabled = true; }
    }
}
