using System.Diagnostics;
using System.IO;
using System.Text;
using System.Globalization;

namespace FpsTune.Wpf.Services;

/// <summary>一次会话的 FPS 汇总（PresentMon 解析产物）。纯数据，随会话持久化。</summary>
public sealed record SessionFpsStats(int Samples, double AvgFps, double P1Low, double P99Ms, int Stutters);

/// <summary>
/// 0.2.0 C-E：会话 FPS 采集器。会话开始时拉起 PresentMon（stdout 流），结束时终止并解析。
/// 三个降级原因均以资源键记录（UI 侧 Str.T 明示，不静默失效）：
/// 未找到 PresentMon / 未检测到游戏进程 / 采样解析失败。
/// </summary>
public sealed class SessionFpsRecorder
{
    internal const long MaxOutputBytes = 64L * 1024 * 1024;
    internal const int MaxOutputLines = FrameTimeStats.MaxFrameCount + 1;
    private readonly Func<string?> _findPresentMon;
    private readonly Func<string?, Process?> _findGameProcess;
    private readonly Func<ProcessStartInfo, Process?> _start;
    private readonly Func<Process, Task<string[]>>? _readOutput;
    private readonly Action<Process> _kill;
    private readonly bool _verifyExecutable;

    // Redirected pipe callbacks may complete after a cancelled or timed-out Stop. Never reuse
    // a window, an error field or the termination action across process instances.
    private sealed class Recording
    {
        internal volatile Process? Process;
        internal string? ProcessName;
        internal Task<string[]>? ReadTask;
        internal Task? Capture;
        internal Task<string?>? Errors;
        internal FileStream? Output;
        internal string? Aborted, Reason, ParseError;
        internal volatile bool Stopping;
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _cutoff = long.MaxValue;
        internal void Freeze()
        {
            Interlocked.CompareExchange(ref _cutoff, Stopwatch.GetTimestamp(), long.MaxValue);
            Stopping = true;
        }

        // A timestamped, buffered frame may still belong to the window. Without
        // absolute QPC we only know whether the row arrived before the stop request.
        internal bool Admit(double? qpcMs)
        {
            var cutoff = Volatile.Read(ref _cutoff);
            if (cutoff == long.MaxValue) return true;
            return qpcMs is { } ms && ms >= _started * 1000d / Stopwatch.Frequency &&
                ms <= cutoff * 1000d / Stopwatch.Frequency;
        }
        internal long FrameCount;
        internal readonly LiveFrameWindow Live = new();
        internal string? Unavailable => Volatile.Read(ref Aborted) ?? Volatile.Read(ref Reason);

        private readonly object _termination = new();
        private bool _terminated;

        internal void Terminate(Action<Process> stop)
        {
            lock (_termination)
            {
                if (_terminated || Process is not { } process) return;
                _terminated = true;
                stop(process);
            }
        }
    }

    private readonly object _lifecycle = new();
    private readonly object _preview = new();
    private volatile Recording _current = new();
    private bool _monitoring;
    private bool _closing;

    internal void SetLiveMonitoring(bool enabled)
    {
        lock (_preview)
        {
            _monitoring = enabled;
            _current.Live.SetEnabled(enabled && !_current.Stopping);
        }
    }

    internal LiveFpsSnapshot? ReadLive()
    {
        var run = _current;
        return run.Unavailable is null && !run.Stopping ? run.Live.Read() : null;
    }

    internal bool IsAttached => _current.Process is not null;
    internal void Freeze() => _current.Freeze();
    internal LiveFpsObservation ReadObservation(string? label, bool includeFrames)
    {
        var run = _current;
        var reason = run.Unavailable;
        return run.Process is not null && !run.Stopping && reason is null
            ? LiveFpsObservation.Render(LiveFpsSource.SessionRender, label, run.ProcessName, run.Live, includeFrames)
            : new(LiveFpsSource.None, null, null, reason);
    }

    /// <summary>每收到一帧触发的钩子。仅在采集进行中有事件。</summary>
    internal event Action<double>? FrameObserved;
    /// <summary>Fires when live stderr or early child exit changes the capture availability state.</summary>
    internal event Action? StateChanged;

    private void NotifyStateChanged() => SessionNotifications.Publish(StateChanged, "recorder-observer");

    internal void ObserveFrame(double ms) => ObserveFrame(_current, ms);

