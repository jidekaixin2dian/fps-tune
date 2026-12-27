using System.Threading;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>全屏方案守护状态（界面只读展示）。DisplayName 是友好名，不暴露显示器设备身份。</summary>
public sealed record FullscreenPresetStatus(bool Enabled, string? ProcessName, string? ActivePreset, string? DisplayName);

/// <summary>
/// 全屏自动切换画面方案（opt-in，默认关闭）。
///
/// 语义：当前台窗口真正进入全屏（无边框或独占），把选定方案套到**窗口所在那块屏**；
/// 退出全屏即还原。与 <see cref="ForegroundFilterWatcher"/> 互斥——两个都开时本守护生效，
/// 进程规则暂停（见 <see cref="SuppressesForegroundRules"/>）。
///
/// 线程：由会话编排器驱动，Interlocked 防重入；系统写入全部在工作线程，
/// UI 通知由调用方自行切 Dispatcher。所有写入复用 IccFilterService / TransientGamma
/// 的备份、读回验证与 SystemMutationGate 跨进程互斥。
/// </summary>
internal sealed class FullscreenPresetWatcher : IDisposable
{
    internal const string ChannelGamma = "gamma";
    internal const string ChannelIcc = "icc";

    [ThreadStatic] private static bool _useFullscreenIccBackups;

    /// <summary>采样间隔。判定靠去抖兜，不靠拉长间隔。</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>测试注入：替换真实 Win32 探针。</summary>
    internal static Func<IForegroundProbe>? ProbeFactory;

    /// <summary>套方案失败后的重试退避（测试可缩短）。</summary>
    internal static TimeSpan RetryBackoff = TimeSpan.FromSeconds(10);

    private readonly FullscreenDetector _detector;
    private readonly FullscreenDebouncer _debouncer;
    internal Action? RequestUpdate { get; set; }
    private int _reset;
    internal bool Applied { get { lock (_gate) return _applied; } }
    private readonly object _gate = new();

    private bool _applied;
    private FullscreenPending? _pending;
    private string? _appliedIdentity;
    private IccFilterPreset? _appliedPreset;
    private string? _appliedChannel;
    private string? _activeProcess;
    private string? _lastIdentity;
    private DateTime _nextEngageAt;
    private int _polling;
    private int _disposed;

    internal FullscreenPresetWatcher(IForegroundProbe? probe = null, FullscreenDebouncer? debouncer = null)
    {
        _detector = new FullscreenDetector(probe ?? ProbeFactory?.Invoke() ?? new Win32ForegroundProbe());
        _debouncer = debouncer ?? new FullscreenDebouncer();
    }

    /// <summary>两个守护都开时以全屏方案为准，进程规则暂停（拍板结论，不做优先级链）。</summary>
    internal static bool SuppressesForegroundRules => SettingsService.Current.FullscreenPresetEnabled;

    internal void ApplySettings()
    {
        Interlocked.Exchange(ref _reset, 1);
        if (RequestUpdate is { } request) request();
        else Poll();
    }

    internal FullscreenPresetStatus Status
    {
        get
        {
            string? process, presetLabel, identity;
            lock (_gate)
            {
                process = _activeProcess;
                presetLabel = _applied && _appliedPreset is { } preset ? PresetLabel(preset) : null;
                identity = _appliedIdentity;
            }
            // 友好名解析要枚举显示拓扑，放在锁外，别让界面读状态时卡住轮询线程。
            return new(SettingsService.Current.FullscreenPresetEnabled, process, presetLabel,
                identity is null ? null : DisplayLabel(identity));
        }
    }

