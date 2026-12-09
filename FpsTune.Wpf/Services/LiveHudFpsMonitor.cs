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
    LiveFpsSnapshot? ReadLive();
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

    private readonly object _gate = new();
    private readonly LiveFrameWindow _live = new();
    private readonly DesktopRateWindow _desktopRate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Process? _etwProc;
    private DxgiScreenFpsMonitor? _dxgi;
    private volatile LiveFpsSource _source = LiveFpsSource.None;
    private volatile string? _targetName;
    private volatile string? _unavailableReasonKey;
    private int _activeTargetPid;
    private long _etwGeneration;
    private bool _running;
    private bool _disposed;

    public LiveFpsSource Source => _source;
    public string? TargetName => _targetName;
    public string? UnavailableReasonKey => _unavailableReasonKey;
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
            if (_disposed || _running) return;
            _running = true;
            _live.SetEnabled(true);
            _desktopRate.SetEnabled(true);
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(() => RunCoordinatorAsync(ct));
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            cts = _cts;
            loop = _loop;
            _cts = null;
            _loop = null;
        }
        try { cts?.Cancel(); } catch { }
        StopEtwProcess();
        StopDxgi();
        try { loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        cts?.Dispose();
        _live.SetEnabled(false);
        _desktopRate.SetEnabled(false);
        SetState(LiveFpsSource.None, null, null, 0);
    }

    public LiveFpsSnapshot? ReadLive() => _source switch
    {
        LiveFpsSource.LiveRender => _live.Read(),
        LiveFpsSource.DesktopPresent => _desktopRate.Read(),
        _ => null,
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private void OnRenderFrame(long generation, double ms)
    {
        if (Volatile.Read(ref _etwGeneration) != generation || _source != LiveFpsSource.LiveRender) return;
        _live.Add(ms);
        FrameObserved?.Invoke(ms);
    }

    private void OnDesktopPresentBatch(double elapsedMs, uint frames)
    {
        if (_source != LiveFpsSource.DesktopPresent) return;
        _desktopRate.Add(elapsedMs, frames);
    }

    private void OnDesktopMonitorChanged()
    {
        _desktopRate.Clear();
        SourceReset?.Invoke();
    }

    private void SetState(LiveFpsSource source, string? target, string? reasonKey, int targetPid)
    {
        var sourceOrTargetChanged = _source != source || !string.Equals(_targetName, target, StringComparison.Ordinal) || _activeTargetPid != targetPid;
        var changed = sourceOrTargetChanged || _unavailableReasonKey != reasonKey;
        if (sourceOrTargetChanged)
        {
            _live.Clear();
            _desktopRate.Clear();
            _activeTargetPid = targetPid;
        }
        _source = source;
        _targetName = target;
        _unavailableReasonKey = reasonKey;
        if (sourceOrTargetChanged) SourceReset?.Invoke();
        if (changed) StateChanged?.Invoke();
    }

    private async Task RunCoordinatorAsync(CancellationToken ct)
    {
        var etwBlocked = false;
        var etwRetryAfterTick = 0L;
        var pidCooldownUntil = new Dictionary<int, long>();
        int? activeEtwPid = null;
        long etwStartedTick = 0;
        var etwFramesSeen = 0;
        var etwPermissionDenied = false;
        var etwEventsLost = false;
        var etwAmbiguousSwapChain = false;
        Task? etwReaderTask = null;
        Task? etwErrorTask = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var now = Environment.TickCount64;
                if (etwBlocked && now >= etwRetryAfterTick)
                    etwBlocked = false;

                if (pidCooldownUntil.Count > 32)
                {
                    foreach (var expired in pidCooldownUntil.Where(kv => now >= kv.Value).Select(kv => kv.Key).ToArray())
                        pidCooldownUntil.Remove(expired);
                }

                var canUseEtw = !etwBlocked
                    && AdminHelper.IsAdministrator()
                    && PresentMonLocator.Probe() is { } presentMon
                    && PresentMonSampler.DetectFamily(presentMon) == PresentMonSampler.ArgsFamily.V2;

                var desiredTarget = canUseEtw ? ResolveLiveRenderTarget() : null;
                if (desiredTarget is { } candidate
                    && pidCooldownUntil.TryGetValue(candidate.Pid, out var cooldownUntil)
                    && now < cooldownUntil)
                {
                    desiredTarget = null;
                }

                // Check existing ETW stream health
                if (activeEtwPid is { } runningPid)
                {
                    var procExited = IsEtwProcessExited();
                    var targetGone = desiredTarget is null || desiredTarget.Value.Pid != runningPid;
                    var frames = Volatile.Read(ref etwFramesSeen);
                    var stalledNoFrames = IsEtwStalledWithoutFrames(frames, etwStartedTick, now, etwEventsLost);
                    var exitedWithoutFrames = procExited && frames == 0;

                    if (etwPermissionDenied)
                    {
                        etwBlocked = true;
                        etwRetryAfterTick = now + 30_000;
                        StopEtwProcess();
                        activeEtwPid = null;
                    }
                    else if (stalledNoFrames || exitedWithoutFrames || etwAmbiguousSwapChain)
                    {
                        pidCooldownUntil[runningPid] = now + EtwPidCooldownMs;
                        if (desiredTarget is { } same && same.Pid == runningPid)
                            desiredTarget = null;
                        StopEtwProcess();
                        activeEtwPid = null;
                    }
                    else if (procExited || targetGone)
                    {
                        StopEtwProcess();
                        activeEtwPid = null;
                    }
                }

                // Start ETW stream if eligible and not currently running
                if (activeEtwPid is null && canUseEtw && desiredTarget is { } target)
                {
                    StopDxgi();
                    var pm = PresentMonLocator.Probe();
                    if (pm is not null)
                    {
                        etwFramesSeen = 0;
                        etwPermissionDenied = false;
                        etwEventsLost = false;
                        etwAmbiguousSwapChain = false;
                        var generation = Interlocked.Increment(ref _etwGeneration);
                        SetState(LiveFpsSource.LiveRender, target.DisplayName, null, target.Pid);
                        if (TryStartEtwProcess(pm, target.Pid, generation,
                            ms =>
                            {
                                if (Volatile.Read(ref _etwGeneration) != generation) return;
                                Interlocked.Increment(ref etwFramesSeen);
                                OnRenderFrame(generation, ms);
                            },
                            () => { if (Volatile.Read(ref _etwGeneration) == generation) etwPermissionDenied = true; },
                            () => { if (Volatile.Read(ref _etwGeneration) == generation) etwEventsLost = true; },
                            () => { if (Volatile.Read(ref _etwGeneration) == generation) etwAmbiguousSwapChain = true; },
                            out etwReaderTask, out etwErrorTask))
                        {
                            activeEtwPid = target.Pid;
                            etwStartedTick = now;
                        }
                        else
                        {
                            etwBlocked = true;
                            etwRetryAfterTick = now + 15_000;
                            SetState(LiveFpsSource.None, null, null, 0);
                        }
                    }
                }

                // If ETW is not active, keep read-only DXGI Desktop Duplication running as live HUD fallback
                if (activeEtwPid is null)
                {
                    EnsureDxgiStarted();
                }

                await Task.Delay(1500, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            StopEtwProcess();
            StopDxgi();
            _ = etwReaderTask;
            _ = etwErrorTask;
        }
    }

    private void EnsureDxgiStarted()
    {
        lock (_gate)
        {
            if (!_running || _dxgi is not null) return;
            // Do not claim DesktopPresent until DXGI actually binds to an output; surface unavailability honestly if it fails.
            SetState(LiveFpsSource.None, null, null, 0);
            _dxgi = new DxgiScreenFpsMonitor(
                OnDesktopPresentBatch,
                healthy =>
                {
                    if (!_running) return;
                    if (healthy)
                        SetState(LiveFpsSource.DesktopPresent, null, null, 0);
                    else
                        SetState(LiveFpsSource.None, null, "Str.HudDesktopUnavailable", 0);
                },
                OnDesktopMonitorChanged);
            _dxgi.Start();
        }
    }

    private void StopDxgi()
    {
        DxgiScreenFpsMonitor? dxgi;
        lock (_gate)
        {
            dxgi = _dxgi;
            _dxgi = null;
        }
        dxgi?.Dispose();
    }

    private static (int Pid, string DisplayName)? ResolveLiveRenderTarget()
    {
        // 1. Prefer configured game if it is currently running
        if (!string.IsNullOrWhiteSpace(AppState.GamePath))
        {
            using var game = ProcessIdentity.FindGameProcess(AppState.GamePath);
            if (game is not null)
            {
                try { return (game.Id, Core.GamePathService.LabelFor(AppState.GamePath)); }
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
                    return (fgPid, label);
                }
            }
            catch { }
        }
        return null;
    }

    private bool TryStartEtwProcess(string presentMonPath, int pid, long generation, Action<double> onFrame,
        Action onPermissionDenied, Action onEventsLost, Action onAmbiguousSwapChain,
        out Task? readerTask, out Task? errorTask)
    {
        readerTask = null;
        errorTask = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = presentMonPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in PresentMonSampler.BuildV2Arguments(LiveSessionName, pid, "", lightLiveMode: true))
                psi.ArgumentList.Add(arg);

            using var verified = TrustedCaptureTool.OpenVerified(presentMonPath);
            var proc = Process.Start(psi);
            if (proc is null) return false;

            lock (_gate)
            {
                if (!_running || Volatile.Read(ref _etwGeneration) != generation)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    proc.Dispose();
                    return false;
                }
                _etwProc = proc;
            }

            readerTask = Task.Run(async () =>
            {
                try
                {
                    await StreamSingleSwapChainAsync(proc.StandardOutput, onFrame, onAmbiguousSwapChain)
                        .ConfigureAwait(false);
                }
                catch { }
            });

            errorTask = Task.Run(async () =>
            {
                try
                {
                    while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        if (PresentMonSampler.HasPermissionError(line)) onPermissionDenied();
                        if (PresentMonSampler.MaxLostEvents([line]) > 0) onEventsLost();
                    }
                }
                catch { }
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Streams PresentMon CSV lines for live HUD while enforcing single-swapchain purity:
    /// ignores one-off secondary surfaces (&lt;3 active frames) and signals ambiguity if two distinct
    /// swapchains actively present concurrently so HUD never mixes two frame streams into a bogus rate.
    /// </summary>
    internal static async Task StreamSingleSwapChainAsync(TextReader input, Action<double> onFrame, Action onAmbiguousSwapChain)
    {
        const int minActiveFrames = 3;
        var headerLine = await input.ReadLineAsync().ConfigureAwait(false);
        if (headerLine is null) return;
        var header = FrameTimeStats.ReadHeader(headerLine);
        var frameCol = FrameTimeStats.FindColumn(header);
        if (frameCol < 0) return;
        var isFps = header[frameCol].Equals("FPS", StringComparison.OrdinalIgnoreCase);
        var chainCol = Array.FindIndex(header, h => h.Equals("SwapChainAddress", StringComparison.OrdinalIgnoreCase));
        var dropCol = Array.FindIndex(header, h => h.Equals("Dropped", StringComparison.OrdinalIgnoreCase));
        var dispCol = Array.FindIndex(header, h => h.Equals("DisplayedTime", StringComparison.OrdinalIgnoreCase)
            || h.Equals("MsBetweenDisplayChange", StringComparison.OrdinalIgnoreCase));

        string? primaryChain = null;
        var activeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        while (await input.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0 || line.Length > FrameTimeStats.MaxCsvLineChars) continue;
            var pos = 0;
            double? ms = null;
            string? chain = null;
            bool? dropped = null;
            bool? displayed = null;
            for (var i = 0; FrameTimeStats.NextField(line, ref pos, out var field); i++)
            {
                if (i == frameCol)
                {
                    if (double.TryParse(field, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var val)
                        && double.IsFinite(val) && val > 0)
                    {
                        var converted = isFps ? 1000.0 / val : val;
                        if (double.IsFinite(converted) && converted > 0) ms = converted;
                    }
                }
                else if (i == chainCol && !field.IsEmpty)
                {
                    chain = field.ToString();
                }
                else if (i == dropCol)
                {
                    if (field.SequenceEqual("1") || field.Equals("true", StringComparison.OrdinalIgnoreCase)) dropped = true;
                    else if (field.SequenceEqual("0") || field.Equals("false", StringComparison.OrdinalIgnoreCase)) dropped = false;
                }
                else if (i == dispCol)
                {
                    if (double.TryParse(field, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
                        && double.IsFinite(d) && d > 0)
                        displayed = true;
                }
            }
            if (ms is not { } validMs) continue;

            if (chainCol >= 0 && !string.IsNullOrEmpty(chain))
            {
                var isActiveFrame = dropped.HasValue ? !dropped.Value : (displayed ?? true);
                if (isActiveFrame)
                {
                    activeCounts.TryGetValue(chain, out var count);
                    count++;
                    activeCounts[chain] = count;
                    if (count >= minActiveFrames)
                    {
                        if (primaryChain is null)
                            primaryChain = chain;
                        else if (!primaryChain.Equals(chain, StringComparison.OrdinalIgnoreCase))
                        {
                            onAmbiguousSwapChain();
                            return;
                        }
                    }
                }
                if (primaryChain is not null && !primaryChain.Equals(chain, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            onFrame(validMs);
        }
    }

    private bool IsEtwProcessExited()
    {
        lock (_gate)
        {
            if (_etwProc is null) return true;
            try { return _etwProc.HasExited; }
            catch { return true; }
        }
    }

    private void StopEtwProcess()
    {
        Interlocked.Increment(ref _etwGeneration);
        Process? proc;
        lock (_gate)
        {
            proc = _etwProc;
            _etwProc = null;
        }
        if (proc is null) return;
        try
        {
            NativeEtwControl.StopSession(LiveSessionName);
            if (!proc.WaitForExit(1200))
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
        finally
        {
            try { proc.Dispose(); } catch { }
        }
    }
}
