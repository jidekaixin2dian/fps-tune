using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;

namespace FpsTune.Wpf.Views;

public partial class QuickOptimizeView : UserControl
{
    /// <summary>首页大卡/方案 chips 跳入时预选的方案档位（消费一次）。</summary>
    internal static string? PendingPreset;
    internal Func<IReadOnlyList<string>, string?, Task<NativeOptimizationEngine.ApplyReceipt>>? ApplyItemsOverride { get; set; }

    private sealed record ResultRow(string Name, bool Ok, bool Skipped, string StateText, string Message)
    {
        public bool Failed => !Ok && !Skipped;
    }

    /// <summary>带负载的下拉项（DLSS 档位等）。</summary>
    private sealed record ComboPreset<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    /// <summary>生成式滤镜预设（没有 .icc 文件，应用时按枚举即时生成字节）。</summary>
    internal sealed record GeneratedFilterChoice(string Label, IccFilterPreset Preset)
    {
        public override string ToString() => Label;
    }

    private StateStore.GameProfile? _game;
    private Task? _choices;
    private bool _reloadAfterRun;
    private bool _running;
    private int _gameRequest;
    private string? _lastGameContext;

    public QuickOptimizeView()
    {
        InitializeComponent();
        Loaded += (_, _) => _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        // 快速切页仍共用一次初始化，最后一次进入决定游戏和方案。
        if (_running) { _reloadAfterRun = true; return; }
        _reloadAfterRun = false;
        var request = ++_gameRequest;
        RunButton.IsEnabled = GameBox.IsEnabled = false;
        await (_choices ??= LoadChoicesAsync());
        if (request != _gameRequest || !IsLoaded) return;
        if (PendingPreset is { } presetKey)
        {
            PendingPreset = null;
            var index = _plans.FindIndex(p => p.Key == presetKey);
            if (index >= 0) PlanBox.SelectedIndex = index;
        }
        await ReloadGamesAsync(request);
    }

    private async Task LoadChoicesAsync()
    {
        // DLSS 超分下拉（可选覆盖）：跟随游戏内设置 + 各官方预设
        foreach (var (key, preset) in new[] {
            ("Str.QuickOptDlssFollow", DlssPreset.FollowGame),
            ("Str.QuickOptDlssLatest", DlssPreset.Latest),
            ("Str.QuickOptDlssM", DlssPreset.PresetM),
            ("Str.QuickOptDlssK", DlssPreset.PresetK),
            ("Str.QuickOptDlssJ", DlssPreset.PresetJ),
            ("Str.QuickOptDlssE", DlssPreset.PresetE) })
            DlssBox.Items.Add(new ComboPreset<DlssPreset>(Str.T(key), preset));
        DlssBox.SelectedIndex = 0;

        // 方案 chips（来自 catalog 预设）+ 预览：改任何一项都立刻刷新"这个方案会做什么"
        BuildPlanChoices();
        DlssBox.SelectionChanged += (_, _) => UpdatePlanPreview();
        PowerCheck.Checked += (_, _) => UpdatePlanPreview();
        PowerCheck.Unchecked += (_, _) => UpdatePlanPreview();

        // 分辨率下拉（可选）：跟随当前 + 该屏可用模式（按宽×高归组取最高刷新率）
        await LoadResolutionsAsync();

        // 滤镜场景下拉（可选）：不套滤镜 + 内置 .icc 预设 + 生成式预设（白天/鲜艳等，与滤镜页同一套枚举）
        FilterBox.Items.Add(Str.T("Str.QuickOptFilterNone"));
        try
        {
            var presets = await Task.Run(() => GameFilterLibrary.Presets);
            foreach (var preset in presets)
                FilterBox.Items.Add(preset);
            foreach (var generated in Enum.GetValues<IccFilterPreset>())
                FilterBox.Items.Add(new GeneratedFilterChoice(ScreenColorSettings.TitleFor(generated), generated));
        }
        catch (Exception ex) { RunStatus.Text = PrivacyScrub.Sanitize(ex.Message); }
        FilterBox.SelectedIndex = 0;
        FilterBox.SelectionChanged += (_, _) => UpdatePlanPreview();
        UpdatePlanPreview();
    }

