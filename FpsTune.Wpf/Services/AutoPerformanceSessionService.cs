using System.Diagnostics;
using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

internal sealed record GameProcessRun(int Pid, long Started);
internal sealed record GameProcessObservation(GameProcessRun? Run, bool Reliable = true);

/// <summary>Opt-in launch/exit recording. Never stops a session it did not start.</summary>
internal sealed class AutoPerformanceSessionService : IDisposable
{
    private readonly PerformanceSessionService _session;
    private readonly Func<(bool Enabled, IReadOnlyList<string> Paths)> _options;
    private readonly Func<string, GameProcessObservation> _probe;
    private readonly Func<bool> _busy;
    internal Action? RequestUpdate { get; set; }
    private readonly Dictionary<string, GameProcessRun?> _observed = new(StringComparer.OrdinalIgnoreCase);
    private (Guid Id, string Path, GameProcessRun Run)? _owned;
    private string[] _selected = [];
    private int _generation;
    private bool _polling, _refreshPending, _disposed, _uncertain;
    internal event Action? Changed;
    internal string Status { get; private set; } = Str.T("Str.AutoRecordOff");
    internal bool IsObserving => !_disposed && _options() is { Enabled: true, Paths.Count: > 0 };
    internal string? RecordingPath => _owned is { } owned && _session.IsRunning && _session.RunId == owned.Id ? owned.Path : null;

