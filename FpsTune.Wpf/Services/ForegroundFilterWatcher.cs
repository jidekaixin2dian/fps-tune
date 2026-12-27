using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>独立游戏方案状态。Detail 为可直接展示的短诊断，不含完整路径。</summary>
public sealed record FilterWatcherStatus(
    bool Enabled,
    string? ActiveProcess,
    string? ActivePreset,
    string Detail = "",
    bool Suppressed = false,
    int? Vibrance = null,
    bool ScreenIncluded = false,
    string? LastError = null,
    bool Paused = false,
    bool ActiveAuto = false);

/// <summary>前台探针接口：进程身份、路径、标题及所在屏可由 fake 替代。</summary>
internal interface IPerAppForegroundProbe
{
    ForegroundAppInfo? Read();
    string? DisplayIdentity { get; }
}

/// <summary>前台跟随只负责调度和诊断；写入/读回/还原统一交给 PerAppFilterExecution。</summary>
internal sealed class ForegroundFilterWatcher : IDisposable
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private readonly IPerAppForegroundProbe _probe;
    private readonly PerAppFilterStateMachine _state = new();
    internal Action? RequestUpdate { get; set; }
    internal bool Busy => _applied || _recoverPending;
    private readonly object _pollGate = new();
    private readonly object _gate = new();
    private bool _applied;
    private FilterAppRule? _appliedRule;
    private string? _appliedDisplay;
    private int _appliedPid;
    private ForegroundAppInfo? _appliedInstance;
    private Guid _operation;
    private ForegroundAppInfo? _active;
    private string _detail = "";
    private string? _lastError;
    private DateTime _nextRetryAt;
    private int _disposed;
    private int _settingsChanged;
    private bool _paused;
    private bool _restoreFailed;
    private bool _recoverPending;
    private DateTime _fullscreenCheckedAt;
    private bool _fullscreen;

    internal static Func<ForegroundAppInfo?>? ForegroundProcessOverride { get; set; }
    internal static Func<string?, bool>? ApplyOverride { get; set; }
    internal static Func<bool>? RestoreOverride { get; set; }
    internal static Func<string?>? DisplayOverride { get; set; }
    internal static Func<int, bool>? ProcessAliveOverride { get; set; }

    /// <summary>写入/还原失败后的重试退避（测试可缩短）。</summary>
    internal static TimeSpan RetryBackoff = TimeSpan.FromSeconds(10);

    public ForegroundFilterWatcher() : this(null) { }
    internal ForegroundFilterWatcher(IPerAppForegroundProbe? probe = null)
    {
        _probe = probe ?? new Win32PerAppForegroundProbe();
    }

    public void Start()
    {
        lock (_pollGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _recoverPending = true;
            try { RecoverPending(); }
            catch (Exception ex)
            {
                _nextRetryAt = DateTime.UtcNow.Add(RetryBackoff);
                SetError(ex.Message);
            }
        }
    }

    internal void ApplySettings()
    {
        Volatile.Write(ref _settingsChanged, 1);
        if (RequestUpdate is { } request) request();
        else Poll();
    }

    /// <summary>界面上的「停止」：立刻停下并还原，开关保持开着；再次开启跟随（或点「重新启动」）恢复。</summary>
    internal void Pause()
    {
        lock (_pollGate)
        {
            Volatile.Write(ref _paused, true);
            ApplySettings();
        }
    }

    internal void Resume()
    {
        lock (_pollGate)
        {
            Volatile.Write(ref _paused, false);
            ApplySettings();
        }
    }

    internal bool Paused => Volatile.Read(ref _paused);

    /// <summary>没有规则命中时，按「全自动」模板与范围判断要不要当场套上（「没收录也自动应用」）。</summary>
    private FilterAppRule? FallbackRule(ForegroundAppInfo app, AppSettings settings)
    {
        if (!settings.FilterAutoFallbackEnabled) return null;
        if (FilterSchemeStore.AutoTemplate is not { } template
            || template.PresetFileName.Length == 0 && template.Vibrance is null && !template.IncludeScreen) return null;
        var scope = PerAppAutoScopeRules.Parse(settings.FilterAutoScope);
        var fullscreen = scope == PerAppAutoScope.Fullscreen && ForegroundFullscreen();
        if (!PerAppAutoScopeRules.Matches(scope, app.ExePath, fullscreen)) return null;
        return new FilterAppRule(app.ProcessName, template.PresetFileName, template.Vibrance, template.IncludeScreen,
            app.ExePath, "", true, FilterAppMatchKind.Path, Auto: true, Screen: template.Screen);
    }

    /// <summary>全屏判定要枚举显示拓扑，不能每 500ms 都跑；一秒内的重复询问用缓存值。</summary>
    private bool ForegroundFullscreen()
    {
        var now = DateTime.UtcNow;
        if (now - _fullscreenCheckedAt < TimeSpan.FromSeconds(1)) return _fullscreen;
        _fullscreenCheckedAt = now;
        _fullscreen = PerAppAutoScopeRules.IsForegroundFullscreen();
        return _fullscreen;
    }

    internal void Poll() => Poll(false);

    internal void Poll(bool suspend)
    {
        if (Volatile.Read(ref _disposed) != 0 || !Monitor.TryEnter(_pollGate)) return;
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (Interlocked.Exchange(ref _settingsChanged, 0) != 0)
            {
                _nextRetryAt = DateTime.MinValue;
                _state.ResetCandidate();
            }
            if (_recoverPending)
            {
                if (DateTime.UtcNow < _nextRetryAt) return;
                RecoverPending();
            }
            var settings = SettingsService.Current;
            var enabled = settings.FilterWatcherEnabled;
            var suppressed = FullscreenPresetWatcher.SuppressesForegroundRules;
            if (suspend || _paused)
            {
                _state.Reset();
                if (DateTime.UtcNow >= _nextRetryAt && Disengage(Str.T("Str.FilterWatcherReasonStopped")))
                    SetDetail(Str.T("Str.FilterWatcherStopped"));
                return;
            }
            if (!enabled || suppressed)
            {
                _state.Reset();
                if (DateTime.UtcNow >= _nextRetryAt
                    && Disengage(Str.T(suppressed ? "Str.FullscreenReasonTakeover" : "Str.FilterWatcherReasonOff")))
                    SetDetail(Str.T(suppressed ? "Str.FilterWatcherSuppressed" : "Str.FilterWatcherIdle"));
                return;
            }
            // 游戏已经退出但 GetForegroundWindow 仍可能返回失效窗口，不能把“窗口没了”当 Unknown
            // 永久保留。按已应用进程 ID 明确识别退出边沿，先还原再继续本轮。
            // 还原持续失败（显示器拔出等）时按退避重试，别每 500ms 刷一次还原和一条失败记录。
            if (_applied && _appliedPid > 0 && !IsProcessAlive(_appliedPid)
                && DateTime.UtcNow >= _nextRetryAt)
            {
                _state.Reset();
                Disengage(Str.T("Str.FilterWatcherReasonExit"));
                return;
            }
            // 还原失败的退避到期：主动重试还原。此前还原失败后只有「进程退出边沿」
            // 一条路能再进还原，切焦点路径的失败（原进程还活着）退避到期后永远不会再试。
            if (_applied && _restoreFailed && DateTime.UtcNow >= _nextRetryAt)
            {
                _state.Reset();
                Disengage(Str.T("Str.FilterWatcherReasonRetry"));
                return;
            }
            var app = ReadForeground();
            if (_applied && _appliedPid > 0 && app?.ProcessId == _appliedPid &&
                _appliedInstance is { } previous && !SameInstance(previous, app))
            {
                _state.Reset();
                if (DateTime.UtcNow >= _nextRetryAt) Disengage(Str.T("Str.FilterWatcherReasonExit"));
                return;
            }
            var matched = IccAppRuleStore.Match(app);
            // 命中但什么都没设的规则＝「跟随桌面」：不套模板、也不写屏，就当它不存在但也不让全自动兜底接管。
            var rule = matched is { HasEffect: true } ? matched : null;
            if (rule is null && app is not null && matched is null) rule = FallbackRule(app, settings);
            var display = ReadDisplay();
            lock (_gate) _active = app;
            // 路径/标题读失败保持当前状态，不把短暂 Unknown 当成退出。
            if (app is null && _applied) return;
            // 关掉「切出游戏就恢复」＝跟进程走：切到桌面、微信、网页都保持，只有游戏进程退出才还原。
            if (rule is null && _applied && !settings.FilterRestoreOnFocusLoss
                && !(_appliedPid > 0 && !IsProcessAlive(_appliedPid)))
            {
                SetDetail(Str.T("Str.FilterWatcherKeeping", _appliedRule?.ProcessName ?? ""));
                return;
            }
            var decision = _state.Update(rule, rule is null ? null : display);
            if (decision.Action == PerAppFilterAction.Restore)
                Disengage(Str.T("Str.FilterWatcherReasonLeave"));
            else if (decision.Action == PerAppFilterAction.Apply && rule is not null && display is not null)
            {
                if (DateTime.UtcNow >= _nextRetryAt)
                    Engage(display, rule, app!);
                else
                {
                    // 上一次写入失败后处于退避期。Apply 决策返回时状态机已把目标提交
                    // （_current=rule，后续 Update 直接 None）——不退回的话「已提交但未生效」
                    // 会永久卡住，退避到了也不再重试。这里清掉让它退避到期后重新去抖。
                    _state.Reset();
                    SetDetail(Str.T("Str.FilterWatcherRetryWait"));
                }
            }
            else if (rule is not null && display is null)
                SetError(Str.T("Str.DisplayDisconnected"));
            else
                SetDetail(rule is null ? Str.T("Str.FilterWatcherNoMatch") : Str.T("Str.FilterWatcherDebouncing"));
        }
        catch (Exception ex)
        {
            // 写入失败时状态机已推进；清空并退避，避免永远认为"已应用"或每秒刷日志。
            _state.Reset();
            _nextRetryAt = DateTime.UtcNow.Add(RetryBackoff);
            SetError(ex.Message);
            Record(AutoProfileActivityStore.KindFailed, Str.T("Str.FilterWatcherFailed", PrivacyScrub.Sanitize(ex.Message)));
        }
        finally { Monitor.Exit(_pollGate); }
    }

    private void RecoverPending()
    {
        if (FullscreenPendingStore.HasPending() && PerAppFilterExecution.HasPending) return;
        PerAppFilterExecution.RestoreOnStartup();
        _recoverPending = false;
        lock (_gate) _lastError = null;
    }

    private void Engage(string display, FilterAppRule rule, ForegroundAppInfo app)
    {
        lock (_gate)
        {
            if (_applied && _appliedRule == rule && _appliedDisplay == display) return;
        }
        // 换屏/换方案先恢复上次自动方案；失败保留旧凭证，不在未知原值上再写。
        if (_applied && !Disengage(Str.T("Str.FilterWatcherReasonRetarget")))
        {
            _state.Reset();
            return;
        }
        var operation = Guid.NewGuid();
        string outcome;
        if (ApplyOverride is { } hook)
        {
            if (!hook(rule.PresetFileName)) throw new InvalidOperationException(Str.T("Str.DisplayWriteUnconfirmed"));
            outcome = rule.PresetFileName;
        }
        else
        {
            using var gate = SystemMutationGate.Acquire();
            if (Volatile.Read(ref _disposed) != 0 || !SettingsService.Current.FilterWatcherEnabled
                || FullscreenPresetWatcher.SuppressesForegroundRules || FullscreenPendingStore.HasPending())
            {
                _state.Reset();
                return;
            }
            try { outcome = PerAppFilterExecution.Apply(display, rule, operation); }
            catch
            {
                _recoverPending = true;
                throw;
            }
        }
        lock (_gate)
        {
            _applied = true; _appliedRule = rule; _appliedDisplay = display; _appliedPid = app.ProcessId;
            _operation = operation; _appliedInstance = app;
            _lastError = null; _restoreFailed = false;
            _detail = Str.T("Str.FilterWatcherActive", app.ProcessName, rule.PresetFileName);
        }
        AutoProfileActivityStore.Append(new AutoProfileEvent(DateTime.Now, AutoProfileActivityStore.KindApplied,
            app.ProcessName, rule.PresetFileName,
            Str.T("Str.FilterWatcherApplied", app.ProcessName, outcome)));
        if (Volatile.Read(ref _disposed) != 0) return;
        // 「进游戏时提示」：只弹托盘气泡，不抢焦点、不打断游戏。
        if (SettingsService.Current.FilterApplyNotify)
        {
            try { TrayService.NotifyComplete(Str.T("Str.FilterApplyNotifyTitle"), Str.T("Str.FilterApplyNotifyBody", app.ProcessName, PresetLabel(rule.PresetFileName))); }
            catch { /* 气泡失败不影响已经写进屏幕的滤镜 */ }
        }
    }

    /// <summary>预设文件名 → 界面上的名字（生成式预设按枚举标题，外部 .icc 用文件名）。</summary>
    private static string PresetLabel(string presetFileName)
    {
        if (string.IsNullOrWhiteSpace(presetFileName)) return Str.T("Str.FilterRuleVibranceOnly");
        if (presetFileName.StartsWith(GameFilterLibrary.GeneratedPrefix, StringComparison.Ordinal)
            && Enum.TryParse<IccFilterPreset>(presetFileName[GameFilterLibrary.GeneratedPrefix.Length..], ignoreCase: false, out var preset))
            return ScreenColorSettings.TitleFor(preset);
        return GameFilterCatalog.All.FirstOrDefault(p => p.FileName.Equals(presetFileName, StringComparison.OrdinalIgnoreCase))?.Name
            ?? System.IO.Path.GetFileNameWithoutExtension(presetFileName);
    }

    private bool Disengage(string reason)
    {
        FilterAppRule? previous; string? identity;
        lock (_gate)
        {
            if (!_applied) return true;
            previous = _appliedRule; identity = _appliedDisplay;
        }
        try
        {
            bool restored;
            if (RestoreOverride is { } hook) restored = hook();
            else restored = PerAppFilterExecution.Restore(identity!, _operation).Length > 0;
            lock (_gate)
            {
                _applied = false; _appliedRule = null; _appliedDisplay = null; _appliedPid = 0;
                _operation = Guid.Empty; _appliedInstance = null;
                _lastError = null; _restoreFailed = false; _detail = Str.T("Str.FilterWatcherRestored", reason);
            }
            AutoProfileActivityStore.Append(new AutoProfileEvent(DateTime.Now, AutoProfileActivityStore.KindInfo,
                "", previous?.PresetFileName, Str.T("Str.FilterWatcherRestored", reason) + (restored ? "" : " · " + Str.T("Str.ColorNoBackup"))));
            return true;
        }
        catch (Exception ex)
        {
            // 还原失败就保留原接管状态，按退避重试。
            lock (_gate)
            {
                _lastError = ex.Message; _restoreFailed = true; _detail = ex.Message;
            }
            _nextRetryAt = DateTime.UtcNow.Add(RetryBackoff);
            Record(AutoProfileActivityStore.KindFailed, Str.T("Str.FilterWatcherRestoreFailed", PrivacyScrub.Sanitize(ex.Message)));
            return false;
        }
    }

    public FilterWatcherStatus Status
    {
        get
        {
            lock (_gate)
                return new(SettingsService.Current.FilterWatcherEnabled, _active?.ProcessName,
                    _applied ? _appliedRule?.PresetFileName : null, _detail,
                    FullscreenPresetWatcher.SuppressesForegroundRules, _appliedRule?.Vibrance,
                    _appliedRule?.IncludeScreen == true, _lastError, Paused, _appliedRule?.Auto == true);
        }
    }

    internal string? AppliedRuleKey { get { lock (_gate) return _appliedRule?.Key; } }

    private ForegroundAppInfo? ReadForeground()
        => ForegroundProcessOverride is { } hook ? hook() : _probe.Read();
    private string? ReadDisplay() => DisplayOverride is { } read ? read() : _probe.DisplayIdentity;
    private void SetDetail(string text) { lock (_gate) _detail = text; }
    private void SetError(string text) { lock (_gate) { _detail = text; _lastError = text; } }
    private static bool SameInstance(ForegroundAppInfo previous, ForegroundAppInfo current)
        => (previous.StartedUtcTicks is null || current.StartedUtcTicks is null || previous.StartedUtcTicks == current.StartedUtcTicks)
            && StringComparer.OrdinalIgnoreCase.Equals(previous.ProcessName, current.ProcessName)
            && (string.IsNullOrEmpty(previous.ExePath) || string.IsNullOrEmpty(current.ExePath)
                || StringComparer.OrdinalIgnoreCase.Equals(previous.ExePath, current.ExePath));

    private bool IsProcessAlive(int pid)
    {
        if (ProcessAliveOverride is { } hook) return hook(pid);
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && (_appliedInstance?.StartedUtcTicks is not { } started
                || process.StartTime.ToUniversalTime().Ticks == started);
        }
        catch (ArgumentException) { return false; }
        catch { return true; } // 受保护进程读不到退出状态时保持现状，不误还原。
    }

    private static void Record(string kind, string text)
        => AutoProfileActivityStore.Append(new AutoProfileEvent(DateTime.Now, kind, "", null, text));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_pollGate)
        {
            _state.Reset();
            Disengage(Str.T("Str.FilterWatcherReasonExit"));
            if (_recoverPending)
            {
                try { RecoverPending(); }
                catch (Exception ex) { SetError(ex.Message); }
            }
        }
    }
}