    private async Task ReloadGamesAsync(int request)
    {
        try
        {
            var games = await Task.Run(GameLibraryService.Read);
            if (request != _gameRequest) return;
            var current = AppState.GamePath;
            var preserve = string.Equals(current, _lastGameContext, StringComparison.OrdinalIgnoreCase) ? _game?.Id : null;
            _lastGameContext = current;
            GameBox.ItemsSource = games;
            GameBox.SelectedItem = games.FirstOrDefault(g => g.Id == preserve) ?? games.FirstOrDefault(g =>
                string.Equals(g.ExePath, current, StringComparison.OrdinalIgnoreCase)) ?? games.FirstOrDefault();
            RunButton.IsEnabled = GameBox.IsEnabled = _game is not null;
            if (games.Count == 0)
            {
                RunStatus.Text = Str.T("Str.QuickOptNoGame");
                if (AddGameShortcutButton is not null) AddGameShortcutButton.Visibility = Visibility.Visible;
            }
            else if (AddGameShortcutButton is not null)
            {
                AddGameShortcutButton.Visibility = Visibility.Collapsed;
                if (RunStatus.Text == Str.T("Str.QuickOptNoGame")) RunStatus.Text = "";
            }
        }
        catch (Exception ex)
        {
            if (request != _gameRequest) return;
            GameBox.ItemsSource = null;
            AddGameShortcutButton.Visibility = Visibility.Visible;
            RunStatus.Text = PrivacyScrub.Sanitize(ex.Message);
        }
    }