    private void ObserveFrame(Recording run, double ms)
    {
        if (run.Stopping || !ReferenceEquals(_current, run)) return;
        if (Interlocked.Increment(ref run.FrameCount) == 1 &&
            Interlocked.CompareExchange(ref run.Reason, null, "Str.FpsReasonEventsLost") == "Str.FpsReasonEventsLost")
            NotifyStateChanged();
        run.Live.Add(ms);
        foreach (var observer in Delegate.EnumerateInvocationList(FrameObserved))
        {
            if (run.Stopping || !ReferenceEquals(_current, run)) break;
            try { observer(ms); }
            catch { /* A closed preview must not abort capture or cause per-frame disk I/O. */ }
        }
    }

    public SessionFpsRecorder(
        Func<string?>? findPresentMon = null,
        Func<string?, Process?>? findGameProcess = null,
        Func<ProcessStartInfo, Process?>? startProcess = null,
        Func<Process, Task<string[]>>? readOutput = null,
        Action<Process>? kill = null)
    {
        _findPresentMon = findPresentMon ?? PresentMonLocator.Probe;
        _findGameProcess = findGameProcess ?? ProcessIdentity.FindGameProcess;
        _start = startProcess ?? Process.Start;
        _verifyExecutable = startProcess is null;
        _readOutput = readOutput;
        _kill = kill ?? GracefulStopPresentMon;
    }

    internal static string SessionEtwName => $"FpsTune-Session-{Environment.ProcessId}";

    private static void GracefulStopPresentMon(Process p)
    {
        try
        {
            NativeEtwControl.StopSession(SessionEtwName);
            if (p.WaitForExit(1500))
                return;
        }
        catch { }
        try { p.Kill(entireProcessTree: true); } catch { /* 已退出即达标 */ }
    }

    /// <summary>不可用原因的资源键（Start 失败或 Stop 解析失败时非空）。</summary>
    public string? UnavailableReasonKey => _current.Unavailable;
    /// <summary>解析失败的原始细节（随 FpsNote 落库，供诊断）。</summary>
    public string? ParseError => _current.ParseError;

    /// <summary>会话开始时调用。成功后 PresentMon 在后台持续采样；失败时记录降级原因并返回 false。</summary>
    public bool Start(string? gamePath) => Start(gamePath, null);

    internal bool Start(string? gamePath, GameProcessRun? expected, CancellationToken cancellation = default)
    {
        lock (_lifecycle)
        {
            if (cancellation.IsCancellationRequested || _closing || IsAttached) return false;
            var run = new Recording();
            lock (_preview)
            {
                run.Live.SetEnabled(_monitoring);
                _current = run;
            }
            try { return StartCore(run, gamePath, expected, cancellation); }
            catch (Exception ex)
            {
                run.Stopping = true;
                run.Reason = "Str.FpsReasonNoPresentMon";
                ErrorLog.Write("session-presentmon", ex);
                try { run.Terminate(_kill); }
                catch (Exception stopError) { ErrorLog.Write("session-terminate", stopError); }
                finally { Release(run); }
                return false;
            }
        }
    }