internal sealed class Win32PerAppForegroundProbe : IPerAppForegroundProbe
{
    private nint _window;
    private uint _pid;

    public ForegroundAppInfo? Read()
    {
        try
        {
            var window = GetForegroundWindow();
            if (window == nint.Zero) return null;
            _ = GetWindowThreadProcessId(window, out var rawPid);
            var pid = (int)rawPid;
            if (pid <= 0 || pid == Environment.ProcessId) return null;
            _window = window;
            _pid = rawPid;
            var title = new StringBuilder(512);
            _ = GetWindowText(window, title, title.Capacity);

            if (ProcessIdentity.ReadInstance(pid) is { } instance)
                return new(Path.GetFileName(instance.Path), instance.Path, title.ToString(), pid)
                    { StartedUtcTicks = instance.Started };

            using var process = Process.GetProcessById(pid);
            var path = "";
            try { path = process.MainModule?.FileName ?? ""; }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            return new(process.ProcessName + ".exe", path, title.ToString(), pid);
        }
        catch { return null; }
    }

    internal static string? ReadImagePath(int pid) => ProcessIdentity.ReadInstance(pid)?.Path;

    public string? DisplayIdentity
    {
        get
        {
            try
            {
                // A focus switch between the rule probe and the display probe must not
                // redirect the old application's filter to the new foreground monitor.
                var window = GetForegroundWindow();
                if (window == nint.Zero || window != _window ||
                    GetWindowThreadProcessId(window, out var pid) == 0 || pid != _pid) return null;
                var monitor = MonitorFromWindow(window, 0);
                var info = new MonitorInfoEx { cbSize = Marshal.SizeOf<MonitorInfoEx>() };
                if (monitor == nint.Zero || !GetMonitorInfo(monitor, ref info)) return null;
                var selected = DisplayTopology.GetDisplays().SingleOrDefault(d => d.Independent
                    && d.GdiDeviceName.Equals(info.szDevice, StringComparison.OrdinalIgnoreCase));
                if (window != GetForegroundWindow()) return null;
                return selected is null ? null : DisplayTopology.Identity(selected);
            }
            catch { return null; }
        }
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint handle, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfoEx info);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int cbSize; public int left, top, right, bottom, workLeft, workTop, workRight, workBottom, flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }
}
