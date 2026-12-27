using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>状态机输出的动作，系统写入不在这个纯逻辑类里发生。</summary>
public enum PerAppFilterAction { None, Apply, Restore }

public sealed record PerAppFilterDecision(PerAppFilterAction Action, FilterAppRule? Rule = null);

/// <summary>独立游戏方案的显式方案定义：ICC 通道、预设调色 gamma、数字振动可独立组合。</summary>
public sealed record PerAppFilterPlan(string Identity, FilterAppRule Rule)
{
    internal bool HasIcc { get; init; } = true;
    internal bool HasScreen => Rule.IncludeScreen;
    internal int? Vibrance => Rule.Vibrance;

    internal static PerAppFilterPlan Create(string identity, FilterAppRule rule)
    {
        if (string.IsNullOrWhiteSpace(identity)) throw new InvalidOperationException(Str.T("Str.DisplayDisconnected"));
        if (!rule.IncludeScreen && rule.Vibrance is null && string.IsNullOrWhiteSpace(rule.PresetFileName))
            throw new InvalidOperationException(Str.T("Str.FilterRuleNeedPreset"));
        return new(identity, rule);
    }

    internal (IccFilterPreset? Preset, string? File) ResolveIcc()
    {
        if (!HasIcc || string.IsNullOrWhiteSpace(Rule.PresetFileName)) return (null, null);
        if (Rule.PresetFileName.StartsWith(GameFilterLibrary.GeneratedPrefix, StringComparison.Ordinal))
        {
            var key = Rule.PresetFileName[GameFilterLibrary.GeneratedPrefix.Length..];
            if (!Enum.TryParse<IccFilterPreset>(key, ignoreCase: false, out var preset))
                throw new InvalidOperationException(Str.T("Str.FilterPresetMissing", Rule.PresetFileName));
            return (preset, null);
        }
        // 复用 ScreenColorPreview 的有界缓存，不再每 500ms 产生一个临时 ICC。
        return (null, ScreenColorPreview.CacheIccProfile(GameFilterLibrary.ReadPreset(Rule.PresetFileName)));
    }
}

/// <summary>每次前台采样产生目标或 null；纯 C#，可用假时钟测抖动与规则切换。</summary>
public sealed class PerAppFilterStateMachine
{
    public int EnterSamples { get; init; } = 2;
    public int ExitSamples { get; init; } = 2;
    private (FilterAppRule Rule, string Identity)? _candidate;
    private int _count;
    private FilterAppRule? _current;
    private string? _identity;

    public PerAppFilterDecision Update(FilterAppRule? rule, string? identity)
    {
        (FilterAppRule, string)? target = rule is null || identity is null ? null : (rule, identity);
        if (target != _candidate) { _candidate = target; _count = 0; }
        if (target is not null && _current == rule && _identity == identity)
        {
            _count = 0;
            return new(PerAppFilterAction.None, _current);
        }
        if (target is null && _current is null) return new(PerAppFilterAction.None);
        _count++;
        var threshold = _current is null ? EnterSamples : ExitSamples;
        if (_count < Math.Max(1, threshold)) return new(PerAppFilterAction.None, _current);
        _count = 0;
        if (target is null)
        {
            var restore = new PerAppFilterDecision(PerAppFilterAction.Restore, _current);
            _current = null; _identity = null;
            return restore;
        }
        _current = rule; _identity = identity;
        return new(PerAppFilterAction.Apply, rule);
    }

    public void Reset()
    {
        ResetCandidate();
        _current = null; _identity = null;
    }

    internal void ResetCandidate() { _candidate = null; _count = 0; }
}