    private bool StartCore(Recording run, string? gamePath, GameProcessRun? expected, CancellationToken cancellation)
    {
        var pm = _findPresentMon();
        if (pm is null)
        {
            run.Reason = "Str.FpsReasonNoPresentMon";
            return false;
        }
        if (cancellation.IsCancellationRequested) return false;
        Process? target;
        try { target = expected is null ? _findGameProcess(gamePath) : Process.GetProcessById(expected.Pid); }
        catch { target = null; }
        using var game = target;
        if (game is null)
        {
            run.Reason = "Str.FpsReasonNoGameProcess";
            return false;
        }
        // 目标进程退出瞬间 Id 可能取不到：没有可靠 PID 就不启动采样，绝不回退按名捕获。
        int gameId;
        try
        {
            gameId = game.Id;
            if (expected is not null && (!ProcessIdentity.MatchesPath(game, gamePath)
                || game.StartTime.ToUniversalTime().Ticks != expected.Started))
            { run.Reason = "Str.FpsReasonNoGameProcess"; return false; }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            run.Reason = "Str.FpsReasonNoGameProcess";
            return false;
        }

        if (cancellation.IsCancellationRequested) return false;
        try { run.ProcessName = game.ProcessName; }
        catch { /* Never substitute the recording name for an unreadable process identity. */ }

        // 不带 --timed：持续输出直到 Stop 终止。stdout 由后台任务持续排空，
        // 防止长会话把管道缓冲写满导致 PresentMon 阻塞。
        // game 是通过完整路径身份校验的具体进程：按 PID 捕获，与真游戏同名的改名进程不会进入采样。
        var psi = new ProcessStartInfo
        {
            FileName = pm,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (_verifyExecutable && PresentMonSampler.DetectFamily(pm) == PresentMonSampler.ArgsFamily.V1)
        {
            run.Reason = "Str.FpsReasonIncompatible";
            return false;
        }
        var qpc = _verifyExecutable && PresentMonSampler.SupportsV2Option(pm, "--qpc_time_ms");
        foreach (var arg in PresentMonSampler.BuildV2Arguments(SessionEtwName, gameId, "", useQpcTime: qpc, lightLiveMode: true))
            psi.ArgumentList.Add(arg);
        using var verified = _verifyExecutable ? TrustedCaptureTool.OpenVerified(pm) : null;
        if (cancellation.IsCancellationRequested) return false;
        var process = run.Process = _start(psi);
        if (process is null)
        {
            run.Reason = "Str.FpsReasonNoPresentMon";
            return false;
        }
        if (_readOutput is not null)
            run.ReadTask = _readOutput(process);
        else
        {
            // The OS deletes this owned scratch file when its last handle closes, including a crash.
            run.Output = new FileStream(Path.Combine(Path.GetTempPath(), "FpsTune-frames-" + Guid.NewGuid().ToString("N") + ".csv"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 65536,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            var output = run.Output;
            run.Capture = Task.Run(async () =>
            {
                try
                {
                    void Abort(string reason)
                    {
                        Volatile.Write(ref run.Aborted, reason);
                        run.Live.Clear();
                        run.Terminate(_kill);
                        if (!run.Stopping) NotifyStateChanged();
                    }
                    await CaptureOutputAsync(process.StandardOutput, output, MaxOutputBytes, MaxOutputLines,
                        () => Abort("Str.FpsReasonLimit"), ms => ObserveFrame(run, ms),
                        () => Abort("Str.CaptureAmbiguousSwapChain"), gameId, run.Admit,
                        () => Abort("Str.FpsReasonNoDisplay")).ConfigureAwait(false);
                }
                catch
                {
                    run.Reason = "Str.FpsReasonParseFailed";
                    run.ParseError = "capture-output";
                    run.Terminate(_kill);
                    throw;
                }
            });
            run.Errors = Task.Run(() => DrainErrorsAsync(run, process));
        }
        return true;
    }

    /// <summary>会话结束时调用：终止 PresentMon 并解析全程帧时间。未启动过返回 null。</summary>
    public SessionFpsStats? Stop() => Stop(parse: true);

    internal SessionFpsStats? Stop(bool parse)
    {
        Recording run;
        lock (_lifecycle)
        {
            if (_closing) return null;
            _closing = true;
            run = _current;
            run.Freeze();
            SetLiveMonitoring(false);
        }
        try { return run.Process is null ? null : Finish(run, parse); }
        finally
        {
            try { Release(run); }
            finally { lock (_lifecycle) _closing = false; }
        }
    }

    private static void Release(Recording run)
    {
        var process = run.Process;
        run.Process = null;
        try { process?.Dispose(); }
        finally
        {
            CleanupOutput(run.Output, run.Capture);
            run.Output = null;
            // A cancelled recording can leave a pipe task settling after its process exits.
            ObserveFailure(run.Capture);
            ObserveFailure(run.Errors);
            ObserveFailure(run.ReadTask);
            run.Capture = run.Errors = null;
            run.ReadTask = null;
        }

        static void ObserveFailure(Task? task)
        {
            if (task is not null && !task.IsCompletedSuccessfully)
                _ = task.ContinueWith(done => _ = done.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private SessionFpsStats? Finish(Recording run, bool parse)
    {
        var readTask = run.ReadTask;
        var capture = run.Capture;
        var errors = run.Errors;
        var file = run.Output;
        FrameParseResult parsed;
        try
        {
            run.Terminate(_kill);
            if (!parse) return null;
            if (readTask is not null)
                parsed = FrameTimeStats.Parse(readTask.Wait(TimeSpan.FromSeconds(10)) ? readTask.Result : []);
            else if (capture is not null && file is not null
                && Task.WhenAll(capture, (Task?)errors ?? Task.CompletedTask).Wait(TimeSpan.FromSeconds(10)))
            {
                file.Position = 0;
                using var reader = new StreamReader(file, leaveOpen: true);
                parsed = Volatile.Read(ref run.Aborted) is not null ? FrameTimeStats.Parse([]) : FrameTimeStats.Parse(Lines(reader));
            }
            else
                parsed = FrameTimeStats.Parse([]);
        }
        catch
        {
            parsed = FrameTimeStats.Parse([]);
        }

        if (Volatile.Read(ref run.Aborted) is { } reason)
        {
            run.ParseError = reason switch
            {
                "Str.FpsReasonLimit" => "output-limit",
                "Str.FpsReasonNoDisplay" => "no-display-evidence",
                _ => "ambiguous-swap-chain"
            };
            return null;
        }
        if (parsed.Frame is null)
        {
            run.Reason = (errors is { IsCompletedSuccessfully: true } ? errors.Result : null) switch
            {
                CaptureGuidance.NoPermission => "Str.FpsReasonNoPermission",
                CaptureGuidance.EventsLost => "Str.FpsReasonEventsLost",
                _ => "Str.FpsReasonParseFailed",
            };
            run.ParseError ??= parsed.Error switch
            {
                FrameParseError.TooFewFrames => $"frames={parsed.FrameCount}",
                FrameParseError.UnknownColumns => "header=" + string.Join(";", parsed.Header),
                FrameParseError.TooFewLines => "lines<2",
                _ => parsed.Error?.ToString() ?? "unknown",
            };
            return null;
        }
        var frame = parsed.Frame;
        return new SessionFpsStats(frame.Samples, frame.AvgFps, frame.P1Low, frame.P99Ms, frame.Stutters);
    }

    internal static async Task CaptureOutputAsync(TextReader input, Stream output, long maxBytes, int maxLines,
        Action limitReached, Action<double>? frameReceived = null, Action? ambiguous = null, int? targetPid = null,
        Func<double?, bool>? admit = null, Action? noDisplay = null)
    {
        // Keep only round-trip frame times. A rejected row never reaches the HUD or the recording.
        using var writer = new StreamWriter(output, new UTF8Encoding(false), 65536, leaveOpen: true) { NewLine = "\n" };
        long bytes = 0;
        var lines = 0;
        var error = await LiveFrameStream.ReadAsync(input, WriteFrame, () => Write("FrameTime"), targetPid, admit)
            .ConfigureAwait(false);
        if (error == FrameParseError.TooManyFrames) limitReached();
        else if (error == FrameParseError.AmbiguousSwapChain && ambiguous is not null) ambiguous();
        else if (error == FrameParseError.NoDisplayEvidence && noDisplay is not null) noDisplay();
        else if (error.HasValue) throw new InvalidDataException($"Invalid PresentMon frame stream: {error}.");

        bool WriteFrame(double ms)
        {
            if (!Write(ms.ToString("R", CultureInfo.InvariantCulture))) return false;
            frameReceived?.Invoke(ms);
            return true;
        }

        bool Write(string value)
        {
            if (lines >= maxLines || bytes + value.Length + 1 > maxBytes) return false;
            writer.WriteLine(value);
            bytes += value.Length + 1;
            lines++;
            return true;
        }
    }

    private static IEnumerable<string> Lines(TextReader reader)
    {
        while (reader.ReadLine() is { } line) yield return line;
    }

    private async Task<string?> DrainErrorsAsync(Recording run, Process process)
    {
        var permissionDenied = false;
        long lostEvents = 0;
        void ClassifyLine(string message)
        {
            var hadPermission = permissionDenied;
            var hadLoss = lostEvents > 0;
            permissionDenied |= PresentMonSampler.HasPermissionError(message);
            lostEvents = Math.Max(lostEvents, PresentMonSampler.MaxLostEvents([message]));
            if (permissionDenied && !hadPermission && !run.Stopping)
            {
                Volatile.Write(ref run.Reason, "Str.FpsReasonNoPermission");
                NotifyStateChanged();
            }
            else if (lostEvents > 0 && !hadLoss && !permissionDenied && Volatile.Read(ref run.FrameCount) == 0 && !run.Stopping)
            {
                Volatile.Write(ref run.Reason, "Str.FpsReasonEventsLost");
                NotifyStateChanged();
            }
        }
        await LiveFrameStream.ReadDiagnosticsAsync(process.StandardError, ClassifyLine).ConfigureAwait(false);
        var reason = permissionDenied ? CaptureGuidance.NoPermission : lostEvents > 0 ? CaptureGuidance.EventsLost : null;
        // Surface unexpected early PresentMon exit live so the HUD does not stay stuck on "waiting for frames".
        if (!run.Stopping && Volatile.Read(ref run.FrameCount) == 0)
        {
            var key = reason switch
            {
                CaptureGuidance.NoPermission => "Str.FpsReasonNoPermission",
                CaptureGuidance.EventsLost => "Str.FpsReasonEventsLost",
                _ => "Str.FpsReasonParseFailed",
            };
            if (Volatile.Read(ref run.Reason) != key)
            {
                Volatile.Write(ref run.Reason, key);
                NotifyStateChanged();
            }
        }
        return reason;
    }

    private static void CleanupOutput(FileStream? file, Task? capture)
    {
        if (file is null) return;
        if (capture is { IsCompleted: false })
        {
            _ = capture.ContinueWith(_ => CleanupOutput(file, null), TaskScheduler.Default);
            return;
        }
        try { file.Dispose(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
