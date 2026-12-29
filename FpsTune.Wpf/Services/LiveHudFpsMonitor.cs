using System.Diagnostics;
using System.IO;

namespace FpsTune.Wpf.Services;

/// <summary>Source of live FPS shown in the performance HUD.</summary>
public enum LiveFpsSource
{
    None,
    /// <summary>True per-process PresentMon ETW frame stream owned by an active Performance Session.</summary>
    SessionRender,
    /// <summary>True per-process PresentMon ETW frame stream for standalone HUD (Admin / Performance Log Users).</summary>
    LiveRender,
    /// <summary>Read-only DXGI Desktop Duplication output-present FPS (non-admin / ETW fallback).</summary>
    DesktopPresent,
}

/// <summary>Abstraction for standalone HUD live FPS monitoring when no Performance Session is running.</summary>
internal interface ILiveHudFpsMonitor : IDisposable
{
    LiveFpsSource Source { get; }
    string? TargetName { get; }
    string? UnavailableReasonKey { get; }
    event Action<double>? FrameObserved;
    event Action? SourceReset;
    event Action? StateChanged;
    void Start();
    void Stop();
    Task Drained => Task.CompletedTask;
    LiveFpsSnapshot? ReadLive();
    LiveFpsObservation ReadObservation(bool includeFrames)
        => new(Source, TargetName, ReadLive(), UnavailableReasonKey);
}

/// <summary>
/// Standalone live HUD FPS monitor (runs ONLY when HUD is visible and no Performance Session is running).
/// Strategy:
/// 1. When elevated (or PresentMon ETW succeeds) and a real foreground game/3D process is active,
///    streams PresentMon ETW with lightweight flags for true per-process game render FPS + 1% Low + timeline.
/// 2. When non-admin, no target game is running, or ETW produces no valid frames within timeout,
///    automatically falls back to read-only DXGI Desktop Duplication (<see cref="DxgiScreenFpsMonitor"/>)
///    for honest average screen-output FPS (without synthesizing fake 1% Low or stutter spikes).
/// </summary>
internal sealed class LiveHudFpsMonitor : ILiveHudFpsMonitor
{
    internal static string LiveSessionName => $"FpsTune-LiveHud-{Environment.ProcessId}";
    private const long EtwNoFrameTimeoutMs = 4_000;
    private const long EtwPidCooldownMs = 20_000;