    internal void Poll(bool suspend = false)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _polling, 1) != 0) return;
        try
        {
            if (Interlocked.Exchange(ref _reset, 0) != 0)
            {
                _nextEngageAt = DateTime.MinValue;
                _debouncer.Reset();
                Disengage(Str.T("Str.FullscreenReasonRetarget"));
            }
            var settings = SettingsService.Current;
            if (suspend || !settings.FullscreenPresetEnabled)
            {
                _debouncer.Reset();
                Disengage(Str.T("Str.FullscreenReasonOff"));
                if (DateTime.UtcNow >= _nextEngageAt && FullscreenPendingStore.HasPending() && !RestoreOnStartup())
                    _nextEngageAt = DateTime.UtcNow.Add(RetryBackoff);
                return;
            }

            if (ParsePreset(settings.FullscreenPresetName) is not { } preset)
            {
                Disengage(Str.T("Str.FullscreenReasonNoPreset"));
                return;
            }

            var state = _detector.Evaluate(out var identity, out var processName);
            lock (_gate)
            {
                _activeProcess = processName;
                if (identity is not null) _lastIdentity = identity;
            }

            // 只对已知游戏生效：非游戏全屏（视频、浏览器）按「不是全屏」处理，
            // 这样已生效的方案会被还原，符合用户预期。
            if (state != ForegroundScreenState.Unknown && settings.FullscreenPresetOnlyForGames
                && !GamePathService.IsKnownGameExecutable(processName ?? string.Empty))
                state = ForegroundScreenState.NotFullscreen;

            if (!_debouncer.Update(state, DateTime.UtcNow))
            {
                // Engage 只在翻转 tick 被调用的旧写法，失败一次（去抖已提交但没套上）就再也不会重试。
                // 已判定全屏但尚未生效时按退避重试；Engage 对同目标幂等，成功后这里不再触发。
                if (_debouncer.Committed && state is (ForegroundScreenState.FullscreenBorderless or ForegroundScreenState.FullscreenExclusive) && DateTime.UtcNow >= _nextEngageAt)
                    Engage(settings, preset, identity);
                return;
            }

            if (_debouncer.Committed) Engage(settings, preset, identity);
            else Disengage(Str.T("Str.FullscreenReasonLeave"));
        }
        catch (Exception ex)
        {
            _nextEngageAt = DateTime.UtcNow.Add(RetryBackoff);
            Record(AutoProfileActivityStore.KindFailed,
                Str.T("Str.FullscreenFailed", PrivacyScrub.Sanitize(ex.Message)));
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }

    private void Engage(AppSettings settings, IccFilterPreset preset, string? identity)
    {
        var channel = NormalizeChannel(settings.FullscreenPresetChannel);
        var target = identity ?? _lastIdentity;
        if (target is null)
            throw new InvalidOperationException(Str.T("Str.DisplayDisconnected"));

        lock (_gate)
        {
            if (_applied && _appliedIdentity == target && _appliedPreset == preset && _appliedChannel == channel)
                return;
        }
        using var gate = SystemMutationGate.Acquire();
        if (!SettingsService.Current.FullscreenPresetEnabled || Volatile.Read(ref _disposed) != 0) return;
        // 换屏 / 换方案 / 换通道：先把上一次的改动还原干净再重来。
        if (!Disengage(Str.T("Str.FullscreenReasonRetarget"))) return;

        // 还原失败留下的孤儿凭证（_applied 已清但 pending 还在）必须先消化掉：
        // 否则下面的 Apply 会把含真正原始 ramp 的凭证覆盖掉，用户桌面回不去。
        if (!_applied && FullscreenPendingStore.Load() is { } orphan)
        {
            if (orphan.Owner?.OtherInstanceAlive == true) throw new InvalidOperationException(Str.T("Str.GuardOtherOwner"));
            RestoreChannel(orphan);
            FullscreenPendingStore.Delete();
            Record(AutoProfileActivityStore.KindInfo, Str.T("Str.FullscreenRestored", Str.T("Str.FullscreenReasonRetarget")));
        }

        // 等独立程序滤镜还原桌面基线，再抓取全屏方案自己的快照。
        PerAppFilterExecution.RestoreOnStartup();
        FullscreenPending pending;
        if (channel == ChannelGamma)
        {
            pending = TransientGamma.Apply(target, preset);
        }
        else
        {
            pending = new FullscreenPending(FullscreenPendingStore.CurrentVersion, target, ChannelIcc, preset.ToString(),
                DateTime.Now, Owner: FilterRecoveryOwner.Current);
            FullscreenPendingStore.Save(pending);
            WithIccBackup(pending, () => IccFilterService.Apply(preset, target));
            pending = pending with { IccReceipt = true };
        }

        lock (_gate)
        {
            _applied = true;
            _pending = pending;
            _appliedIdentity = target;
            _appliedPreset = preset;
            _appliedChannel = channel;
        }
        Record(AutoProfileActivityStore.KindApplied,
            Str.T("Str.FullscreenApplied", PresetLabel(preset), DisplayLabel(target)));
        // 在飞兜底：Poll 入口的 _disposed 检查早已过去、写屏刚刚完成——立刻还原，
        // 别把全屏方案留在已退出的状态下（只能等下次启动的 RestoreOnStartup）。
        if (Volatile.Read(ref _disposed) != 0)
            Disengage(Str.T("Str.FullscreenReasonExit"));
    }

    private bool Disengage(string reason)
    {
        lock (_gate) { if (!_applied) return true; }
        try
        {
            using var gate = SystemMutationGate.Acquire();
            FullscreenPending? pending;
            lock (_gate)
            {
                if (!_applied) return true;
                pending = _pending;
                _applied = false;
                _pending = null;
                _appliedIdentity = null;
                _appliedPreset = null;
                _appliedChannel = null;
            }
            if (pending is null) return true;
            var saved = FullscreenPendingStore.Load();
            if (saved is null || saved.Owner?.OtherInstanceAlive == true
                || (saved with { Original = pending.Original, Expected = pending.Expected }) != pending
                || !saved.Original.AsSpan().SequenceEqual(pending.Original)
                || !saved.Expected.AsSpan().SequenceEqual(pending.Expected))
                throw new InvalidOperationException(Str.T("Str.GuardOtherOwner"));

            var restored = RestoreChannel(saved);
            // 调用没抛异常 = 已还原或本来就没有可还原的改动，凭证可以清掉；
            // 抛异常（漂移/显示器变化/HDR）时保留凭证，交给下次启动或用户手动处理。
            FullscreenPendingStore.Delete();
            Record(AutoProfileActivityStore.KindInfo, restored
                ? Str.T("Str.FullscreenRestored", reason)
                : Str.T("Str.FullscreenRestoreNothing", reason));
            return true;
        }
        catch (Exception ex)
        {
            _nextEngageAt = DateTime.UtcNow.Add(RetryBackoff);
            Record(AutoProfileActivityStore.KindFailed,
                Str.T("Str.FullscreenRestoreFailed", reason + " " + PrivacyScrub.Sanitize(ex.Message)));
            return false;
        }
    }

    /// <summary>启动兜底：凭证存在就说明上次没还原干净。</summary>
    internal static bool RestoreOnStartup(bool throwOnFailure = false, bool skipLiveOwner = false)
    {
        try
        {
            if (!FullscreenPendingStore.HasPending()) return false;
            using var gate = SystemMutationGate.Acquire();
            var pending = FullscreenPendingStore.Load();
            if (pending is null) return false;
            if (pending.Owner?.OtherInstanceAlive == true || skipLiveOwner && pending.Owner?.IsAlive() == true) return false;
            RestoreChannel(pending);
            FullscreenPendingStore.Delete();
            Record(AutoProfileActivityStore.KindInfo, Str.T("Str.FullscreenStartupRestored"));
            return true;
        }
        catch (Exception ex)
        {
            Record(AutoProfileActivityStore.KindFailed,
                Str.T("Str.FullscreenStartupRestoreFailed", PrivacyScrub.Sanitize(ex.Message)));
            if (throwOnFailure) throw;
            return false;
        }
    }

    internal static string NormalizeChannel(string? channel)
        => string.Equals(channel, ChannelIcc, StringComparison.OrdinalIgnoreCase) ? ChannelIcc : ChannelGamma;

    internal static IccFilterPreset? ParsePreset(string? name)
        => Enum.TryParse<IccFilterPreset>(name ?? string.Empty, ignoreCase: false, out var preset) ? preset : null;

    internal static string PresetLabel(IccFilterPreset preset) => ScreenColorSettings.TitleFor(preset);

    internal static string IccBackupDirectory(string directory)
        => _useFullscreenIccBackups ? System.IO.Path.Combine(directory, "fullscreen") : directory;
    internal static bool UsesScopedIccBackups => _useFullscreenIccBackups;

    private static T WithIccBackup<T>(FullscreenPending pending, Func<T> action)
    {
        var previous = _useFullscreenIccBackups;
        _useFullscreenIccBackups = pending.Version == FullscreenPendingStore.CurrentVersion;
        try
        {
            return FilterWriteGuard.Automatic(action, (channel, owned) =>
            {
                if (channel != FilterChannel.Icc || FullscreenPendingStore.Load() != pending)
                    throw new InvalidOperationException(Str.T("Str.GuardOtherOwner"));
                pending = pending with { IccReceipt = owned };
                FullscreenPendingStore.Save(pending);
            });
        }
        finally { _useFullscreenIccBackups = previous; }
    }

    private static bool RestoreChannel(FullscreenPending pending)
    {
        if (PerAppFilterExecution.Owns(pending.Identity))
            throw new InvalidOperationException(Str.T("Str.GuardFilterOwned"));
        if (pending.Channel == ChannelGamma) return TransientGamma.Restore(pending);
        var restored = WithIccBackup(pending, () => IccFilterService.Restore(pending.Identity));
        if (!restored && pending.IccReceipt) throw new InvalidOperationException(Str.T("Str.ColorBackupInvalid"));
        return restored;
    }

    private static string DisplayLabel(string identity)
    {
        try
        {
            var display = DisplayTopology.Require(identity);
            return string.IsNullOrWhiteSpace(display.FriendlyName) ? display.GdiDeviceName : display.FriendlyName;
        }
        catch (Exception ex)
        {
            // 显示友好名读不到时退回设备标识，不影响后续切换；留一条记录便于对账。
            FailureLog.Record("fullscreen.display-name", ex);
            return identity;
        }
    }

    private static void Record(string kind, string detail)
        => AutoProfileActivityStore.Append(new AutoProfileEvent(DateTime.Now, kind, "", null, detail));

    public void Dispose()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Volatile.Write(ref _disposed, 1);
        }
        Disengage(Str.T("Str.FullscreenReasonExit"));
    }
}