/// <summary>
/// 自动方案在首次写入前落恢复凭证，再委托 ColorWorkspaceService。
/// 正常手动滤镜没有被本守护接管时，不会被恢复；凭证只在自动方案已进入时存在。
/// </summary>
internal static class PerAppFilterExecution
{
    private const int ScopedBackupSchema = 2;
    [ThreadStatic] private static bool _useProgramBackups;
    internal static Func<string>? PendingPathOverride { get; set; }
    private sealed record Pending(int SchemaVersion, string Identity, string ProcessName, string Preset, DateTime CreatedAt,
        FilterRecoveryOwner? Owner = null, Guid? Operation = null, FilterChannel Channels = FilterChannel.None);
    internal static bool HasPending => FilterWriteGuard.Exists(PendingPath);
    internal static bool Owns(string identity) => ReadPending() is { } pending &&
        StringComparer.OrdinalIgnoreCase.Equals(pending.Identity, identity);
    private static string PendingPath => PendingPathOverride?.Invoke()
        ?? Path.Combine(UserDataPaths.Root, "game-filters", "perapp-pending.json");

    internal static string BackupDirectory(string directory)
        => _useProgramBackups ? Path.Combine(directory, "per-app") : directory;
    internal static bool UsesProgramBackups => _useProgramBackups;

    public static string Apply(string identity, FilterAppRule rule, Guid? operation = null)
    {
        var plan = PerAppFilterPlan.Create(identity, rule);
        var (preset, file) = plan.ResolveIcc();
        // 规则自己存的画面参数优先（应用栏「应用到某程序」时存的快照）；没存就用预设默认值。
        var settings = plan.HasScreen && rule.Screen is { IsValid: true } screen
            ? screen.ToSettings()
            : preset is { } p ? ScreenColorSettings.ForPreset(p) : new ScreenColorSettings();
        using var gate = SystemMutationGate.Acquire();
        if (FullscreenPendingStore.HasPending()) throw new InvalidOperationException(Str.T("Str.GuardFilterOwned"));
        // 单份凭证只能对应一台显示器。之前仍有待还原的内容时，先完成还原再接管。
        RestoreOnStartup();
        var pending = new Pending(ScopedBackupSchema, identity, rule.ProcessName, rule.PresetFileName, DateTime.Now,
            FilterRecoveryOwner.Current, operation ?? Guid.NewGuid());
        WritePending(pending);
        _useProgramBackups = true;
        try
        {
            // 独立备份记录接管前的桌面值，未写过的通道没有独立备份。
            return FilterWriteGuard.Automatic(() => ColorWorkspaceService.Apply(identity, settings, preset is not null || file is not null,
                preset, file, plan.Vibrance, applyScreen: plan.HasScreen, startNewBaselineOnDrift: false, perApp: true),
                (channel, owned) => pending = Checkpoint(pending, channel, owned));
        }
        catch (Exception applyError)
        {
            try { RestorePending(pending); }
            catch (Exception restoreError)
            {
                var detail = applyError.Message + "\n" + Str.T("Str.FilterWatcherRestoreFailed", restoreError.Message);
                throw new InvalidOperationException(detail, new AggregateException(applyError, restoreError));
            }
            throw;
        }
        finally { _useProgramBackups = false; }
    }

    public static string Restore(string identity, Guid? operation = null)
    {
        using var gate = SystemMutationGate.Acquire();
        var pending = ReadPending();
        if (pending is null) return "";
        if (pending.Owner?.OtherInstanceAlive == true) throw new InvalidOperationException(Str.T("Str.GuardOtherOwner"));
        if (operation is not null && pending.Operation != operation) return "";
        if (!StringComparer.OrdinalIgnoreCase.Equals(pending.Identity, identity))
            throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        return RestorePending(pending);
    }

    /// <summary>启动时先处理上次未正常退出的自动方案，再开启前台跟随。</summary>
    public static bool RestoreOnStartup(bool skipLiveOwner = false)
    {
        if (ReadPending() is null) return false;
        using var gate = SystemMutationGate.Acquire();
        if (ReadPending() is not { } pending) return false;
        if (skipLiveOwner && pending.Owner?.IsAlive() == true) return false;
        if (pending.Owner?.OtherInstanceAlive == true) throw new InvalidOperationException(Str.T("Str.GuardOtherOwner"));
        RestorePending(pending);
        return true;
    }

