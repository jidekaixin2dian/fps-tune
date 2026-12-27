using System.Diagnostics;
using System.IO;
using System.Text;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>仅消费统一会话快照；绑定须与同一会话内的可执行文件完整路径相符。</summary>
public sealed class AutoProfileService : IDisposable, IAsyncDisposable
{
    private bool _started;
    internal string? SwitchedPath { get; private set; }
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lifetimeGate = new();
    private readonly ProcessEdgeTracker _edgeTracker = new();
    private readonly Dictionary<string, string> _probeErrors = new(StringComparer.OrdinalIgnoreCase);
    private string? _bindingSignature;
    private bool _needsBaseline = true;
    private int _polling;
    private int _disposed;
    private int _activePolls;
    private int _activeApplications;
    private TaskCompletionSource<object?>? _pollsDrained;
    private Task? _disposeTask;

    public void Start()
    {
        lock (_lifetimeGate) _started = _disposed == 0;
    }

    internal Task ProcessAsync(SessionFrame frame)
    {
        SwitchedPath = null;
        if (!_started || Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _polling, 1) != 0)
            return Task.CompletedTask;

        lock (_lifetimeGate)
        {
            if (_disposed != 0 || _stop.IsCancellationRequested)
            {
                Volatile.Write(ref _polling, 0);
                return Task.CompletedTask;
            }

            if (_activePolls++ == 0)
                _pollsDrained = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

            // 在生命周期锁内启动 async 方法：Dispose 若先取得锁，绝不会在其后启动新的轮询。
            return RunPollAsync(frame);
        }
    }

    private async Task RunPollAsync(SessionFrame frame)
    {
        try
        {
            await PollAsync(frame, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            TryAudit(
                new AutoProfileEvent(DateTime.Now, AutoProfileActivityStore.KindFailed, "", null,
                    Str.T("Str.AutoBindingPoll", SafeError(ex))),
                Str.T("Str.AutoBindingPoll", SafeError(ex)));
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
            lock (_lifetimeGate)
            {
                if (--_activePolls == 0)
                {
                    _pollsDrained?.TrySetResult(null);
                    _pollsDrained = null;
                }
            }
        }
    }

    private async Task PollAsync(SessionFrame frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = SettingsService.Current;
        if (frame.Paused || !settings.AutoProfileEnabled)
        {
            _edgeTracker.Reset();
            _probeErrors.Clear();
            _bindingSignature = null;
            _needsBaseline = true;
            return;
        }

        // 即使绑定被停用也继续观察其进程名：这样停用/重新启用时，正在运行的进程
        // 不会被误判成新的启动边沿。
        var configured = settings.AutoProfileBindings?
            .Where(x => x is not null)
            .Select(x => x.Clone())
            .Where(x => AutoProfileBinding.NormalizeProcessName(x.ProcessName).Length > 0)
            .GroupBy(x => AutoProfileBinding.NormalizeProcessName(x.ProcessName), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Key.Length > 0)
            .Select(g =>
            {
                // 重复绑定不重复轮询/应用；若首条被停用，优先使用同名的启用条目。
                var binding = g.FirstOrDefault(x => x.Enabled && !string.IsNullOrWhiteSpace(x.ProfileName))
                    ?? g.First();
                binding.ProcessName = g.Key;
                return binding;
            })
            .ToList() ?? new List<AutoProfileBinding>();

        if (configured.Count == 0)
        {
            _edgeTracker.Reset();
            _probeErrors.Clear();
            _bindingSignature = null;
            _needsBaseline = true;
            return;
        }

        AutoProfileActivityStore.NoteScan();

        var activeBindings = configured
            .Where(x => x.Enabled && !string.IsNullOrWhiteSpace(x.ProfileName))
            .ToDictionary(x => x.ProcessName, StringComparer.OrdinalIgnoreCase);
        var states = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        foreach (var binding in configured)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (states.ContainsKey(binding.ProcessName))
                continue;

            var matches = string.Equals(binding.ProcessName, Path.GetFileNameWithoutExtension(binding.ExePath), StringComparison.OrdinalIgnoreCase);
            var probe = matches ? frame.Observe(binding.ExePath) : new GameProcessObservation(null, false);
            states[binding.ProcessName] = probe.Reliable ? probe.Run is not null : null;
            if (!probe.Reliable)
            {
                var error = Str.T("Str.GuardUnknown");
                if (!_probeErrors.TryGetValue(binding.ProcessName, out var previous)
                    || !string.Equals(previous, error, StringComparison.Ordinal))
                {
                    var profile = activeBindings.TryGetValue(binding.ProcessName, out var active)
                        ? active.ProfileName
                        : null;
                    var detail = Str.T("Str.AutoBindingProbe", binding.ProcessName, error);
                    TryAudit(new AutoProfileEvent(
                        DateTime.Now, AutoProfileActivityStore.KindFailed, binding.ProcessName, profile, detail), detail);
                }
                _probeErrors[binding.ProcessName] = error;
            }
            else
            {
                _probeErrors.Remove(binding.ProcessName);
            }
        }

        var signature = string.Join("\u001f", configured
            .Select(x => $"{x.ProcessName}\u001e{x.Enabled}\u001e{x.ProfileName}\u001e{x.ExePath}")
            .OrderBy(x => x, StringComparer.Ordinal));
        var configurationChanged = _needsBaseline
            || !string.Equals(_bindingSignature, signature, StringComparison.Ordinal);
        _bindingSignature = signature;
        _needsBaseline = false;
        if (configurationChanged)
        {
            // 服务首次观察、全局开关恢复、添加/停用/修改绑定都只建立基线；
            // 只有之后观测到 false → true 才算真实启动边沿。
            _edgeTracker.Observe(states);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        foreach (var processName in _edgeTracker.Update(states))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (activeBindings.TryGetValue(processName, out var binding))
            {
                // 切换留待本轮写入完成后由 UI 线程处理，使用已核对的完整路径。
                SwitchedPath = binding.ExePath;
                var applyTask = StartBinding(binding, cancellationToken);
                if (applyTask is null)
                    return;
                try
                {
                    await applyTask.ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeApplications);
                }
            }
            else
            {
                TryAudit(new AutoProfileEvent(
                    DateTime.Now, AutoProfileActivityStore.KindSkipped, processName, null,
                    Str.T("Str.AutoBindingInactive")));
            }
        }
    }

    private static string SafeError(Exception ex)
        => string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : PrivacyScrub.Sanitize(ex.Message);

    internal bool TryAudit(AutoProfileEvent e, string? logMessage = null)
    {
        lock (_lifetimeGate)
        {
            if (_disposed != 0 || _stop.IsCancellationRequested)
                return false;

            AutoProfileActivityStore.Append(e);
            if (!string.IsNullOrWhiteSpace(logMessage))
                Record(logMessage);
            return true;
        }
    }

    private Task? StartBinding(AutoProfileBinding binding, CancellationToken cancellationToken)
    {
        lock (_lifetimeGate)
        {
            if (_disposed != 0 || cancellationToken.IsCancellationRequested)
                return null;

            // 匹配审计与 ApplyBindingAsync 的启动处于同一生命周期临界区；
            // Dispose 若先取得锁，绝不会在退出后再产生新的应用或审计。
            AutoProfileActivityStore.Append(new AutoProfileEvent(
                DateTime.Now, AutoProfileActivityStore.KindMatch, binding.ProcessName, binding.ProfileName,
                Str.T("Str.AutoBindingMatched")));
            Interlocked.Increment(ref _activeApplications);
            try
            {
                // async 方法会同步执行到第一个 await，因此底层应用若开始，必在线程释放生命周期锁前开始。
                return ApplyBindingAsync(binding, cancellationToken);
            }
            catch
            {
                Interlocked.Decrement(ref _activeApplications);
                throw;
            }
        }
    }

    private async Task ApplyBindingAsync(
        AutoProfileBinding binding, CancellationToken cancellationToken)
    {
        void Notify(string kind, string title, string message)
        {
            if (!TryAudit(
                    new AutoProfileEvent(DateTime.Now, kind, binding.ProcessName, binding.ProfileName, message),
                    Str.T("Str.AutoBindingLog", title, message)))
                return;

            try
            {
                TrayService.NotifyComplete(Str.T("Str.AuditRowDetail", Str.T("Str.AppName"), title), message);
            }
            catch (Exception ex)
            {
                // The tray path is best-effort and must not keep the lifetime
                // gate held while it marshals to the UI dispatcher.
                TryAudit(new AutoProfileEvent(
                    DateTime.Now, AutoProfileActivityStore.KindFailed, binding.ProcessName, binding.ProfileName,
                    Str.T("Str.AutoBindingNotify", SafeError(ex))), Str.T("Str.AutoBindingNotify", SafeError(ex)));
            }
        }

        try
        {
            if (!ProfileStore.TryLoad(out var profiles, out var loadError))
            {
                Notify(AutoProfileActivityStore.KindFailed, Str.T("Str.AutoBindingFailure"), Str.T("Str.AutoBindingRead", loadError));
                return;
            }

            var profile = profiles.FirstOrDefault(x => x is not null
                && string.Equals(x.Name, binding.ProfileName, StringComparison.OrdinalIgnoreCase));
            if (profile is null)
            {
                Notify(AutoProfileActivityStore.KindSkipped, Str.T("Str.AutoBindingSkip"),
                    Str.T("Str.AutoBindingMissing", binding.ProfileName));
                return;
            }

            var catalog = OptimizationCatalog.Items.ToDictionary(x => x.Id, StringComparer.Ordinal);
            var rawIds = (profile.Ids ?? Array.Empty<string>()).ToArray();
            var invalidIds = rawIds
                .Where(id => string.IsNullOrWhiteSpace(id) || !catalog.ContainsKey(id))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (invalidIds.Length > 0)
            {
                var invalid = string.Join(Str.T("Str.ListSeparator"),
                    invalidIds.Where(x => !string.IsNullOrWhiteSpace(x)).DefaultIfEmpty(Str.T("Str.AutoBindingEmptyId")));
                Notify(AutoProfileActivityStore.KindSkipped, Str.T("Str.AutoBindingSkip"),
                    Str.T("Str.AutoBindingInvalid", profile.Name, invalid));
                return;
            }

            if (rawIds.Any(id => catalog[id].ManualOnly))
            {
                Notify(AutoProfileActivityStore.KindSkipped, Str.T("Str.ExplicitOnlyTitle"), Str.T("Str.ExplicitOnlyProfile"));
                return;
            }

            var ids = rawIds
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (ids.Length == 0)
            {
                Notify(AutoProfileActivityStore.KindSkipped, Str.T("Str.AutoBindingSkip"),
                    Str.T("Str.AutoBindingEmpty", profile.Name));
                return;
            }

            if (ids.Any(id => catalog[id].Admin) && !AdminHelper.IsAdministrator())
            {
                Notify(AutoProfileActivityStore.KindSkipped, Str.T("Str.AutoBindingSkip"),
                    Str.T("Str.AutoBindingAdmin", profile.Name));
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var receipt = await NativeOptimizationEngine.ApplyItemsWithReceiptAsync(ids, binding.ExePath)
                .ConfigureAwait(false);
            var failed = receipt.Results.Where(r => !r.Ok && !r.Skipped).ToArray();
            if (failed.Length > 0)
            {
                var detail = string.Join(Str.T("Str.ListSeparator"), failed.Select(r => $"{r.Id} — {r.Message}"));
                Notify(AutoProfileActivityStore.KindFailed, Str.T("Str.AutoBindingFailure"),
                    Str.T("Str.AutoBindingFailedItems", profile.Name, detail));
                return;
            }

            var skipped = receipt.Results.Where(r => r.Skipped).Select(r => r.Id).ToArray();
            if (skipped.Length > 0)
            {
                Notify(AutoProfileActivityStore.KindSkipped, Str.T("Str.AutoBindingPartial"),
                    Str.T("Str.AutoBindingSkippedItems", profile.Name, skipped.Length, string.Join(Str.T("Str.ListSeparator"), skipped)));
                return;
            }

            Notify(AutoProfileActivityStore.KindApplied, Str.T("Str.AutoBindingSuccess"),
                Str.T("Str.AutoBindingApplied", binding.DisplayName, profile.Name, ids.Length));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Notify(AutoProfileActivityStore.KindFailed, Str.T("Str.AutoBindingFailure"),
                Str.T("Str.AutoBindingError", binding.ProfileName, SafeError(ex)));
        }
    }

    private static void Record(string message)
    {
        try
        {
            var dir = Path.Combine(UserDataPaths.Root, "logs");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "auto-profile.log");
            message = PrivacyScrub.Sanitize(message);
            File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}",
                new UTF8Encoding(false));
        }
        catch
        {
            Trace.WriteLine(message);
        }
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifetimeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        Task drain;
        lock (_lifetimeGate)
        {
            if (_disposed == 0)
            {
                _disposed = 1;
                _stop.Cancel();
                _edgeTracker.Reset();
                _probeErrors.Clear();
            }

            drain = _pollsDrained?.Task ?? Task.CompletedTask;
            if (Volatile.Read(ref _activeApplications) > 0)
            {
                Trace.WriteLine(
                    "AutoProfileService is draining non-cancellable operations.");
            }
        }

        // 等待当前轮询（包括不可取消的底层应用）结束，避免后台任务越过服务生命周期。
        await drain.ConfigureAwait(false);
        _stop.Dispose();
    }
}

