using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using System.Linq;

namespace FpsTune.Wpf.Views;

public partial class DetectView : UserControl
{
    private sealed record CheckItemViewModel(string Name, string Summary, Brush Foreground, string Details = "");
    private List<OptimizationItemViewModel> _detectedItems = new();

    private StateStore.DetectMeta? _lastDetect;
    private bool _detectionInFlight;

    private MetricsSampler? _sampler;
    private bool _suppressGameSwitch;
    private Window? _hostWindow;

    public DetectView()
    {
        InitializeComponent();
        LoadSavedState();
        RefreshLastDetectText();
        Loaded += (_, _) =>
        {
            if (_lastDetect is null)
            {
                _ = RunDetectionAsync();
            }
            StartMonitor();
            StartGameScan();
            if ((_hostWindow = Window.GetWindow(this)) is { } window)
                window.IsVisibleChanged += HostWindow_IsVisibleChanged;
        };
        Unloaded += (_, _) =>
        {
            StopMonitor();
            if (_hostWindow is { } window)
                window.IsVisibleChanged -= HostWindow_IsVisibleChanged;
            _hostWindow = null;
        };
    }

    // 托盘隐藏调用 Window.Hide(), 不触发 Unloaded, 需按可见性联动采样计时器
    private void HostWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
            StartMonitor();
        else
            StopMonitor();
    }

    // ---------- 实时监控（共享应用采样，页面隐藏只取消订阅） ----------

    private void StartMonitor()
    {
        if (_sampler is not null || !IsVisible)
            return;
        _sampler = App.LiveMetrics;
        _sampler.Sampled += Sampler_Sampled;
        App.UpdateLiveMetrics();
        if (_sampler.Buffer.LastOrDefault() is { } latest) Sampler_Sampled(latest);
    }

    private void StopMonitor()
    {
        if (_sampler is null)
            return;
        _sampler.Sampled -= Sampler_Sampled;
        _sampler = null;
        App.UpdateLiveMetrics();
    }

    private void Sampler_Sampled(MetricSample sample)
    {
        var cpu = _sampler?.Buffer.Select(s => s.CpuPercent ?? double.NaN).ToList();
        var mem = _sampler?.Buffer.Select(s => s.MemoryPercent ?? double.NaN).ToList();
        var gpu = _sampler?.Buffer.Select(s => s.GpuPercent ?? double.NaN).ToList();
        var vramRatio = BuildVramSeries();

        if (cpu is not null) MiniChart.Draw(CpuChart, cpu, "AccentBrush");
        if (mem is not null) MiniChart.Draw(MemChart, mem, "ChartSecondaryBrush");
        if (gpu is not null) MiniChart.Draw(GpuChart, gpu, "OkBrush");
        if (vramRatio is not null) MiniChart.Draw(VramChart, vramRatio, "WarningBrush");

        CpuNowText.Text = Fmt(sample.CpuPercent);
        MemNowText.Text = Fmt(sample.MemoryPercent);
        GpuNowText.Text = Fmt(sample.GpuPercent);
        if (sample.VramUsedBytes is { } used)
        {
            VramNowText.Text = sample.VramTotalBytes is { } total && total > 0
                ? $"{used / total * 100.0:0}%"
                : $"{used / 1024.0 / 1024.0:0} MiB";
            VramNoteText.Text = sample.VramTotalBytes is { } t2 && t2 > 0
                ? $"{used / 1024.0 / 1024.0:0} / {t2 / 1024.0 / 1024.0:0} MiB"
                : Str.T("Str.DetectVramHintUnknown");
        }
        else
        {
            VramNowText.Text = Str.T("Str.Unavailable");
            VramNoteText.Text = _sampler?.UnavailableReasons.TryGetValue("vram", out var reason) == true
                ? reason
                : Str.T("Str.DetectVramCounterMissing");
        }
    }

    /// <summary>显存序列：容量可得时为占比 0-100，否则为窗口内相对水位。</summary>
    private List<double>? BuildVramSeries()
    {
        if (_sampler is null)
            return null;
        var buffer = _sampler.Buffer;
        if (buffer.Count == 0)
            return [];
        if (buffer[0].VramTotalBytes is { } total && total > 0)
            return buffer.Select(s => s.VramUsedBytes is { } u ? u / total * 100.0 : double.NaN).ToList();
        var peak = buffer.Where(s => s.VramUsedBytes is not null).Select(s => s.VramUsedBytes ?? 0).DefaultIfEmpty(0).Max();
        if (peak <= 0)
            return [];
        return buffer.Select(s => s.VramUsedBytes is { } u ? u / peak * 100.0 : double.NaN).ToList();
    }

    private static string Fmt(double? v) => v is double d && double.IsFinite(d) ? $"{d:0}%" : "--";

    // ---------- 游戏切换 ----------

    private void StartGameScan(bool refresh = false)
    {
        if (_suppressGameSwitch)
            return;
        _suppressGameSwitch = true;
        GameSwitcher.Items.Clear();
        GameSwitcher.Items.Add(new ComboBoxItem { Content = Str.T("Str.Scanning"), IsEnabled = false });
        GameSwitcher.SelectedIndex = 0;
        _suppressGameSwitch = false;

        Task.Run(async () =>
        {
            try
            {
                var games = GamePathService.DetectAll(refresh);
                await Dispatcher.InvokeAsync(() => FillGameSwitcher(games));
            }
            catch
            {
                await Dispatcher.InvokeAsync(() => FillGameSwitcher(new List<GamePathService.GameCandidate>()));
            }
        });
    }

    private void FillGameSwitcher(IReadOnlyList<GamePathService.GameCandidate> games)
    {
        _suppressGameSwitch = true;
        GameSwitcher.Items.Clear();
        foreach (var g in games)
            GameSwitcher.Items.Add(new ComboBoxItem { Content = g.Name, Tag = g.ExePath, ToolTip = g.ExePath });
        if (games.Count == 0)
            GameSwitcher.Items.Add(new ComboBoxItem { Content = Str.T("Str.NoInstalledGame"), IsEnabled = false });
        GameSwitcher.Items.Add(new ComboBoxItem { Content = Str.T("Str.ManualSpecify"), Tag = "manual" });

        SelectCurrentGame();
    }

    private void SelectCurrentGame()
    {
        _suppressGameSwitch = true;
        var current = AppState.GamePath ?? StateStore.LoadGamePath();
        var idx = -1;
        if (!string.IsNullOrWhiteSpace(current))
        {
            // 同名程序也可能分属不同安装目录，显示与快照一致的完整目标。
            var currentLabel = GamePathService.LabelFor(current);
            for (var i = 0; i < GameSwitcher.Items.Count; i++)
            {
                if (GameSwitcher.Items[i] is not ComboBoxItem ci || ci.Tag is not string path || path.Length == 0)
                    continue;
                if (string.Equals(path, current, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }

            if (idx < 0)
            {
                // 保存路径不在候选里: 把它自身列为当前项, 避免下拉框出现无解释的空白
                GameSwitcher.Items.Insert(0, new ComboBoxItem { Content = currentLabel, Tag = current, ToolTip = current });
                idx = 0;
            }
        }
        GameSwitcher.SelectedIndex = idx;
        _suppressGameSwitch = false;
        RefreshGamePathText();
    }

    private void GameSwitcher_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressGameSwitch)
            return;
        if (GameSwitcher.SelectedItem is not ComboBoxItem ci)
            return;
        if (ci.Tag as string == "manual")
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = Str.T("Str.SelectGameMainExe"), Filter = Str.T("Str.FilterExecutable") };
            if (dlg.ShowDialog() == true)
                ApplyGame(dlg.FileName);
            else
                StartGameScan(); // 取消选择, 恢复显示当前值
            return;
        }
        if (ci.Tag is string path && path.Length > 0)
            ApplyGame(path);
    }

    private void ApplyGame(string path)
    {
        StateStore.GameProfile game;
        try { game = StateStore.AddGame(path); }
        catch (Exception ex) { DialogService.Warning(Str.T("Str.LibraryAdd"), PrivacyScrub.Sanitize(ex.Message)); return; }
        if (!GameContextService.SwitchTo(game.ExePath, detectIfMissing: true))
            DialogService.Warning(Str.T("Str.AppName"), Str.T("Str.SwitchBlockedDetecting"));
        SelectCurrentGame();
    }

    private void RescanGames_Click(object sender, RoutedEventArgs e) => StartGameScan(refresh: true);

    private void RefreshGamePathText()
    {
        var path = AppState.GamePath ?? StateStore.LoadGamePath();
        GamePathText.Text = string.IsNullOrWhiteSpace(path)
            ? Str.T("Str.NoInstalledGameHint")
            : path;
    }

    private async void RunButton_Click(object sender, RoutedEventArgs e)
        => _ = await RunDetectionAsync();

    private void TriageCard_Click(object sender, RoutedEventArgs e)
    {
        var window = new TriageCardWindow { Owner = Window.GetWindow(this) };
        window.ShowDialog();
    }

    public Task<bool> RunOnboardingDetectionAsync()
        => RunDetectionAsync();

    internal async Task<bool> RunDetectionAsync()
    {
        if (_detectionInFlight)
            return false;
        _detectionInFlight = true;

        RunButton.IsEnabled = false;
        LoadButton.IsEnabled = false;
        OutputBox.Text = Str.T("Str.Detecting");
        LastDetectText.Text = Str.T("Str.Detecting");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var gamePath = AppState.GamePath;
            var scan = await Task.Run(() => DetectionService.Scan(gamePath));
            sw.Stop();
            var root = DetectionService.CreateSnapshot(scan);
            StateStore.SaveDetect(root);
            var meta = StateStore.CurrentDetectMeta(DateTime.Now, sw.ElapsedMilliseconds);
            StateStore.SaveDetectMeta(meta);
            // 0.2.0 M2：同步写入当前游戏的逐游戏快照（未建档的游戏只写全局，不建档）。
            var currentGameId = StateStore.FindGameByPath(scan.GamePath)?.Id;
            if (currentGameId is not null)
            {
                StateStore.SaveDetectForGame(currentGameId, root);
                StateStore.SaveDetectMetaForGame(currentGameId, meta);
            }
            AppState.GamePath = scan.GamePath;
            ApplyDetectData(root, showDetails: true, scan.Items);
            _lastDetect = meta;
            RefreshLastDetectText();
            return true;
        }
        catch (Exception ex)
        {
            OutputBox.Text = ex.ToString();
            RefreshLastDetectText();   // 失败不记录，恢复显示上一次的成功结果
            return false;
        }
        finally
        {
            _detectionInFlight = false;
            RunButton.IsEnabled = true;
            LoadButton.IsEnabled = true;
        }
    }

    private void LoadSavedState()
    {
        if (StateStore.LoadCurrentDetection(AppState.GamePath) is not { } saved) return;
        try
        {
            ApplyDetectData(saved.Root, showDetails: false, saved.Items);
            _lastDetect = saved.Meta;
            OutputBox.Text = Str.T("Str.LoadedLastScan");
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
        {
            FailureLog.Record("detect.view-restore", ex);
            ResetDetectedState();
        }
    }

    public bool DetectionInFlight => _detectionInFlight;

    public void OnGameSwitched()
    {
        if (_detectionInFlight) return;
        ResetDetectedState();
        LoadSavedState();
        if (IsLoaded) SelectCurrentGame();
        RefreshLastDetectText();
    }

    private void ResetDetectedState()
    {
        ++_gpuIdentityGeneration;
        _lastDetect = null;
        AppState.DetectJson = null;
        AppState.Items = new List<OptimizationItem>();
        _detectedItems.Clear(); FilterDetectionItems();
        CheckList.ItemsSource = new List<object>();
        CpuText.Text = "--"; GpuText.Text = "--"; RamText.Text = "--"; OsText.Text = "--";
        LaptopText.Text = "--"; AdminText.Text = "--";
        GpuReportedText.Text = ""; GpuReportedText.Visibility = Visibility.Collapsed;
        GamePathText.Text = AppState.GamePath ?? "--";
        OutputBox.Text = Str.T("Str.GameSwitchNeedDetect");
    }

    // ---------- GPU 名字：改过名称时同时显示「真实型号」与「当前上报」 ----------

    private int _gpuIdentityGeneration;

    /// <summary>
    /// 只读推导一次伪装状态（后台线程读注册表，不阻塞页面）。
    /// 未伪装时保持原来的单行显示，不给普通用户多加信息。
    /// </summary>
    private async Task RefreshGpuIdentityLineAsync(string hardwareGpu)
    {
        var generation = ++_gpuIdentityGeneration;
        GpuIdentitySnapshot snapshot;
        try { snapshot = await Task.Run(() => GpuIdentityService.ReadIdentity(hardwareGpu)); }
        catch (Exception ex) { snapshot = new GpuIdentitySnapshot(null, null, false, ex.Message); }
        if (generation != _gpuIdentityGeneration || GpuReportedText is null) return;
        ApplyGpuIdentityLine(hardwareGpu, snapshot);
    }

    internal void ApplyGpuIdentityLine(string hardwareGpu, GpuIdentitySnapshot snapshot)
    {
        if (GpuText is null || GpuReportedText is null) return;
        if (!snapshot.Available || !snapshot.IsDisguised)
        {
            GpuText.Text = hardwareGpu;
            GpuReportedText.Text = "";
            GpuReportedText.Visibility = Visibility.Collapsed;
            return;
        }
        GpuText.Text = Str.T("Str.DetectGpuReal", hardwareGpu);
        GpuReportedText.Text = Str.T("Str.DetectGpuReported", snapshot.ReportedName);
        GpuReportedText.Visibility = Visibility.Visible;
    }

    /// <summary>P3-4：页头状态行——上次检测的完成时间与耗时（未检测过时给出动作指引）。</summary>
    private void RefreshLastDetectText()
    {
        DetectHeading.Text = AppState.GamePath is { Length: > 0 } game
            ? GameContextService.DisplayNameFor(game) : "";
        LastDetectText.Text = _lastDetect is { } meta
            ? Str.T("Str.LastDetectLabel", meta.At.ToString("yyyy-MM-dd HH:mm"), meta.ElapsedMs / 1000.0)
            : Str.T("Str.NeverDetected");
    }

    private void ApplyDetectData(JsonObject root, bool showDetails, IReadOnlyList<OptimizationItem> items)
    {
        AppState.DetectJson = root;
        var hardware = root["hardware"]?.AsObject();
        if (hardware is not null)
        {
            CpuText.Text = hardware["cpu"]?.GetValue<string>() ?? "--";
            GpuText.Text = hardware["gpu"]?.GetValue<string>() ?? "--";
            var ramNode = hardware["ramGB"];
            RamText.Text = ramNode is null ? "--" : ramNode.ToString() + " GB";
            OsText.Text = hardware["os"]?.GetValue<string>() ?? "--";
            LaptopText.Text = hardware["isLaptop"]?.GetValue<bool>() == true ? Str.T("Str.Laptop") : Str.T("Str.Desktop");
            AdminText.Text = hardware["isAdmin"]?.GetValue<bool>() == true ? Str.T("Str.Admin") : Str.T("Str.NormalUser");
        }

        GamePathText.Text = AppState.GamePath ?? "--";

        // 伪装状态是只读推导：概览页读到哪个型号就按那个型号对齐设备。
        if (hardware is not null)
            _ = RefreshGpuIdentityLineAsync(hardware["gpu"]?.GetValue<string>() ?? GpuText.Text);

        var checks = root["checks"]?.AsArray();
        CheckList.ItemsSource = BuildCheckItems(checks);

        AppState.Items = items.ToList();
        var viewModels = AppState.Items
            .Select(i => new OptimizationItemViewModel(i))
            .ToList();
        _detectedItems = viewModels; FilterDetectionItems();

        if (!showDetails)
            return;

        var sb = new StringBuilder();
        sb.AppendLine(Str.T("Str.DetectDumpHardware"));
        sb.AppendLine($"CPU: {CpuText.Text}");
        sb.AppendLine($"GPU: {GpuText.Text}");
        sb.AppendLine(Str.T("Str.DetectDumpMem", RamText.Text));
        sb.AppendLine(Str.T("Str.DetectDumpOs", OsText.Text));
        sb.AppendLine(Str.T("Str.DetectDumpLaptop", LaptopText.Text, AdminText.Text));
        sb.AppendLine(Str.T("Str.DetectDumpGamePath", GamePathText.Text));
        sb.AppendLine();
        sb.AppendLine(Str.T("Str.DetectDumpChecks"));
        if (checks is not null)
        {
            foreach (var c in checks)
                sb.AppendLine($"[{c?["status"]?.GetValue<string>()}] {c?["name"]?.GetValue<string>()}: {c?["message"]?.GetValue<string>()}");
        }
        sb.AppendLine();
        sb.AppendLine(Str.T("Str.DetectDumpItems", AppState.Items.Count));
        foreach (var item in AppState.Items)
        {
            var status = item.Optimized ? Str.T("Str.DetectDumpStatusDone") : Str.T("Str.DetectDumpStatusTodo");
            sb.AppendLine($"{status} {item.Id}  {item.Name}");
            if (!string.IsNullOrWhiteSpace(item.Description))
                sb.AppendLine("      " + Str.T("Str.DetectDumpDescription", item.Description));
            if (!string.IsNullOrWhiteSpace(item.SideEffect))
                sb.AppendLine("      " + Str.T("Str.DetectDumpSideEffect", item.SideEffect));
            if (!string.IsNullOrWhiteSpace(item.Current))
                sb.AppendLine("      " + Str.T("Str.DetectDumpCurrent", item.Current));
            var req = (item.RequiresAdmin ? Str.T("Str.Admin") : Str.T("Str.NormalUser")) +
                      (item.RequiresReboot ? Str.T("Str.RequiresRebootSuffix") : "");
            sb.AppendLine("      " + Str.T("Str.DetectDumpRequirement", req));
            sb.AppendLine();
        }
        sb.AppendLine(Str.T("Str.RawJsonElsewhere"));
        OutputBox.Text = sb.ToString();
    }

    private void LoadButton_Click(object sender, RoutedEventArgs e)
    {
        if (AppState.DetectJson is null)
        {
            DialogService.Info(Str.T("Str.Prompt"), Str.T("Str.RunDetectFirst"));
            return;
        }

        var window = Window.GetWindow(this);
        if (window is MainWindow main)
            main.ShowOptimizePage();
        DialogService.Info(Str.T("Str.Prompt"), Str.T("Str.DetectLoadedItems", AppState.Items.Count));
    }

    private void CopyGamePath_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(AppState.GamePath))
        {
            Clipboard.SetText(AppState.GamePath);
            DialogService.Info(Str.T("Str.GamePath"), Str.T("Str.CopiedGamePath"));
        }
        else
        {
            DialogService.Info(Str.T("Str.GamePath"), Str.T("Str.NoGamePathToCopy"));
        }
    }

    private void CopyDetail_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(OutputBox.Text))
        {
            Clipboard.SetText(OutputBox.Text);
            DialogService.Info(Str.T("Str.DetectDetails"), Str.T("Str.CopiedDetails"));
        }
    }

    private void DetectSection_Checked(object sender, RoutedEventArgs e)
    {
        if (RootScroll is null || sender is not RadioButton { Tag: string section }) return;
        RootScroll.Visibility = section == "overview" ? Visibility.Visible : Visibility.Collapsed;
        DetectItemsSection.Visibility = section == "items" ? Visibility.Visible : Visibility.Collapsed;
        DetectReportSection.Visibility = section == "report" ? Visibility.Visible : Visibility.Collapsed;
    }
    private void DetectFilter_Changed(object sender, RoutedEventArgs e) => FilterDetectionItems();
    private void FilterDetectionItems()
    {
        if (DetectItemList is null || DetectFilterText is null || DetectGroup is null) return;
        var query = DetectFilterText.Text.Trim();
        var group = (DetectGroup.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var filtered = _detectedItems.Where(i => (group.Length == 0 || i.Group == group)
            && (query.Length == 0 || (i.Name + " " + i.Description).Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
        DetectItemList.ItemsSource = filtered;
        DetectItemCount.Text = Str.T("Str.DetectItemCount", filtered.Count, _detectedItems.Count);
    }

    private static IReadOnlyList<CheckItemViewModel> BuildCheckItems(JsonArray? checks)
    {
        if (checks is null || checks.Count == 0)
        {
            return new[]
            {
                new CheckItemViewModel(Str.T("Str.DetectCheckName"), Str.T("Str.StatusNotDetected"), GetStatusBrush(string.Empty))
            };
        }

        return checks.Select(node =>
        {
            var name = node?["name"]?.GetValue<string>() ?? Str.T("Str.DetectCheckItemName");
            var status = node?["status"]?.GetValue<string>() ?? string.Empty;
            var message = node?["message"]?.GetValue<string>() ?? string.Empty;
            var statusLabel = status switch { "ok" => Str.T("Str.StatusOk"), "attention" => Str.T("Str.StatusPending"), "danger" => Str.T("Str.StatusError"), "unknown" => Str.T("Str.StatusNotDetected"), _ => status };
            var summary = string.IsNullOrWhiteSpace(status) && string.IsNullOrWhiteSpace(message)
                ? Str.T("Str.StatusNotDetected")
                : statusLabel;
            return new CheckItemViewModel(name, summary, GetStatusBrush(status), message);
        }).ToList();
    }

    private static Brush GetStatusBrush(string status)
    {
        var key = status switch
        {
            "ok" => "OkBrush",
            "attention" => "WarningBrush",
            "danger" => "DangerBrush",
            _ => "TextSecondaryBrush"
        };

        if (Application.Current?.TryFindResource(key) is Brush brush)
            return brush;
        return Brushes.Gray;
    }
}