    private static Pending? ReadPending()
    {
        try
        {
            using var stream = File.Open(PendingPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 64 * 1024) throw new InvalidDataException(Str.T("Str.ColorBackupLarge"));
            var pending = System.Text.Json.JsonSerializer.Deserialize<Pending>(stream, FilterWriteGuard.ReceiptJson);
            if (pending is not { SchemaVersion: 1 or ScopedBackupSchema, Identity.Length: <= 4096 }
                || string.IsNullOrWhiteSpace(pending.Identity) || pending.Owner is { Valid: false }
                || (pending.Channels & ~(FilterChannel.Gamma | FilterChannel.Icc | FilterChannel.Vibrance)) != 0
                || pending.Operation == Guid.Empty || pending.Operation is not null && pending.Owner is null)
                throw new InvalidDataException(Str.T("Str.ColorBackupInvalid"));
            return pending;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (System.Text.Json.JsonException ex) { throw new InvalidDataException(Str.T("Str.ColorBackupInvalid"), ex); }
    }

    private static string RestorePending(Pending pending)
    {
        if (FullscreenPendingStore.Load() is { } fullscreen &&
            StringComparer.OrdinalIgnoreCase.Equals(fullscreen.Identity, pending.Identity))
            throw new InvalidOperationException(Str.T("Str.GuardFilterOwned"));
        var previousScope = _useProgramBackups;
        _useProgramBackups = pending.SchemaVersion == ScopedBackupSchema;
        try
        {
            var result = FilterWriteGuard.Automatic(() => ColorWorkspaceService.Restore(pending.Identity),
                (channel, owned) => pending = Checkpoint(pending, channel, owned));
            if (pending.Channels != FilterChannel.None || ReadPending() != pending)
                throw new InvalidOperationException(Str.T("Str.ColorBackupInvalid"));
            File.Delete(PendingPath);
            return result;
        }
        finally { _useProgramBackups = previousScope; }
    }

    // 备份落盘后、真正写入前登记通道。读回原值后先销账，再删除该通道的备份。
    // 旧回执没有通道标记，沿用原有的逐通道恢复。
    private static Pending Checkpoint(Pending pending, FilterChannel channel, bool owned)
    {
        var next = pending with { Channels = owned ? pending.Channels | channel : pending.Channels & ~channel };
        if (next == pending) return pending;
        if (ReadPending() != pending) throw new InvalidOperationException(Str.T("Str.GuardOtherOwner"));
        WritePending(next);
        return next;
    }

    private static void WritePending(Pending pending)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PendingPath)!);
        AtomicFile.WriteAllTextDurable(PendingPath,
            System.Text.Json.JsonSerializer.Serialize(pending), new System.Text.UTF8Encoding(false));
    }
}

// 登录恢复和主程序可能同时启动。启动时间用来区分 Windows 复用的进程 ID。
internal sealed record FilterRecoveryOwner(int ProcessId, long StartedUtcTicks)
{
    internal static FilterRecoveryOwner Current { get; } = ReadCurrent();

    internal bool Valid => ProcessId > 0 && StartedUtcTicks > 0 && StartedUtcTicks <= DateTime.MaxValue.Ticks;
    internal bool OtherInstanceAlive => this != Current && IsAlive();

    internal bool IsAlive()
    {
        if (ProcessId <= 0 || StartedUtcTicks <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(ProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == StartedUtcTicks;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return true; } // 无法确认进程已退出时，保留恢复凭证。
    }

    private static FilterRecoveryOwner ReadCurrent()
    {
        using var process = Process.GetCurrentProcess();
        return new(process.Id, process.StartTime.ToUniversalTime().Ticks);
    }
}