/// <summary>纯逻辑的启动边沿状态机：只在 false → true 时返回一次。</summary>
internal sealed class ProcessEdgeTracker
{
    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _baselinePending = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Update(IReadOnlyDictionary<string, bool?> states)
    {
        var names = states.Keys
            .Select(AutoProfileBinding.NormalizeProcessName)
            .Where(x => x.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _running.RemoveWhere(x => !names.Contains(x));
        _baselinePending.RemoveWhere(x => !names.Contains(x));

        var started = new List<string>();
        foreach (var pair in states)
        {
            var name = AutoProfileBinding.NormalizeProcessName(pair.Key);
            if (name.Length == 0 || !pair.Value.HasValue)
                continue;
            if (pair.Value.Value)
            {
                if (_running.Add(name))
                {
                    if (_baselinePending.Remove(name))
                        continue;
                    started.Add(name);
                }
                else
                {
                    // Observe() 可能在进程已运行时建立了 true 基线。
                    _baselinePending.Remove(name);
                }
            }
            else
            {
                _running.Remove(name);
                _baselinePending.Remove(name);
            }
        }
        return started;
    }

    /// <summary>记录当前状态但不把当前已运行进程当作启动边沿。</summary>
    public void Observe(IReadOnlyDictionary<string, bool?> states)
    {
        var names = states.Keys
            .Select(AutoProfileBinding.NormalizeProcessName)
            .Where(x => x.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _running.RemoveWhere(x => !names.Contains(x));
        _baselinePending.RemoveWhere(x => !names.Contains(x));

        foreach (var pair in states)
        {
            var name = AutoProfileBinding.NormalizeProcessName(pair.Key);
            if (name.Length == 0)
                continue;

            _baselinePending.Add(name);
            if (pair.Value == true)
                _running.Add(name);
            else if (pair.Value == false)
                _running.Remove(name);
        }
    }

    public void Reset()
    {
        _running.Clear();
        _baselinePending.Clear();
    }
}