    internal AutoPerformanceSessionService(PerformanceSessionService session,
        Func<(bool Enabled, IReadOnlyList<string> Paths)>? options = null,
        Func<string, GameProcessObservation>? probe = null, Func<bool>? busy = null)
    {
        _session = session;
        _options = options ?? (() => (SettingsService.Current.AutoRecordEnabled, SettingsService.Current.AutoRecordGames));
        _probe = probe ?? ObserveProcess;
        _busy = busy ?? (() => GamePreparationService.IsRunning);
    }
    internal static string[] NormalizePaths(IEnumerable<string>? paths) => (paths ?? []).Select(SafePath).OfType<string>()
        .Distinct(StringComparer.OrdinalIgnoreCase).Take(32).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    private static string? SafePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl)
            || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        try { return Path.GetFullPath(path); } catch (ArgumentException) { return null; } catch (NotSupportedException) { return null; }
    }

    internal void ApplySettings()
    {
        if (_disposed) return;
        _generation++;
        if (RequestUpdate is { } request) { request(); return; }
        _refreshPending = true;
        if (!_polling) _ = PollAsync();
    }
    // 上一局先停录并保存，再还原会话内的临时改动。手动启动的录制绝不接管。
    internal async Task RetireAsync(SessionFrame frame)
    {
        if (_disposed) return;
        try { await RetireOwnedAsync(frame); }
        catch (Exception ex) { SetStatus(Str.T("Str.AutoRecordFailed", PrivacyScrub.Sanitize(ex.Message))); }
    }

    private async Task RetireOwnedAsync(SessionFrame frame)
    {
        if (frame.Paused)
        {
            _selected = [];
            _observed.Clear();
            await SaveOwnedAsync();
            SetStatus(Str.T("Str.GuardPaused"));
            return;
        }
        if (_owned is not { } active) return;
        var options = _options();
        var observation = frame.Observe(active.Path);
        if (!options.Enabled || !NormalizePaths(options.Paths).Contains(active.Path, StringComparer.OrdinalIgnoreCase)
            || observation.Reliable && observation.Run != active.Run) await SaveOwnedAsync();
    }

    internal async Task PollAsync(SessionFrame? frame = null)
    {
        if (_disposed || _polling) return;
        _polling = true; _refreshPending = false;
        var generation = _generation;
        try
        {
            var options = _options();
            var paths = options.Enabled ? NormalizePaths(options.Paths) : [];
            if (_owned is { } owned && (!_session.IsRunning || _session.RunId != owned.Id))
            { _owned = null; SetStatus(Str.T("Str.AutoRecordWaiting")); }
            if (!_selected.SequenceEqual(paths, StringComparer.OrdinalIgnoreCase))
            {
                // 只遗忘取消勾选的路径。保留其他游戏的录制归属、未知状态和忙时延后的启动边沿。
                // 新勾选的游戏首次可靠观察仍只建立基线，不接管已经启动的进程。
                if (_owned is { } selected && !paths.Contains(selected.Path, StringComparer.OrdinalIgnoreCase))
                    await SaveOwnedAsync();
                if (_disposed || generation != _generation) return;
                foreach (var removed in _selected.Except(paths, StringComparer.OrdinalIgnoreCase))
                    _observed.Remove(removed);
                _selected = paths;
                if (_owned is null)
                {
                    _uncertain = false;
                    if (paths.Length != 0) SetStatus(Str.T("Str.AutoRecordWaiting"));
                }
            }
            if (!options.Enabled || paths.Length == 0)
            {
                SetStatus(Str.T(options.Enabled ? "Str.AutoRecordSelectGames" : "Str.AutoRecordOff"));
                return;
            }
            var observations = frame is null
                ? await Task.Run(() => paths.ToDictionary(p => p, _probe, StringComparer.OrdinalIgnoreCase))
                : paths.ToDictionary(p => p, frame.Observe, StringComparer.OrdinalIgnoreCase);
            if (_disposed || generation != _generation) return;
            if (_owned is { } active && observations.TryGetValue(active.Path, out var current)
                && current.Reliable && current.Run != active.Run)
                await SaveOwnedAsync();
            if (_disposed || generation != _generation) return;
            var uncertain = observations.Values.Any(o => !o.Reliable);
            if (uncertain) SetStatus(Str.T("Str.AutoRecordUnknown"));
            else if (_uncertain) SetStatus(_owned is { } monitoring ? Str.T("Str.AutoRecordRunning", GamePathService.LabelFor(monitoring.Path)) : Str.T("Str.AutoRecordWaiting"));
            _uncertain = uncertain;
            foreach (var path in paths)
            {
                var observation = observations[path];
                if (!observation.Reliable) continue; // Unknown is not an exit or a new launch.
                var known = _observed.TryGetValue(path, out var before);
                var launchEdge = known && observation.Run is not null && observation.Run != before;
                if (launchEdge && (_session.IsRunning || _session.IsStopping || _busy()))
                {
                    // 忙（如开局准备/实验运行中）时不消费启动边沿：保留旧观察，
                    // 待忙完后的轮询再启动录制，避免自动准备与自动录制互斥时漏录整局。
                    SetStatus(Str.T("Str.AutoRecordBusy"));
                    continue;
                }
                _observed[path] = observation.Run;
                if (!known || observation.Run is null || observation.Run == before) continue;
                var name = Path.GetFileNameWithoutExtension(path);
                name = name[..Math.Min(name.Length, 30)];
                if (_session.StartForGame($"{name} · {Str.T("Str.AutoRecordName")} {DateTime.Now:MM-dd HH-mm}", path, observation.Run))
                {
                    _owned = (_session.RunId, path, observation.Run);
                    SetStatus(Str.T("Str.AutoRecordRunning", GamePathService.LabelFor(path)));
                    if (RequestUpdate is not null)
                        TrayService.NotifyImportant(Str.T("Str.AutoRecordTitle"), Status);
                }
                else SetStatus(Str.T("Str.AutoRecordRejected"));
            }
        }
        catch (Exception ex)
        {
            SetStatus(Str.T("Str.AutoRecordFailed", PrivacyScrub.Sanitize(ex.Message)));
        }
        finally
        {
            _polling = false;
            if (_refreshPending && !_disposed) _ = PollAsync();
        }
    }
    private async Task SaveOwnedAsync()
    {
        if (_owned is not { } owned) return;
        _owned = null;
        if (!_session.IsRunning || _session.RunId != owned.Id) return;
        var saved = await _session.StopAsync(save: true);
        if (saved is not null)
        {
            SetStatus(Str.T("Str.AutoRecordSaved", saved.Name));
            var summary = BuildSummary(saved);
            if (summary is not null)
                TrayService.NotifyComplete(summary.Value.Title, summary.Value.Message);
        }
        else SetStatus(Str.T("Str.AutoRecordNoSave"));
    }

    /// <summary>本局性能小结（平均 FPS / 1% Low / 卡顿 / 时长）；无可靠 FPS 数据返回 null。</summary>
    internal static (string Title, string Message)? BuildSummary(PerformanceSession? saved)
    {
        if (saved?.Fps is not { } fps || fps.Samples <= 0) return null;
        var minutes = Math.Max(0.0, ((saved.EndedAt ?? DateTime.Now) - saved.StartedAt).TotalMinutes);
        return (Str.T("Str.AutoRecordSummaryTitle"),
            Str.T("Str.AutoRecordSummary", saved.Name, fps.AvgFps, fps.P1Low, fps.Stutters, minutes));
    }
    private void SetStatus(string text)
    {
        if (Status == text) return;
        Status = text;
        SessionNotifications.Publish(Changed, "auto-record-observer");
    }
    public void Dispose() { _disposed = true; _generation++; }

    internal static GameProcessObservation ObserveProcess(string path)
    {
        Process[]? processes = null;
        try
        {
            processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path));
            var uncertain = false;
            var matches = new List<GameProcessRun>();
            using var own = Process.GetCurrentProcess();
            foreach (var process in processes)
            {
                try
                {
                    if (process.SessionId != own.SessionId) continue;
                    if (ProcessIdentity.ReadInstance(process.Id) is not { } instance)
                    { if (!process.HasExited) uncertain = true; continue; }
                    if (instance.Session == own.SessionId && instance.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
                        matches.Add(new(process.Id, instance.Started));
                }
                catch { uncertain = true; }
            }
            return matches.Count > 0 ? new(matches.OrderBy(r => r.Started).ThenBy(r => r.Pid).First()) : new(null, !uncertain);
        }
        catch { return new(null, false); }
        finally { if (processes is not null) foreach (var process in processes) process.Dispose(); }
    }
}
