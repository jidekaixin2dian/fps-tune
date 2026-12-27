using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 游戏会话自动化（均为 opt-in，默认关闭）：
/// ① 游戏启动边沿自动执行该游戏已保存的开局准备方案；
/// ② 游戏启动时把显示器切到当前分辨率下的最高刷新率，全部游戏退出后还原。
/// ③ 后台应用仅限用户选中的路径，凭证追踪到每个进程实例。事件写入活动中心。
/// </summary>
internal sealed partial class GameSessionAutomationService : IDisposable
{
    /// <summary>刷新率还原部分失败后的重试退避（测试可缩短）。</summary>
    internal static TimeSpan RefreshRetryBackoff = TimeSpan.FromSeconds(10);

    internal Action? RequestUpdate { get; set; }
    internal BackgroundSchedulingGuard Background { get; } = new();
    internal bool RefreshEngaged => _refreshEngaged;
    internal bool RefreshRestorePending => _refreshEngaged && _nextRefreshRetryAt != DateTime.MinValue;
    internal bool NeedsRecovery => Background.Pending || Background.Count > 0 || _refreshEngaged;
    internal bool IsPollingScheduled => _started && _disposed == 0 && (NeedsRecovery || Enabled(SettingsService.Current));

    internal static bool Enabled(AppSettings settings) => settings.AutoPreparationEnabled || settings.AutoRefreshBoostEnabled
        || settings.AutoAffinityIsolateEnabled || settings.AutoEcoQosEnabled;

    private readonly object _gate = new();
    private readonly Dictionary<string, GameProcessRun?> _observed = new(StringComparer.OrdinalIgnoreCase);
    private bool _refreshChecked;
    private string _signature = "";
    private bool _refreshEngaged;
    private bool _started;
    private DateTime _nextRefreshRetryAt;
    private int _polling;
    private int _disposed;

    // 测试注入；null 时走真实游戏库 / 进程探测 / 显示 API / 准备执行。
    internal Func<IReadOnlyList<StateStore.GameProfile>>? GamesProvider { get; set; }
    internal Func<string, GameProcessObservation>? Probe { get; set; }
    internal IDisplayModeApi? ModeApi { get; set; }
    internal Func<IReadOnlyList<IccDisplayInfo>>? DisplaysProvider { get; set; }
    internal Func<StateStore.GameProfile, GamePreparationOptions>? PreparationResolver { get; set; }
    internal Func<GamePreparationOptions, string, bool, Task<IReadOnlyList<PreparationStep>>>? PreparationRunner { get; set; }
    internal Func<ushort[]>? EfficiencyClassesProvider { get; set; }
    internal Func<string, IReadOnlyList<int>>? PidsByPathOverride { get; set; }
    internal Func<int, DateTime?>? ProcessStartedAtOverride { get => Background.TestStart; set => Background.TestStart = value; }

    public void Start() => _started = _disposed == 0;

    internal void ApplySettings()
    {
        if (RequestUpdate is { } request) request();
        else Poll();
    }

