using System.Diagnostics;
using System.Windows.Threading;

namespace FpsTune.Wpf.Services;

/// <summary>一次采样只探测每个完整路径一次。无法确认的样本不合成为退出或启动。</summary>
internal sealed class SessionFrame
{
    private readonly Dictionary<string, GameProcessObservation> _observations = new(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlyList<StateStore.GameProfile> Games { get; }
    internal bool Paused { get; }
    internal bool NoRunningGames => Games.All(g => Observe(g.ExePath) is { Reliable: true, Run: null });

    internal SessionFrame(AppSettings settings, bool paused, Func<IReadOnlyList<StateStore.GameProfile>>? library = null,
        Func<string, GameProcessObservation>? probe = null)
    {
        Paused = paused;
        Games = [];
        if (paused) return;
        if (settings.GameTimerBoostEnabled || GameSessionAutomationService.Enabled(settings))
        {
            // 游戏库不可用时释放临时调度，独立绑定和受管录制仍可核对原路径。
            try { Games = (library ?? GameLibraryService.Read)(); }
            catch (Exception ex) { FailureLog.Record("session.library", ex); }
        }
        var paths = Games.Select(g => g.ExePath);
        if (settings.AutoRecordEnabled) paths = paths.Concat(AutoPerformanceSessionService.NormalizePaths(settings.AutoRecordGames));
        if (settings.AutoProfileEnabled)
            paths = paths.Concat(settings.AutoProfileBindings.Where(b => b is not null).Select(b => b.ExePath).Where(p => !string.IsNullOrWhiteSpace(p)));
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { _observations[path] = (probe ?? AutoPerformanceSessionService.ObserveProcess)(path); }
            catch { _observations[path] = new(null, false); }
        }
    }

    internal GameProcessObservation Observe(string path)
        => _observations.GetValueOrDefault(path) ?? new(null, false);

    internal GameProcessObservation? ForDisplay(string? path)
        => path is null ? null : _observations.GetValueOrDefault(path);
}

internal sealed record GuardStatus(bool Paused = false, bool Pending = false, bool ScreenActive = false,
    bool Refresh = false, int Background = 0, int Eco = 0, bool Limited = false, string? RecordingPath = null);

/// <summary>
/// 应用中唯一的游戏轮询时钟。UI 线程负责编排与录制归属，系统操作在串行工作区内完成。
/// 设置变更只要求下一轮重采，不允许各服务从设置页并发写系统。
/// </summary>
internal sealed class GameSessionOrchestrator : IDisposable
{
    private readonly DispatcherTimer _clock = new(DispatcherPriority.Background);
    private readonly object _worker = new();
    private readonly AutoProfileService _profiles = new();
    private readonly Func<AppSettings, bool, SessionFrame> _snapshot;
    internal GameTimerResolutionService Timer { get; } = new();
    internal GameSessionAutomationService Automation { get; } = new();
    internal ForegroundFilterWatcher Foreground { get; } = new();
    internal FullscreenPresetWatcher Fullscreen { get; } = new();
    internal AutoPerformanceSessionService Recording { get; }
    internal event Action? Changed;
    internal GuardStatus Status { get; private set; } = new();
    internal SessionFrame? LastFrame { get; private set; }
    private bool _started, _running, _requested, _paused, _recovered;
    private volatile bool _disposed;
    private long _lastScan;
    private int _revision;

    internal GameSessionOrchestrator(PerformanceSessionService session, Func<AppSettings, bool, SessionFrame>? snapshot = null)
    {
        _snapshot = snapshot ?? ((settings, paused) => new SessionFrame(settings, paused));
        Recording = new(session);
        Timer.RequestUpdate = Automation.RequestUpdate = Recording.RequestUpdate =
            Foreground.RequestUpdate = Fullscreen.RequestUpdate = RequestUpdate;
        _clock.Tick += ClockTick;
    }

