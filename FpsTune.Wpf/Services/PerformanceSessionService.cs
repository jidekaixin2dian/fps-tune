using System.IO;
using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 性能会话服务：应用级拥有，页面切换不影响运行中的会话。
/// 运行中每 AutosaveEverySamples 个样本快照一次到 _active.json，
/// 进程异常退出后由 PerformanceSessionStore.RecoverInterruptedSession 在下次启动恢复。
/// </summary>
public sealed class PerformanceSessionService : IDisposable
{
    /// <summary>内存缓冲上限：正常 14400（≥4 小时 @1s）；低配 4800（采样 3 秒，等效覆盖更久且内存更省）。</summary>
    public static int CurrentBufferCapacity => UiPerformance.LowSpec ? 4800 : 14400;
    public const int AutosaveEverySamples = 60;

    private MetricsSampler? _sampler;
    private readonly Func<TimeSpan, int, MetricsSampler> _createSampler;
    private readonly Func<SessionFpsRecorder> _createFpsRecorder;
    private readonly Func<ILiveHudFpsMonitor>? _createLiveMonitor;
    private readonly bool _autoAttachEnabled;
    private SessionFpsRecorder? _fpsRecorder;
    private ILiveHudFpsMonitor? _liveMonitor;
    private string _name = "";
    private string? _sessionGamePath;
    private GameProcessRun? _pinnedRun;
    private long _lastAutoAttachTick;
    private int _autoAttachProbing;
    private readonly object _attachGate = new();
    private readonly object _standaloneGate = new();
    private DateTime _startedAt;
    private DateTime? _fpsAttachedAt;
    private int _sampleCount;
    private int _disposed;
    private PerformanceSessionStore.ActiveSessionLease? _activeOwner;
    private Task<PerformanceSession?>? _stopTask;
    private readonly Stopwatch _clock = new();
    private readonly HashSet<string> _sessionLiveSubscribers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _standaloneLiveSubscribers = new(StringComparer.Ordinal);
    private bool HasSessionLiveSubscribers { get { lock (_attachGate) return _sessionLiveSubscribers.Count > 0; } }
    private bool HasStandaloneLiveSubscribers { get { lock (_attachGate) return _standaloneLiveSubscribers.Count > 0; } }
    internal Guid RunId { get; private set; }
    public string? ActiveSessionGamePath => IsRunning ? _sessionGamePath : null;
    public LiveFpsSnapshot? CurrentLiveFps => IsRunning ? _fpsRecorder?.ReadLive() : _liveMonitor?.ReadLive();
    public LiveFpsSource CurrentLiveFpsSource => IsRunning
        ? (_fpsRecorder?.ReadLive() is not null ? LiveFpsSource.SessionRender : LiveFpsSource.None)
        : (_liveMonitor?.Source ?? LiveFpsSource.None);
    public string? CurrentLiveFpsTargetName => IsRunning
        ? (Conditions?.GameName ?? SessionName)
        : _liveMonitor?.TargetName;
    public string? CurrentStandaloneUnavailableReasonKey => IsRunning ? null : _liveMonitor?.UnavailableReasonKey;
    public bool IsWaitingForGameAttach => IsRunning && _autoAttachEnabled && _pinnedRun is null
        && !string.IsNullOrWhiteSpace(_sessionGamePath)
        && _fpsRecorder is { IsAttached: false, UnavailableReasonKey: "Str.FpsReasonNoGameProcess" };

    /// <summary>会话采集或独立 HUD 监视期间的逐帧钩子（0.5.0 M4：HUD 帧时间折线）。</summary>
    public event Action<double>? FrameObserved;
    /// <summary>Fires whenever the active live FPS source or target changes so HUD clears stale frame timelines.</summary>
    public event Action? LiveFpsReset;

    private void ForwardFrame(double ms) => FrameObserved?.Invoke(ms);
    private void NotifyLiveFpsReset() => LiveFpsReset?.Invoke();
    private void NotifyStateChanged() => StateChanged?.Invoke();

    internal void RequestLiveFps(bool enabled) => SetLiveFpsSubscription("hud", enabled, includeStandalone: true);