    private static readonly HashSet<string> ExcludedShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "FpsTune", "explorer", "SearchHost", "SearchApp", "ShellExperienceHost",
        "StartMenuExperienceHost", "LockApp", "dwm", "ApplicationFrameHost",
        "Taskmgr", "TextInputHost", "SystemSettings", "ScreenClippingHost",
        "SnippingTool", "ShellHost", "Widgets", "WidgetService", "PickerHost",
        "ShellInputApplication", "csrss", "winlogon", "Idle", "System"
    };

    internal sealed record Target(int Pid, long Started, string DisplayName, string ProcessName);
    internal sealed record RenderCallbacks(Action<double> Frame, Action PermissionDenied, Action EventsLost, Action InvalidStream);
    internal sealed record DesktopCallbacks(Action<double, uint> Present, Action<bool> Availability, Action MonitorChanged);
    internal interface IRenderCapture : IDisposable
    {
        bool HasExited { get; }
        void Abort();
    }
    internal sealed record Sources(Func<Target?> FindTarget,
        Func<Target, RenderCallbacks, CancellationToken, IRenderCapture?> StartRender,
        Func<DesktopCallbacks, IDisposable> StartDesktop,
        Func<long> Ticks, Func<CancellationToken, Task> Delay);

    // One stream owns one window. Old callbacks only ever have references to retired windows.
    private sealed class Feed
    {
        public readonly Target? Target;
        public readonly LiveFrameWindow? Render;
        public readonly DesktopRateWindow? Desktop;
        public int Frames;
        public volatile bool Denied, EventsLost, Invalid;
        public volatile LiveFpsSource Source;
        public volatile string? Reason;

        public Feed(Target? target)
        {
            Target = target;
            if (target is null)
            {
                Desktop = new();
                Desktop.SetEnabled(true);
            }
            else
            {
                Render = new();
                Render.SetEnabled(true);
            }
        }
    }

    private readonly object _gate = new();
    private readonly Sources _sources;
    private CancellationTokenSource? _lifetime;
    private Task _loop = Task.CompletedTask;
    private volatile Feed? _current;
    private IRenderCapture? _activeRender;
    private readonly TimeSpan _shutdownTimeout;
    private bool _disposed;

    internal LiveHudFpsMonitor() : this(new(ResolveLiveRenderTarget, StartRender, StartDesktop,
        () => Environment.TickCount64, ct => Task.Delay(1500, ct))) { }

    internal LiveHudFpsMonitor(Sources sources, TimeSpan? shutdownTimeout = null)
    {
        _sources = sources;
        _shutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(2);
    }

    public Task Drained { get { lock (_gate) return _loop; } }
    public LiveFpsSource Source => _current?.Source ?? LiveFpsSource.None;
    public string? TargetName => _current?.Target?.DisplayName;
    public string? UnavailableReasonKey => _current?.Reason;
    public event Action<double>? FrameObserved;
    public event Action? SourceReset;
    public event Action? StateChanged;

    internal static bool IsEligibleLiveTarget(string? processName, int pid)
    {
        if (pid <= 4 || pid == Environment.ProcessId || string.IsNullOrWhiteSpace(processName))
            return false;
        var clean = Path.GetFileNameWithoutExtension(processName.Trim());
        return clean.Length > 0 && !ExcludedShellProcesses.Contains(clean);
    }

    /// <summary>
    /// Pure helper for deterministic timeout tests: determines whether an active ETW stream has stalled
    /// without receiving valid frames (either no frames at all since start, or events lost with 0 frames).
    /// </summary>
    internal static bool IsEtwStalledWithoutFrames(int framesSeen, long startedTickMs, long nowTickMs, bool eventsLost)
    {
        if (framesSeen > 0) return false;
        var elapsed = nowTickMs - startedTickMs;
        return elapsed >= EtwNoFrameTimeoutMs || (eventsLost && elapsed >= 2000);
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _lifetime is not null) return;
            var previous = _loop;
            var lifetime = _lifetime = new CancellationTokenSource();
            // ETW has a process-wide session name. Wait off the UI thread for the previous
            // owner to finish cleanup before allowing a new owner to launch PresentMon.
            _loop = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    await RunCoordinatorAsync(lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception ex) { ErrorLog.Write("hud-monitor", ex); }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_lifetime, lifetime)) _lifetime = null;
                    }
                    lifetime.Dispose();
                }
            });
        }
    }

    public void Stop()
    {
        CancellationTokenSource? lifetime;
        bool reset;
        lock (_gate)
        {
            lifetime = _lifetime;
            _lifetime = null;
            reset = _current is not null;
            _current = null;
        }
        try { lifetime?.Cancel(); }
        catch (ObjectDisposedException) { /* The worker already finished. */ }
        if (reset) NotifyReset();
    }

    public LiveFpsSnapshot? ReadLive() => ReadObservation(false).Rate;

    public LiveFpsObservation ReadObservation(bool includeFrames)
    {
        Feed? feed;
        LiveFpsSource source;
        lock (_gate)
        {
            feed = _current;
            if (feed is null) return default;
            source = feed.Source;
            if (source == LiveFpsSource.None) return new(source, null, null, feed.Reason);
        }
        // Sorting a frame window must not block stop or source changes.
        var result = feed.Target is { } target
            ? LiveFpsObservation.Render(source, target.DisplayName, target.ProcessName, feed.Render!, includeFrames)
            : new LiveFpsObservation(source, null, feed.Desktop!.Read());
        return ReferenceEquals(_current, feed) && source == feed.Source ? result : default;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
        // Ordinary visibility changes only request cancellation. App.OnExit is the last
        // chance to end our ETW session, including an earlier Stop still draining.
        try
        {
            if (!Drained.Wait(_shutdownTimeout))
            {
                Volatile.Read(ref _activeRender)?.Abort();
                ErrorLog.Write("hud-shutdown", new TimeoutException("HUD coordinator did not drain before exit."));
            }
        }
        catch (Exception ex) { ErrorLog.Write("hud-shutdown", ex); }
    }

    private static void Notify(Action? observers) => SessionNotifications.Publish(observers, "hud-observer");

    private void NotifyReset()
    {
        Notify(SourceReset);
        Notify(StateChanged);
    }

    private bool Publish(Feed? feed, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_lifetime is null || ct.IsCancellationRequested || _lifetime.Token != ct) return false;
            if (ReferenceEquals(feed, _current)) return true;
            _current = feed;
        }
        NotifyReset();
        return !ct.IsCancellationRequested;
    }

    private void SetState(Feed feed, LiveFpsSource source, string? reason)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, feed) || feed.Source == source && feed.Reason == reason) return;
            feed.Render?.Clear();
            feed.Desktop?.Clear();
            feed.Reason = reason;
            feed.Source = source;
        }
        NotifyReset();
    }

    private RenderCallbacks RenderInput(Feed feed) => new(ms =>
    {
        if (!ReferenceEquals(_current, feed) || feed.Invalid || feed.Denied) return;
        Interlocked.Increment(ref feed.Frames);
        feed.Render!.Add(ms);
        foreach (var observer in Delegate.EnumerateInvocationList(FrameObserved))
        {
            if (!ReferenceEquals(_current, feed)) break;
            try { observer(ms); }
            catch { /* Keep draining the pipe if a preview was closed. */ }
        }
    }, () =>
    {
        feed.Denied = true;
        SetState(feed, LiveFpsSource.None, "Str.FpsReasonNoPermission");
    }, () => feed.EventsLost = true, () =>
    {
        feed.Invalid = true;
        SetState(feed, LiveFpsSource.None, "Str.FpsReasonParseFailed");
    });

    private DesktopCallbacks DesktopInput(Feed feed) => new((elapsed, frames) =>
    {
        if (ReferenceEquals(_current, feed) && feed.Source == LiveFpsSource.DesktopPresent)
            feed.Desktop!.Add(elapsed, frames);
    }, healthy => SetState(feed, healthy ? LiveFpsSource.DesktopPresent : LiveFpsSource.None,
        healthy ? null : "Str.HudDesktopUnavailable"), () =>
    {
        if (!ReferenceEquals(_current, feed)) return;
        feed.Desktop!.Clear();
        Notify(SourceReset);
    });

    private async Task RunCoordinatorAsync(CancellationToken ct)
    {
        // The loop alone owns the native resources. Stop only detaches publication and cancels.
        var blockedUntil = 0L;
        var cooldown = new Dictionary<GameProcessRun, long>();
        Feed? feed = null;
        IDisposable? reader = null;
        long started = 0;

        void Retire()
        {
            var old = reader;
            reader = null;
            feed = null;
            Publish(null, ct);
            try { old?.Dispose(); }
            finally
            {
                if (old is IRenderCapture render) Interlocked.CompareExchange(ref _activeRender, null, render);
            }
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var now = _sources.Ticks();
                if (cooldown.Count > 32)
                    foreach (var key in cooldown.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
                        cooldown.Remove(key);

                Target? desired = null;
                if (now >= blockedUntil)
                {
                    try { desired = _sources.FindTarget(); }
                    catch (Exception ex)
                    {
                        ErrorLog.Write("hud-foreground", ex);
                        blockedUntil = now + 15_000;
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (feed?.Target is { } active && reader is IRenderCapture render)
                {
                    var frames = Volatile.Read(ref feed.Frames);
                    var exited = render.HasExited;
                    if (feed.Denied)
                    {
                        blockedUntil = now + 30_000;
                        desired = null;
                    }
                    else if (feed.Invalid || exited && frames == 0
                        || IsEtwStalledWithoutFrames(frames, started, now, feed.EventsLost))
                        cooldown[new(active.Pid, active.Started)] = now + EtwPidCooldownMs;

                    if (exited || desired != active || cooldown.GetValueOrDefault(new(active.Pid, active.Started)) > now)
                        Retire();
                }

                if (desired is not null && cooldown.GetValueOrDefault(new(desired.Pid, desired.Started)) > now)
                    desired = null;

                if (desired is not null && feed?.Target is null)
                {
                    if (reader is not null) Retire();
                    feed = new(desired);
                    if (!Publish(feed, ct)) break;
                    var startedReader = _sources.StartRender(desired, RenderInput(feed), ct);
                    reader = startedReader;
                    Volatile.Write(ref _activeRender, startedReader);
                    ct.ThrowIfCancellationRequested();
                    started = _sources.Ticks();
                    if (reader is null)
                    {
                        blockedUntil = started + 15_000;
                        Retire();
                    }
                    else
                    {
                        bool ready;
                        lock (_gate)
                        {
                            ready = ReferenceEquals(_current, feed) && !feed.Invalid && !feed.Denied;
                            if (ready) feed.Source = LiveFpsSource.LiveRender;
                        }
                        if (ready) Notify(StateChanged);
                    }
                }
                if (reader is null)
                {
                    feed = new(null);
                    if (!Publish(feed, ct)) break;
                    reader = _sources.StartDesktop(DesktopInput(feed));
                }
                await _sources.Delay(ct).ConfigureAwait(false);
            }
        }
        finally { Retire(); }
    }

    private static IDisposable StartDesktop(DesktopCallbacks callbacks)
    {
        var desktop = new DxgiScreenFpsMonitor(callbacks.Present, callbacks.Availability, callbacks.MonitorChanged);
        desktop.Start();
        return desktop;
    }

    private static Target? ResolveLiveRenderTarget()
    {
        // 1. Prefer configured game if it is currently running
        if (!AdminHelper.IsAdministrator()) return null;
        var path = AppState.GamePath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            using var game = ProcessIdentity.FindGameProcess(path);
            if (game is not null)
            {
                try { return new(game.Id, game.StartTime.ToUniversalTime().Ticks, Core.GamePathService.LabelFor(path), game.ProcessName); }
                catch { }
            }
        }

        // 2. Otherwise inspect foreground window process if it looks like a real app/game
        var fgPid = Win32ForegroundProbe.ForegroundProcessId();
        if (fgPid > 4 && fgPid != Environment.ProcessId)
        {
            try
            {
                using var proc = Process.GetProcessById(fgPid);
                var name = proc.ProcessName;
                if (IsEligibleLiveTarget(name, fgPid))
                {
                    var label = Core.GamePathService.IsKnownGameExecutable(name + ".exe")
                        ? Core.GamePathService.LabelFor(name + ".exe")
                        : name;
                    return new(fgPid, proc.StartTime.ToUniversalTime().Ticks, label, name);
                }
            }
            catch { }
        }
        return null;
    }

    private static IRenderCapture? StartRender(Target target, RenderCallbacks callbacks, CancellationToken ct)
    {
        try
        {
            // Probe once per launch. Re-check trust and the process instance immediately before
            // Process.Start, even if the earlier foreground scan or help probe took several seconds.
            var path = PresentMonLocator.Probe();
            if (path is null || PresentMonSampler.DetectFamily(path) != PresentMonSampler.ArgsFamily.V2)
                return null;
            var psi = new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in PresentMonSampler.BuildV2Arguments(LiveSessionName, target.Pid, "", lightLiveMode: true))
                psi.ArgumentList.Add(arg);
            using var verified = TrustedCaptureTool.OpenVerified(path);
            using var game = Process.GetProcessById(target.Pid);
            if (game.StartTime.ToUniversalTime().Ticks != target.Started || game.HasExited || ct.IsCancellationRequested)
                return null;
            var process = Process.Start(psi);
            return process is null ? null : new RenderCapture(process, target.Pid, callbacks);
        }
        catch (Exception ex)
        {
            ErrorLog.Write("hud-presentmon", ex);
            return null;
        }
    }

    private sealed class RenderCapture : IRenderCapture
    {
        private readonly Process _process;
        private readonly Task _readers;

        internal RenderCapture(Process process, int pid, RenderCallbacks callbacks)
        {
            _process = process;
            _readers = Task.WhenAll(Task.Run(async () =>
            {
                try
                {
                    var error = await LiveFrameStream.ReadAsync(process.StandardOutput,
                        ms => { callbacks.Frame(ms); return true; }, targetPid: pid).ConfigureAwait(false);
                    if (error is not null) callbacks.InvalidStream();
                }
                catch { callbacks.InvalidStream(); }
            }), Task.Run(async () =>
            {
                try
                {
                    await LiveFrameStream.ReadDiagnosticsAsync(process.StandardError, line =>
                    {
                        if (PresentMonSampler.HasPermissionError(line)) callbacks.PermissionDenied();
                        if (PresentMonSampler.MaxLostEvents([line]) > 0) callbacks.EventsLost();
                    }).ConfigureAwait(false);
                }
                catch { /* A process being stopped may close the error pipe. */ }
            }));
        }

        public bool HasExited
        {
            get
            {
                try { return _process.HasExited; }
                catch { return true; }
            }
        }

        public void Abort()
        {
            // Only the child created by this reader is eligible, never the observed game.
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* Already exited or disposed. */ }
            finally { NativeEtwControl.StopSession(LiveSessionName); }
        }

        public void Dispose()
        {
            try
            {
                NativeEtwControl.StopSession(LiveSessionName);
                if (!_process.WaitForExit(1200)) _process.Kill(entireProcessTree: true);
            }
            catch
            {
                try { _process.Kill(entireProcessTree: true); } catch { }
            }
            finally
            {
                _process.Dispose();
                try { _readers.Wait(TimeSpan.FromMilliseconds(250)); }
                catch (AggregateException ex) { ErrorLog.Write("hud-drain", ex); }
            }
        }
    }

    /// <summary>
    /// Streams PresentMon CSV lines for live HUD while enforcing single-swapchain purity:
    /// ignores one-off secondary surfaces (&lt;3 active frames) and signals ambiguity if two distinct
    /// swapchains actively present concurrently so HUD never mixes two frame streams into a bogus rate.
    /// </summary>
    internal static async Task StreamSingleSwapChainAsync(TextReader input, Action<double> onFrame,
        Action onAmbiguousSwapChain, int? targetPid = null)
    {
        var error = await LiveFrameStream.ReadAsync(input, ms => { onFrame(ms); return true; },
            targetPid: targetPid).ConfigureAwait(false);
        if (error == FrameParseError.AmbiguousSwapChain) onAmbiguousSwapChain();
    }
}