    private void OpenGames_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.NavigateTo("games");
    }

    private void GameBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => _game = GameBox.SelectedItem as StateStore.GameProfile;

    /// <summary>下拉项：null 表示跟随当前分辨率，否则是某个显示模式。</summary>
    private sealed record ResolutionChoice(string Label, int Width, int Height, int Hz)
    {
        public override string ToString() => Label;
    }

    private string? _resolutionIdentity;

    private async Task LoadResolutionsAsync()
    {
        try
        {
            var (identity, modes) = await Task.Run<(string? Identity, IReadOnlyList<DisplayMode> Modes)>(() =>
            {
                var display = DisplayTopology.GetDisplays().FirstOrDefault();
                if (display is null) return (null, []);
                var key = DisplayTopology.Identity(display);
                return (key, ResolutionService.Read(key).Modes);
            });
            _resolutionIdentity = identity;
            ResolutionBox.Items.Add(new ResolutionChoice(Str.T("Str.QuickOptResolutionFollow"), 0, 0, 0));
            foreach (var mode in modes
                         .GroupBy(m => (m.Width, m.Height))
                         .Select(g => g.OrderByDescending(m => m.Hz).First())
                         .OrderByDescending(m => m.Width).ThenByDescending(m => m.Height))
                ResolutionBox.Items.Add(new ResolutionChoice($"{mode.Width}×{mode.Height} @ {mode.Hz}Hz", mode.Width, mode.Height, mode.Hz));
            ResolutionBox.SelectedIndex = 0;
            ResolutionBox.SelectionChanged += (_, _) => UpdatePlanPreview();
            UpdatePlanPreview();
        }
        catch (Exception ex)
        {
            RunStatus.Text = PrivacyScrub.Sanitize(ex.Message);
        }
    }

    /// <summary>应用选中的分辨率：走分辨率页同一套试用+确认契约（失败会自动回滚）。</summary>
    private async Task<string?> ApplyResolutionAsync()
    {
        if (ResolutionBox?.SelectedItem is not ResolutionChoice { Width: > 0 } choice) return null;
        if (_resolutionIdentity is not { } identity) throw new InvalidOperationException(Str.T("Str.QuickOptResolutionUnavailable"));
        var plan = await Task.Run(() => ResolutionService.Plan(identity, choice.Width, choice.Height, choice.Hz, null));
        var token = await Task.Run(() => ResolutionService.Begin(identity, plan));
        await Task.Run(() => ResolutionService.Confirm(identity, token));
        return choice.Label;
    }

    private void Plan_Changed(object sender, SelectionChangedEventArgs e) => UpdatePlanPreview();

    private string SelectedPreset
    {
        get
        {
            var index = PlanBox?.SelectedIndex ?? -1;
            return index >= 0 && index < _plans.Count ? _plans[index].Key : "balanced";
        }
    }

    private readonly List<(string Key, string Label)> _plans = [];

    /// <summary>方案下拉：catalog 里的预设 + 全量。新预设只要写进 catalog.json 就会自动出现。</summary>
    private void BuildPlanChoices()
    {
        if (PlanBox is null) return;
        _plans.Clear();
        var entries = new List<(string Key, string? LabelKey)> { ("balanced", "Str.PlanBalanced"), ("safe-only", "Str.PlanSafe") };
        foreach (var name in OptimizationCatalog.PresetNames)
            if (name is not ("balanced" or "safe-only"))
                entries.Add((name, name switch
                {
                    "competitive" => "Str.PlanCompetitive",
                    "visual" => "Str.PlanVisual",
                    "laptop" => "Str.PlanLaptop",
                    "stream" => "Str.PlanStream",
                    _ => null,
                }));
        entries.Add(("full", "Str.PlanFull"));

        foreach (var (key, labelKey) in entries)
            _plans.Add((key, labelKey is null ? key : Str.T(labelKey)));
        PlanBox.ItemsSource = _plans.Select(p => p.Label).ToArray();
        PlanBox.SelectedIndex = 0;
    }

    private static string[] SelectedItems(string preset, bool power)
    {
        var available = OptimizationCatalog.Items.Where(i => i.Available).Select(i => i.Id).ToHashSet();
        return QuickOptimizePlan.Resolve(preset, power).Where(available.Contains).ToArray();
    }

    /// <summary>方案预览：会执行多少项、分布在哪几类，以及本次还附带做什么。</summary>
    private void UpdatePlanPreview()
    {
        if (PlanPreviewText is null || PowerCheck is null) return;
        IReadOnlyList<string> ids;
        try { ids = SelectedItems(SelectedPreset, PowerCheck.IsChecked == true); }
        catch (Exception ex)
        {
            PlanPreviewText.Text = PrivacyScrub.Sanitize(ex.Message);
            PlanGroups.ItemsSource = null;
            PlanPreviewExtras.Text = "";
            return;
        }

        PlanGroups.ItemsSource = ids
            .Select(id => OptimizationCatalog.Items.FirstOrDefault(item => item.Id == id))
            .OfType<OptimizationItemDefinition>()
            .GroupBy(item => item.Group)
            .OrderByDescending(g => g.Count())
            .Select(g => new { Label = CatalogGroups.Display(g.Key), Count = g.Count(), Share = 100d * g.Count() / ids.Count })
            .ToList();
        PlanPreviewText.Text = Str.T("Str.QuickSettingsCount", ids.Count);
        FullNotice.Visibility = ids.Contains(MemoryCompression.Id) ? Visibility.Visible : Visibility.Collapsed;

        var included = OptimizationCatalog.ResolvePreset(SelectedPreset).Contains(QuickOptimizePlan.PowerOverlayPerfId)
            && ids.Contains(QuickOptimizePlan.PowerOverlayPerfId);
        PowerIncluded.Visibility = included ? Visibility.Visible : Visibility.Collapsed;
        PowerCheck.Visibility = included ? Visibility.Collapsed : Visibility.Visible;
        PowerCheck.IsEnabled = OptimizationCatalog.Items.Any(i => i.Id == QuickOptimizePlan.PowerOverlayPerfId && i.Available);
        var extras = new List<string>();
        if (ids.Contains(QuickOptimizePlan.PowerOverlayPerfId)) extras.Add(Str.T("Str.QuickOptPlanExtraPower"));
        if (ResolutionBox?.SelectedItem is ResolutionChoice { Width: > 0 } resolution) extras.Add(resolution.Label);
        if (DlssBox?.SelectedItem is ComboPreset<DlssPreset> { Value: not DlssPreset.FollowGame } dlss) extras.Add("DLSS " + dlss.Label);
        switch (FilterBox?.SelectedItem)
        {
            case GameFilterPreset preset:
                extras.Add(preset.Vibrance is { } v ? $"{preset.Name}（振动 {v}%）" : preset.Name);
                break;
            case GeneratedFilterChoice generated:
                extras.Add(generated.Label);
                break;
        }
        PlanPreviewExtras.Text = extras.Count > 0
            ? Str.T("Str.QuickOptPlanPreviewExtras", string.Join(" · ", extras))
            : Str.T("Str.QuickOptPlanPreviewNone");
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_running || !RunButton.IsEnabled) return;
        if (_game is not { } game)
        {
            RunStatus.Text = Str.T("Str.QuickOptNoGame");
            return;
        }
        var preset = SelectedPreset;
        var applyPower = PowerCheck.IsChecked == true;
        var filter = FilterBox.SelectedItem;

        _running = true;
        InputCard.IsEnabled = RunButton.IsEnabled = false;
        ResultCard.Visibility = Visibility.Collapsed;
        RunStatus.Text = Str.T("Str.QuickOptRunning");
        try
        {
            var ids = SelectedItems(preset, applyPower);
            if (ids.Contains(MemoryCompression.Id))
            {
                if (!AdminHelper.IsAdministrator()) throw new UnauthorizedAccessException();
                var review = new OptimizationReviewWindow(OptimizationApplyPlan.FromIds(ids, game.ExePath))
                    { Owner = Window.GetWindow(this) };
                DialogService.PrepareWindowForTest?.Invoke(review);
                if (review.ShowDialog() != true) { RunStatus.Text = ""; return; }
            }
            var receipt = await (ApplyItemsOverride?.Invoke(ids, game.ExePath)
                ?? NativeOptimizationEngine.ApplyItemsWithReceiptAsync(ids, game.ExePath));
            var rows = receipt.Results
                .Select(r => new ResultRow(
                    r.Name, r.Ok && !r.Skipped, r.Skipped,
                    r.Skipped ? Str.T("Str.ResultSkipped") : r.Ok ? Str.T("Str.ResultOk") : Str.T("Str.ResultFailed"),
                    r.Message))
                .ToList();

            // 可选 DLSS 超分覆盖：走显示页同一路径（含备份/还原契约）
            if (DlssBox.SelectedItem is ComboPreset<DlssPreset> dlss && dlss.Value != DlssPreset.FollowGame)
            {
                try
                {
                    var exe = Path.GetFileName(game.ExePath);
                    await Task.Run(() => DisplayQualityService.ApplyDlssPreset(exe, dlss.Value).RequireApplied());
                    rows.Add(new ResultRow(Str.T("Str.QuickOptDlssLabel") + "：" + dlss.Label, true, false,
                        Str.T("Str.ResultOk"), Str.T("Str.QuickOptDlssDoneFmt", dlss.Label)));
                }
                catch (Exception ex)
                {
                    rows.Add(new ResultRow(Str.T("Str.QuickOptDlssLabel") + "：" + dlss.Label, false, false,
                        Str.T("Str.ResultFailed"), PrivacyScrub.Sanitize(ex.Message)));
                }
            }

            // 可选分辨率：走分辨率页同一套试用+确认契约，切换失败会自动回滚
            if (ResolutionBox.SelectedItem is ResolutionChoice { Width: > 0 } resolution)
            {
                try
                {
                    var applied = await ApplyResolutionAsync();
                    rows.Add(new ResultRow(Str.T("Str.QuickOptResolutionLabel") + "：" + applied, true, false,
                        Str.T("Str.ResultOk"), Str.T("Str.QuickOptResolutionDoneFmt", applied)));
                }
                catch (Exception ex)
                {
                    rows.Add(new ResultRow(Str.T("Str.QuickOptResolutionLabel") + "：" + resolution.Label, false, false,
                        Str.T("Str.ResultFailed"), PrivacyScrub.Sanitize(ex.Message)));
                }
            }

            // 预设文件可能在页面打开后移走，读取失败也要保留先前各项的回执。
            if (filter is GameFilterPreset or GeneratedFilterChoice)
            {
                var filterLabel = filter is GameFilterPreset presetFile ? presetFile.Name : ((GeneratedFilterChoice)filter).Label;
                var temp = Path.Combine(Path.GetTempPath(), "FpsTune-filter-" + Guid.NewGuid().ToString("N") + ".icc");
                try
                {
                    var (filterBytes, filterVibrance) = filter switch
                    {
                        GameFilterPreset fp => (await Task.Run(() => GameFilterLibrary.ReadPreset(fp.FileName)), fp.Vibrance),
                        GeneratedFilterChoice gp => (IccProfileGenerator.Build(gp.Preset), IccProfileGenerator.VibranceFor(gp.Preset)),
                        _ => throw new InvalidOperationException()
                    };
                    await File.WriteAllBytesAsync(temp, filterBytes);
                    var note = await Task.Run(() => IccFilterService.ApplyFromFile(temp));
                    var complete = true;
                    if (filterVibrance is { } percent)
                    {
                        try
                        {
                            var state = await Task.Run(() => DigitalVibranceService.SetPercent(percent, null, startNewBaselineOnDrift: true));
                            note += " " + Str.T("Str.QuickOptVibranceDoneFmt", percent) + (state ? " " + Str.T("Str.VibranceNewBaselineSaved") : "");
                        }
                        catch (Exception ex)
                        {
                            complete = false;
                            note += " " + Str.T("Str.QuickOptVibranceFailedFmt", PrivacyScrub.Sanitize(ex.Message));
                        }
                    }
                    rows.Add(new ResultRow(Str.T("Str.QuickOptFilterLabel") + "：" + filterLabel, complete, false,
                        Str.T(complete ? "Str.ResultOk" : "Str.QuickPartial"), note));
                }
                catch (Exception ex)
                {
                    rows.Add(new ResultRow(Str.T("Str.QuickOptFilterLabel") + "：" + filterLabel, false, false,
                        Str.T("Str.ResultFailed"), PrivacyScrub.Sanitize(ex.Message)));
                }
                finally
                {
                    // 应用后过滤器的字节已被 ICC 服务接管，临时文件不再需要，别留在 %TEMP%。
                    try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }

            var ok = rows.Count(r => r.Ok);
            var failed = rows.Count(r => r.Failed);
            var skipped = rows.Count(r => r.Skipped);
            SummaryText.Text = Str.T("Str.QuickOptSummaryFmt", ok, failed, skipped);
            ResultList.ItemsSource = rows;
            ResultCard.Visibility = Visibility.Visible;
            ResultCard.BringIntoView();
            RunStatus.Text = receipt.BackupFile.Length > 0
                ? Str.T("Str.QuickOptBackupHint")
                : string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            RunStatus.Text = Str.T("Str.QuickOptNeedAdmin");
        }
        catch (Exception ex)
        {
            RunStatus.Text = PrivacyScrub.Sanitize(ex.Message);
        }
        finally
        {
            _running = false;
            InputCard.IsEnabled = true;
            if (_reloadAfterRun && IsLoaded)
            {
                _reloadAfterRun = false;
                await InitializeAsync();
            }
            else RunButton.IsEnabled = _game is not null;
        }
    }
}