    internal void SetLiveFpsSubscription(string subscriberKey, bool enabled, bool includeStandalone)
    {
        bool sessionActive;
        lock (_attachGate)
        {
            if (enabled)
            {
                _sessionLiveSubscribers.Add(subscriberKey);
                if (includeStandalone) _standaloneLiveSubscribers.Add(subscriberKey);
            }
            else
            {
                _sessionLiveSubscribers.Remove(subscriberKey);
                _standaloneLiveSubscribers.Remove(subscriberKey);
            }
            sessionActive = _sessionLiveSubscribers.Count > 0;
            _fpsRecorder?.SetLiveMonitoring(sessionActive);
        }
        SyncStandaloneMonitor();
    }

    internal (string GameName, string Source, string? TargetProcess, bool HasPerFrameStutter) ResolveEvidenceAttribution()
    {
        if (IsRunning)
        {
            var game = Conditions?.GameName ?? SessionName;
            return (game, "session-render", game, true);
        }
        return CurrentLiveFpsSource switch
        {
            LiveFpsSource.LiveRender => (CurrentLiveFpsTargetName ?? "", "live-render", CurrentLiveFpsTargetName, true),
            LiveFpsSource.DesktopPresent => (Str.T("Str.HudDesktopSourceName"), "desktop-present", null, false),
            _ => ("", "none", null, false),
        };
    }

    private void SyncStandaloneMonitor()
    {
        lock (_standaloneGate)
        {
            var shouldRun = Volatile.Read(ref _disposed) == 0 && HasStandaloneLiveSubscribers && !IsRunning && !IsStopping;
            if (!shouldRun)
            {
                _liveMonitor?.Stop();
                return;
            }
            if (_liveMonitor is null && _createLiveMonitor is not null)
            {
                _liveMonitor = _createLiveMonitor();
                _liveMonitor.FrameObserved += ForwardFrame;
                _liveMonitor.SourceReset += NotifyLiveFpsReset;
                _liveMonitor.StateChanged += NotifyStateChanged;
            }
            _liveMonitor?.Start();
        }
    }

    private void StopStandaloneMonitor()
    {
        lock (_standaloneGate)
        {
            _liveMonitor?.Stop();
        }
    }

    private void DisposeStandaloneMonitor()
    {
        ILiveHudFpsMonitor? monitor;
        lock (_standaloneGate)
        {
            monitor = _liveMonitor;
            _liveMonitor = null;
        }
        if (monitor is null) return;
        monitor.FrameObserved -= ForwardFrame;
        monitor.SourceReset -= NotifyLiveFpsReset;
        monitor.StateChanged -= NotifyStateChanged;
        monitor.Dispose();
    }
    public double SampleIntervalSeconds { get; private set; }
    public SessionConditions? Conditions { get; private set; }
    public event Action<string>? AutomaticStopFailed;

    public bool IsRunning { get; private set; }
    public bool IsStopping { get; private set; }
    public string SessionName => _name;
    public DateTime StartedAt => _startedAt;
    public MetricSample? LatestSample { get; private set; }
    public TimeSpan Elapsed => IsRunning ? DateTime.Now - _startedAt : TimeSpan.Zero;

    /// <summary>当前采样间隔（低配模式 3 秒，正常 1 秒）。</summary>
    public static TimeSpan CurrentInterval => TimeSpan.FromSeconds(UiPerformance.LowSpec ? 3 : 1);

    /// <summary>新样本（在创建线程回调）。</summary>
    public event Action<MetricSample>? Sampled;
    /// <summary>开始/结束等状态变化。</summary>
    public event Action? StateChanged;

    public PerformanceSessionService()
        : this((interval, capacity) => new MetricsSampler(interval, capacity),
            () => new SessionFpsRecorder(),
            () => new LiveHudFpsMonitor(),
            autoAttachEnabled: true)
    { }

    internal PerformanceSessionService(Func<TimeSpan, int, MetricsSampler> createSampler, Func<SessionFpsRecorder> createFpsRecorder)
        : this(createSampler, createFpsRecorder, createLiveMonitor: null, autoAttachEnabled: false)
    { }

    internal PerformanceSessionService(
        Func<TimeSpan, int, MetricsSampler> createSampler,
        Func<SessionFpsRecorder> createFpsRecorder,
        Func<ILiveHudFpsMonitor>? createLiveMonitor,
        bool autoAttachEnabled)
    {
        _createSampler = createSampler;
        _createFpsRecorder = createFpsRecorder;
        _createLiveMonitor = createLiveMonitor;
        _autoAttachEnabled = autoAttachEnabled;
    }

    /// <summary>运行中最近一次各指标不可用原因（空字典 = 全部可用）。</summary>
    public IReadOnlyDictionary<string, string> CurrentUnavailableReasons
        => _sampler?.UnavailableReasons ?? new Dictionary<string, string>();