    internal void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        _profiles.Start();
        Automation.Start();
        RequestUpdate();
    }

    private void ClockTick(object? sender, EventArgs args) => _ = CycleAsync();

    internal void RequestUpdate()
    {
        if (_disposed || !_started) return;
        if (!_clock.Dispatcher.CheckAccess())
        {
            _ = _clock.Dispatcher.InvokeAsync(RequestUpdate);
            return;
        }
        Interlocked.Increment(ref _revision);
        _requested = true;
        if (!_running) _ = CycleAsync();
    }

    internal void TogglePause()
    {
        _paused = !_paused;
        RequestUpdate();
    }

    internal async Task CycleAsync()
    {
        if (_disposed || _running) return;
        _running = true;
        var generation = Volatile.Read(ref _revision);
        var paused = _paused;
        var incomplete = false;
        var scan = _requested || _lastScan == 0 || _clock.Interval.TotalSeconds >= 3 || Stopwatch.GetElapsedTime(_lastScan) >= TimeSpan.FromSeconds(3);
        _requested = false;
        bool Invalid() => _disposed || generation != Volatile.Read(ref _revision);
        try
        {
            var settings = SettingsService.Current;
            SessionFrame? frame = null;
            if (scan)
            {
                _lastScan = Stopwatch.GetTimestamp();
                frame = await Task.Run(() =>
                {
                    lock (_worker)
                    {
                        if (!_disposed && !_recovered)
                        {
                            // 在探测游戏库之前消化上次遗留凭证，即使用户已关掉所有开关。
                            Automation.Background.Restore(Str.T("Str.GuardRestart"));
                            FullscreenPresetWatcher.RestoreOnStartup(skipLiveOwner: true);
                            Foreground.Start();
                            _recovered = true;
                        }
                    }
                    return _snapshot(settings, paused);
                });
                if (Invalid()) return;
                await Recording.RetireAsync(frame);
                if (Invalid()) return;
            }

            await Task.Run(() =>
            {
                lock (_worker)
                {
                    if (Invalid()) return;
                    var releasing = paused || frame?.NoRunningGames == true;
                    if (releasing) incomplete |= !TryStep("session.screen", () => PollScreen(paused));
                    if (frame is not null)
                    {
                        incomplete |= !TryStep("session.profiles", () => _profiles.ProcessAsync(frame).GetAwaiter().GetResult());
                        if (Invalid()) return;
                        if (!releasing) incomplete |= !TryStep("session.timer", () => Timer.Poll(frame));
                        incomplete |= !TryStep("session.automation", () => Automation.Poll(frame));
                        if (releasing) incomplete |= !TryStep("session.timer", () => Timer.Poll(frame));
                    }
                    if (!releasing && !Invalid()) incomplete |= !TryStep("session.screen", () => PollScreen(false));
                }
            });
            if (Invalid()) return;
            if (frame is not null)
            {
                LastFrame = frame;
                if (!paused)
                {
                    if (_profiles.SwitchedPath is { } path) GameContextService.SwitchTo(path, detectIfMissing: true);
                    await Recording.PollAsync(frame);
                    if (Invalid()) return;
                }
            }

            var bg = Automation.Background;
            var pending = incomplete || bg.Pending || Automation.RefreshRestorePending || !Fullscreen.Applied && FullscreenPendingStore.HasPending()
                || Foreground.Status.LastError is not null && Foreground.Busy
                || paused && (Automation.RefreshEngaged || Fullscreen.Applied || Foreground.Busy || bg.Count > 0);
            var previous = Status;
            Status = new(paused, pending, Fullscreen.Applied || Foreground.AppliedRuleKey is not null,
                Automation.RefreshEngaged, bg.Count, bg.EcoCount, bg.Unavailable, Recording.RecordingPath);
            if (scan || previous != Status) SessionNotifications.Publish(Changed, "guard-observer");
        }
        catch (Exception ex)
        {
            Status = Status with { Pending = true, Paused = paused };
            FailureLog.Record("session.orchestrate", ex);
            SessionNotifications.Publish(Changed, "guard-observer");
        }
        finally
        {
            _running = false;
            if (!_disposed)
            {
                var settings = SettingsService.Current;
                _clock.Interval = !paused && (settings.FullscreenPresetEnabled || settings.FilterWatcherEnabled)
                    ? FullscreenPresetWatcher.PollInterval : TimeSpan.FromSeconds(3);
                if (_started && (Status.Pending || Automation.NeedsRecovery || !paused &&
                    (settings.AutoProfileEnabled || settings.AutoRecordEnabled || settings.GameTimerBoostEnabled
                    || settings.FilterWatcherEnabled || settings.FullscreenPresetEnabled || GameSessionAutomationService.Enabled(settings))))
                    _clock.Start();
                else _clock.Stop();
                if (_requested) _ = _clock.Dispatcher.InvokeAsync(ClockTickFromSettings);
            }
        }
    }

    private void ClockTickFromSettings()
    {
        if (_requested) _ = CycleAsync();
    }

    // 接管时先清原通道；还原失败或凭证仍在时不采集第二份桌面基线。
    internal void PollScreen(bool suspend)
    {
        if (!Fullscreen.Applied && FullscreenPendingStore.HasPending())
        {
            Fullscreen.Poll(suspend: true);
            if (FullscreenPendingStore.HasPending()) return;
        }
        if (suspend || !SettingsService.Current.FullscreenPresetEnabled)
        {
            Fullscreen.Poll(suspend);
            Foreground.Poll(suspend || Fullscreen.Applied || FullscreenPendingStore.HasPending());
        }
        else
        {
            Foreground.Poll();
            if (!Foreground.Busy && !PerAppFilterExecution.HasPending) Fullscreen.Poll();
        }
    }

    // A missing display or damaged receipt must not prevent the independent scheduler
    // and timer from being released. A failed step remains visible and retryable.
    private static bool TryStep(string stage, Action action)
    {
        try { action(); return true; }
        catch (Exception ex) { FailureLog.Record(stage, ex); return false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clock.Stop();
        _clock.Tick -= ClockTick;
        TryStep("session.recording", Recording.Dispose);
        lock (_worker)
        {
            TryStep("session.profiles", _profiles.Dispose);
            TryStep("session.fullscreen", Fullscreen.Dispose);
            TryStep("session.foreground", Foreground.Dispose);
            TryStep("session.automation", Automation.Dispose);
            TryStep("session.timer", Timer.Dispose);
        }
    }
}