    internal void Poll(SessionFrame? frame = null)
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _polling, 1) != 0) return;
        try
        {
            var settings = SettingsService.Current;
            var paused = frame?.Paused == true;
            var prepEnabled = !paused && settings.AutoPreparationEnabled;
            var refreshEnabled = !paused && settings.AutoRefreshBoostEnabled;
            var affinityEnabled = !paused && settings.AutoAffinityIsolateEnabled;
            var ecoEnabled = !paused && settings.AutoEcoQosEnabled;
            var toggle = Str.T(paused ? "Str.GuardPaused" : "Str.AutoSessionRefreshReasonToggle");
            if (!_refreshChecked || RefreshRestorePending && DateTime.UtcNow >= _nextRefreshRetryAt)
            {
                _refreshChecked = true;
                DisengageRefresh(Str.T("Str.GuardRestart"));
            }
            if (!prepEnabled && !refreshEnabled && !affinityEnabled && !ecoEnabled)
            {
                _observed.Clear();
                _signature = "";
                if (Background.Pending || Background.Count != 0) Background.Restore(toggle);
                if (_refreshEngaged && (paused || DateTime.UtcNow >= _nextRefreshRetryAt)) DisengageRefresh(toggle);
                return;
            }
            var games = frame?.Games ?? GamesProvider?.Invoke() ?? GameLibraryService.Read();
            var signature = $"{prepEnabled}|{refreshEnabled}";
            if (_signature != signature) _observed.Clear();
            _signature = signature;
            var gamePaths = games.Select(g => g.ExePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var removed in _observed.Keys.Where(p => !gamePaths.Contains(p)).ToArray()) _observed.Remove(removed);
            var running = false;
            var uncertain = false;
            foreach (var game in games)
            {
                var path = game.ExePath;
                var observation = frame?.Observe(path) ?? (Probe ?? AutoPerformanceSessionService.ObserveProcess)(path);
                if (!observation.Reliable) { uncertain = true; continue; }
                var known = _observed.TryGetValue(path, out var previous);
                _observed[path] = observation.Run;
                if (observation.Run is null) continue;
                running = true;
                // 首次观察只建基线。相邻两轮即使未看到退出，实例变更也算一次启动。
                if (!known || previous == observation.Run) continue;
                if (prepEnabled) RunPreparationAsync(game).GetAwaiter().GetResult();
                if (refreshEnabled) EngageRefresh();
            }

            var exit = Str.T("Str.AutoSessionRefreshReasonAllGames");
            var selected = AutoPerformanceSessionService.NormalizePaths(settings.MemoryBackgroundApps)
                .Where(p => !gamePaths.Contains(p) && WindowsBackgroundMemoryApi.EligibleImage(p)
                    && !settings.AutoRecordGames.Contains(p, StringComparer.OrdinalIgnoreCase)
                    && !settings.AutoProfileBindings.Any(b => b is not null && string.Equals(b.ExePath, p, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if ((running || uncertain && (Background.Pending || Background.Count > 0))
                && (affinityEnabled || ecoEnabled) && selected.Length != 0)
            {
                var mask = affinityEnabled ? CpuTopology.SplitMasks(EfficiencyClassesProvider?.Invoke()
                    ?? CpuTopology.EfficiencyClasses()).BackgroundMask : 0;
                // 游戏状态未知时仍处理撤销和未决恢复，但不接管新进程。
                Background.Update(selected, running ? PidsByPath : _ => [], mask, affinityEnabled, ecoEnabled, toggle);
            }
            else if (Background.Pending || Background.Count > 0)
                Background.Restore(running ? toggle : exit);

            if (_refreshEngaged && (!refreshEnabled || !running && !uncertain) && DateTime.UtcNow >= _nextRefreshRetryAt)
                DisengageRefresh(refreshEnabled ? exit : toggle);
        }
        catch (Exception ex)
        {
            Audit(Str.T("Str.AutoSessionAuditFailed", PrivacyScrub.Sanitize(ex.Message)));
        }
        finally { Volatile.Write(ref _polling, 0); }
    }

    private async Task RunPreparationAsync(StateStore.GameProfile game)
    {
        try
        {
            var options = PreparationResolver?.Invoke(game) ?? PreparationPlanStore.Resolve(game.ExePath).Options;
            if (!options.Configured || !PreparationPlanStore.Valid(options))
            {
                Audit(Str.T("Str.AutoSessionPrepSkipped", game.Name, Str.T("Str.AutoSessionPrepNoPlan")));
                return;
            }
            // 自动屏幕通道独占写权；不能让开局方案把临时状态覆盖为自己的基线。
            var settings = SettingsService.Current;
            if ((options.ApplyIcc || options.ApplyVibrance) && (settings.FilterWatcherEnabled
                || settings.FullscreenPresetEnabled || FullscreenPendingStore.HasPending() || PerAppFilterExecution.HasPending))
            {
                Audit(Str.T("Str.AutoSessionPrepSkipped", game.Name, Str.T("Str.GuardScreenOwned")));
                options = options with { ApplyIcc = false, ApplyVibrance = false };
                if (!options.HasActions) return;
            }
            var service = new GamePreparationService();
            if (!AdminHelper.IsAdministrator() && service.NeedsAdministrator(options, game.ExePath, gameAlreadyStarted: true))
            {
                Audit(Str.T("Str.AutoSessionPrepSkipped", game.Name, Str.T("Str.AutoSessionPrepNoAdmin")));
                return;
            }
            var results = await (PreparationRunner?.Invoke(options, game.ExePath, true)
                ?? service.RunAsync(options, gamePath: game.ExePath, gameAlreadyStarted: true)).ConfigureAwait(false);
            var skipped = results.Where(r => r.Skipped).ToArray();
            var skippedDetails = string.Join("\n", skipped.Select(r => Str.T("Str.PrepareStepResult", r.Name, r.Status, r.Detail)));
            if (skipped.Length > 0 && skipped.Length == results.Count)
            {
                Audit(Str.T("Str.AutoSessionPrepSkipped", game.Name, skippedDetails));
                return;
            }
            var ok = results.All(r => r.Succeeded || r.Skipped);
            var summary = Str.T(ok ? "Str.AutoSessionPrepDone" : "Str.AutoSessionPrepPartial",
                game.Name, results.Count(r => r.Succeeded), results.Count);
            Audit(skipped.Length == 0 ? summary : summary + "\n" + skippedDetails);
        }
        catch (Exception ex)
        {
            Audit(Str.T("Str.AutoSessionPrepFailed", game.Name, PrivacyScrub.Sanitize(ex.Message)));
        }
    }

    private IReadOnlyList<int> PidsByPath(string path)
    {
        if (PidsByPathOverride is not null) return PidsByPathOverride(path);
        var result = new List<int>();
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.Length == 0) return result;
        System.Diagnostics.Process[]? processes = null;
        try
        {
            processes = System.Diagnostics.Process.GetProcessesByName(name);
            foreach (var process in processes)
            {
                try
                {
                    if (process.Id == Environment.ProcessId) continue;
                    var image = ProcessIdentity.TryGetImagePath(process);
                    if (image is not null && image.Equals(path, StringComparison.OrdinalIgnoreCase))
                        result.Add(process.Id);
                }
                catch { /* 探测单个进程失败跳过 */ }
            }
        }
        catch { /* 枚举失败返回空 */ }
        finally
        {
            if (processes is not null)
                foreach (var process in processes)
                    process.Dispose();
        }
        return result;
    }

    internal static DisplayMode? PickTarget(DisplayMode current, IReadOnlyList<DisplayMode> modes)
        => modes.Where(m => m.Hz > current.Hz && m == current with { Hz = m.Hz })
            .OrderByDescending(m => m.Hz).FirstOrDefault();

    private static IReadOnlyList<IccDisplayInfo> IndependentDisplays()
        => DisplayTopology.GetDisplays().Where(d => d.Independent).ToArray();

    private static void Audit(string detail)
        => AutoProfileActivityStore.Append(new AutoProfileEvent(DateTime.Now, AutoProfileActivityStore.KindInfo, "", null, detail));

    public void Dispose()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Volatile.Write(ref _disposed, 1);
        }
        var reason = Str.T("Str.AutoSessionRefreshReasonExit");
        if (Background.Pending || Background.Count != 0) Background.Restore(reason);
        if (_refreshEngaged) DisengageRefresh(reason);
    }
}