    /// <summary>0.2.0 C-E：运行中 FPS 采集的不可用原因资源键（null = FPS 正在记录）。</summary>
    public string? CurrentFpsUnavailableReasonKey => _fpsRecorder?.UnavailableReasonKey;

    /// <summary>运行中已缓冲的样本（只读快照语义，UI 线程使用）。</summary>
    public IReadOnlyList<MetricSample> RunningBuffer => _sampler?.Buffer ?? Array.Empty<MetricSample>();

    public bool Start(string name, SessionConditions? conditions = null)
        => StartCore(name, AppState.GamePath, conditions);

    internal bool StartForGame(string name, string gamePath, GameProcessRun? run = null)
    {
        var template = SessionTemplateStore.Load(gamePath);
        // Launch/exit sessions run until exit; a manual template's timer must not truncate them.
        return StartCore(name, gamePath, template is null ? null : template with { TargetSeconds = null }, run);
    }

    private bool StartCore(string name, string? gamePath, SessionConditions? conditions, GameProcessRun? run = null)
    {
        if (GamePreparationService.IsRunning) throw new InvalidOperationException(Str.T("Str.PrepareBusy"));
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(PerformanceSessionService));
        if (IsRunning || IsStopping)
            return false;
        var captured = SessionConditionRules.CaptureGame(gamePath, conditions);
        if (!SessionConditionRules.IsValid(captured))
            throw new ArgumentException(Str.T("Str.ConditionInvalid"), nameof(conditions));

        var owner = PerformanceSessionStore.TryAcquireActiveSessionOwnership();
        if (owner is null)
            return false;
        _activeOwner = owner;
        try
        {
            // A leftover active snapshot without a cancellation tombstone is
            // recoverable data and must never be overwritten by a new session.
            if (!owner.PrepareForNewSession())
            {
                ReleaseActiveOwner();
                return false;
            }

            // Hand off from standalone HUD monitor cleanly before starting Session PresentMon (no duplicate sessions).
            StopStandaloneMonitor();
            NotifyLiveFpsReset();

            _name = string.IsNullOrWhiteSpace(name) ? DefaultSessionName() : name.Trim();
            _sessionGamePath = gamePath;
            _pinnedRun = run;
            _lastAutoAttachTick = Environment.TickCount64;
            RunId = Guid.NewGuid();
            _startedAt = DateTime.Now;
            _fpsAttachedAt = null;
            Conditions = captured;
            _clock.Restart();
            _sampleCount = 0;
            var interval = CurrentInterval;
            SampleIntervalSeconds = interval.TotalSeconds;
            _sampler = _createSampler(interval, CurrentBufferCapacity);
            _sampler.Sampled += OnSample;
            // 0.2.0 C-E：会话期间同步跑 PresentMon（可选能力，失败降级并记录原因键）。
            _fpsRecorder = _createFpsRecorder();
            _fpsRecorder.FrameObserved += ForwardFrame;
            _fpsRecorder.StateChanged += NotifyStateChanged;
            _fpsRecorder.SetLiveMonitoring(HasSessionLiveSubscribers);
            if (_fpsRecorder.Start(gamePath, run))
                _fpsAttachedAt = _startedAt;
            IsRunning = true;
            _sampler.Start();
            StateChanged?.Invoke();
            return true;
        }
        catch
        {
            IsRunning = false;
            _clock.Stop();
            if (_fpsRecorder is not null)
            {
                _fpsRecorder.FrameObserved -= ForwardFrame;
                _fpsRecorder.StateChanged -= NotifyStateChanged;
                _fpsRecorder.Stop();
            }
            _fpsRecorder = null;
            _sampler?.Dispose();
            _sampler = null;
            LatestSample = null;
            ReleaseActiveOwner();
            SyncStandaloneMonitor();
            throw;
        }
    }

    /// <summary>结束会话；save=false 等价取消（丢弃数据）。返回保存或构造出的会话，未保存时返回 null。</summary>
    public PerformanceSession? Stop(bool save = true)
    {
        if (IsStopping) throw new InvalidOperationException(Str.T("Str.SessionSaving"));
        if (!IsRunning) return null;
        var (session, recorder) = BeginStop();
        return CompleteStop(session, recorder, save);
    }

    /// <summary>在创建线程冻结采样快照，后台结束 FPS 与写盘；重复请求等待同一次保存。</summary>
    public Task<PerformanceSession?> StopAsync(bool save = true)
    {
        if (IsStopping) return _stopTask!;
        if (!IsRunning) return Task.FromResult<PerformanceSession?>(null);
        var (session, recorder) = BeginStop();
        _stopTask = CompleteStopAsync(session, recorder, save);
        StateChanged?.Invoke();
        return _stopTask;
    }

    private async Task<PerformanceSession?> CompleteStopAsync(PerformanceSession session, SessionFpsRecorder? recorder, bool save)
    {
        try { return await Task.Run(() => CompleteStop(session, recorder, save, notify: false)); }
        finally { StateChanged?.Invoke(); }
    }

    private (PerformanceSession Session, SessionFpsRecorder? Recorder) BeginStop()
    {
        var sampler = _sampler;
        sampler?.Stop();
        if (sampler is not null) sampler.Sampled -= OnSample;
        var session = ToSession(DateTime.Now);
        SessionFpsRecorder? recorder;
        lock (_attachGate)
        {
            IsStopping = true;
            recorder = _fpsRecorder;
            _fpsRecorder = null;
            _sessionGamePath = null;
            _pinnedRun = null;
        }
        if (recorder is not null)
        {
            recorder.FrameObserved -= ForwardFrame;
            recorder.StateChanged -= NotifyStateChanged;
        }
        _clock.Stop();
        // Dispose only touches the timer on this thread; counter disposal is already deferred.
        sampler?.Dispose();
        _sampler = null;
        LatestSample = null;
        return (session, recorder);
    }

    private PerformanceSession? CompleteStop(PerformanceSession session, SessionFpsRecorder? recorder, bool save, bool notify = true)
    {
        Exception? failure = null;
        try
        {
            // Keep the final hardware samples recoverable even if FPS draining or saving is interrupted.
            if (save) _activeOwner?.SaveSnapshot(session with { Id = "active-snapshot" });
            if (recorder is not null)
            {
                var fps = recorder.Stop(parse: save);
                session = session with { Fps = fps, FpsNote = fps is null ? recorder.UnavailableReasonKey : null };
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        if (save && failure is null)
        {
            var sessionPersisted = false;
            try
            {
                PerformanceSessionStore.Save(session);
                sessionPersisted = true;
                PerformanceSessionStore.EnforceRetention();
                if (PerformanceSessionStore.HasActiveSnapshot)
                {
                    // The historical save is complete, so persist a durable
                    // "handled" tombstone before attempting active cleanup.
                    if (_activeOwner?.MarkHandled() != true)
                        throw new IOException("无法写入会话已处理标记；active 快照仍保留。");
                    if (_activeOwner?.ClearSnapshot() == true)
                        _activeOwner?.ClearTombstone();
                }
                else
                {
                    _activeOwner?.ClearTombstone();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                if (!sessionPersisted)
                {
                    // Keep a complete fallback snapshot for the next launch when
                    // the final historical write fails (for example, disk full).
                    _activeOwner?.SaveSnapshot(session with { Id = "active-snapshot" });
                }
            }
        }
        else if (!save)
        {
            // Write the tombstone before deleting. If deletion fails, the next
            // process will honor the cancellation and only retry cleanup.
            if (PerformanceSessionStore.HasActiveSnapshot &&
                _activeOwner?.MarkCancelled() != true)
            {
                failure ??= new IOException("无法写入取消标记；会话未取消，active 快照仍保留。");
            }
            else if (PerformanceSessionStore.HasActiveSnapshot &&
                     _activeOwner?.ClearSnapshot() == true)
            {
                _activeOwner?.ClearTombstone();
            }
            else if (!PerformanceSessionStore.HasActiveSnapshot)
            {
                _activeOwner?.ClearTombstone();
            }
        }

        try
        {
            IsRunning = false;
            IsStopping = false;
            NotifyLiveFpsReset();
            SyncStandaloneMonitor();
            if (notify) StateChanged?.Invoke();
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }
        finally
        {
            ReleaseActiveOwner();
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
        return save ? session : null;
    }

    public void Cancel() => Stop(save: false);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        // A normal window close awaits StopAsync. Never release its ownership underneath a pending save.
        if (IsStopping) return;
        if (IsRunning)
        {
            try
            {
                Stop(save: true);
            }
            catch
            {
                // Dispose is used by application shutdown and must not abort
                // exit. Saving failures leave the active snapshot for startup recovery.
            }
        }
        DisposeStandaloneMonitor();
        _sampler?.Dispose();
        _sampler = null;
        ReleaseActiveOwner();
    }

    private PerformanceSession ToSession(DateTime endedAt, SessionFpsStats? fps = null, string? fpsNote = null)
    {
        var buffer = _sampler?.Buffer ?? Array.Empty<MetricSample>();
        var points = new List<SessionSamplePoint>(buffer.Count);
        foreach (var s in buffer)
            points.Add(new SessionSamplePoint(
                s.Timestamp,
                s.CpuPercent,
                s.MemoryPercent,
                s.GpuPercent,
                s.VramUsedBytes is { } b && double.IsFinite(b) ? Math.Round(b / 1024.0 / 1024.0, 1) : null));
        // 显存容量在会话内是常量：取首个有效样本的容量入库，供离线洞察计算占比
        var vramTotalRaw = buffer.Select(s => s.VramTotalBytes).FirstOrDefault(t => t is { } v && v > 0);
        var vramTotalMib = vramTotalRaw is { } total
            ? Math.Round(total / 1024.0 / 1024.0, 1)
            : (double?)null;
        return new PerformanceSession(
            PerformanceSessionStore.NewSessionId(),
            _name,
            _startedAt,
            endedAt,
            PerformanceSessionStore.CurrentSchemaVersion,
            SampleIntervalSeconds,
            points,
            vramTotalMib,
            fps,
            fpsNote,
            Conditions,
            _fpsAttachedAt);
    }

    private async void OnSample(MetricSample sample)
    {
        LatestSample = sample;
        _sampleCount++;
        TryDelayedAutoAttach();
        if (_sampleCount % AutosaveEverySamples == 0 && _sampler is not null)
        {
            // 快照不带 FPS（终值在 Stop 时统一解析）；FPS 不可用原因随快照落库，恢复会话可明示。
            var snapshot = ToSession(DateTime.Now) with
            {
                Id = "active-snapshot",
                FpsNote = _fpsRecorder?.UnavailableReasonKey,
            };
            _activeOwner?.SaveSnapshot(snapshot);
        }
        Sampled?.Invoke(sample);
        if (IsRunning && !IsStopping && Conditions?.TargetSeconds is { } target && _clock.Elapsed.TotalSeconds >= target)
        {
            try { await StopAsync(save: true); }
            catch (Exception ex) { AutomaticStopFailed?.Invoke(ex.Message); }
        }
    }

    // 默认名会直接过 IsValidSessionName（文件名字符集），不能用带冒号的 "HH:mm"
    //（自动录制路径 AutoPerformanceSessionService 同款口径用 "HH-mm"）。
    public static string DefaultSessionName() => "会话 " + DateTime.Now.ToString("MM-dd HH-mm");

    public static bool IsValidSessionName(string? name)
    {
        var t = (name ?? "").Trim();
        return t.Length > 0
            && t.Length <= 60
            && t.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && !t.Any(char.IsControl);
    }

    internal void TryDelayedAutoAttach(bool force = false)
    {
        if (!IsRunning || IsStopping || !_autoAttachEnabled || _pinnedRun is not null)
            return;
        var recorder = _fpsRecorder;
        if (recorder is null || recorder.IsAttached || recorder.UnavailableReasonKey != "Str.FpsReasonNoGameProcess")
            return;
        var now = Environment.TickCount64;
        if (!force && now - _lastAutoAttachTick < 2000)
            return;
        if (Interlocked.Exchange(ref _autoAttachProbing, 1) != 0)
            return;
        _lastAutoAttachTick = now;

        var runId = RunId;
        var gamePath = _sessionGamePath;
        if (string.IsNullOrWhiteSpace(gamePath))
        {
            Interlocked.Exchange(ref _autoAttachProbing, 0);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                bool attached = false;
                lock (_attachGate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || !IsRunning || IsStopping || RunId != runId
                        || !ReferenceEquals(_fpsRecorder, recorder) || recorder.IsAttached)
                        return;
                    attached = recorder.Start(gamePath, null);
                    if (attached)
                    {
                        _fpsAttachedAt ??= DateTime.Now;
                        recorder.SetLiveMonitoring(_sessionLiveSubscribers.Count > 0);
                    }
                }
                if (attached)
                    StateChanged?.Invoke();
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _autoAttachProbing, 0);
            }
        });
    }

    private void ReleaseActiveOwner()
    {
        var owner = _activeOwner;
        _activeOwner = null;
        owner?.Dispose();
    }
}
