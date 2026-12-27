using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

internal sealed partial class GameSessionAutomationService
{
    // 临时模式只在当前 Windows 启动周期内有效。设备名可复用，必须同时核对物理身份。
    private sealed record RefreshEntry(string Identity, string Device, DisplayMode Before, int TargetHz)
    {
        internal DisplayMode Target => Before with { Hz = TargetHz };
        internal bool Matches(IccDisplayInfo display) => display.Independent &&
            string.Equals(DisplayTopology.Identity(display), Identity, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(display.GdiDeviceName, Device, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record RefreshJournal(int Version, Guid Boot, FilterRecoveryOwner Owner, List<RefreshEntry> Entries,
        string? Digest = null);
    private const int RefreshLimit = 512 * 1024;
    private RefreshJournal? _lastRefresh;
    private static string RefreshFile => Path.Combine(UserDataPaths.Root, "session", "refresh-pending.json");

    private static RefreshJournal? ReadRefresh()
    {
        var journal = SessionJournal.Read<RefreshJournal>(RefreshFile, RefreshLimit);
        if (journal is null) return null;
        if (journal is not { Version: 1 or 2, Entries.Count: > 0 and <= 128, Owner.Valid: true }
            || journal.Boot == Guid.Empty
            || journal.Digest != (journal.Version == 1 ? null : SessionJournal.Digest(journal with { Digest = null }))
            || journal.Entries.Any(e => e is not { Identity.Length: > 0 and <= 4096, Device.Length: > 0 and <= 256, Before: not null }
                || e.TargetHz <= e.Before.Hz)
            || journal.Entries.DistinctBy(e => e.Device, StringComparer.OrdinalIgnoreCase).Count() != journal.Entries.Count)
            throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        foreach (var entry in journal.Entries) { entry.Before.Validate(); entry.Target.Validate(); }
        return journal;
    }

    private void PublishRefresh(RefreshJournal journal)
    {
        if (journal.Entries.Count == 0) { File.Delete(RefreshFile); _lastRefresh = null; return; }
        if (journal.Entries.Count > 128) throw new InvalidDataException(Str.T("Str.BackupFormatInvalid"));
        var snapshot = journal with { Version = 2, Entries = [.. journal.Entries], Digest = null };
        SessionJournal.Write(RefreshFile, snapshot with { Digest = SessionJournal.Digest(snapshot) }, RefreshLimit);
        _lastRefresh = snapshot;
    }

    internal static void RequireFreeRefresh(string identity)
    {
        if (ReadRefresh()?.Entries.Any(e => string.Equals(e.Identity, identity, StringComparison.OrdinalIgnoreCase)) == true)
            throw new InvalidOperationException(Str.T("Str.GuardRefreshOwned"));
    }

    private IReadOnlyList<IccDisplayInfo> CurrentDisplays() => DisplaysProvider?.Invoke() ?? IndependentDisplays();

    private void EngageRefresh()
    {
        if (_refreshEngaged) return;
        using var gate = SystemMutationGate.Acquire(TimeSpan.FromSeconds(2));
        var boot = WindowsBootSession.Read();
        if (boot == Guid.Empty || ReadRefresh() is not null) return;
        var api = ModeApi ?? new WindowsDisplayModeApi();
        var journal = new RefreshJournal(2, boot, FilterRecoveryOwner.Current, []);
        foreach (var display in CurrentDisplays().Where(d => d.Independent))
        {
            try
            {
                var id = DisplayTopology.Identity(display);
                if (string.IsNullOrWhiteSpace(id) || id.Length > 4096 || ResolutionService.Deadline(id) is not null) continue;
                var current = api.Read(display);
                var modes = api.Modes(display);
                var target = PickTarget(current, modes);
                if (target is null || !modes.Contains(current)) continue;
                current.Validate();
                target.Validate();
                var entry = new RefreshEntry(id, display.GdiDeviceName, current, target.Hz);
                if (CurrentDisplays().SingleOrDefault(entry.Matches) is not { } connected || api.Read(connected) != current) continue;
                journal.Entries.Add(entry);
                PublishRefresh(journal);
                _refreshEngaged = true;
                api.Apply(connected, target);
                if (api.Read(connected) != target) throw new InvalidOperationException(Str.T("Str.AutoSessionRefreshFailed", display.FriendlyName));
                Audit(Str.T("Str.AutoSessionRefreshOn", display.FriendlyName, target.Hz));
            }
            catch (Exception ex)
            {
                Audit(Str.T("Str.AutoSessionRefreshError", display.FriendlyName, PrivacyScrub.Sanitize(ex.Message)));
                // A driver can report failure after switching. Resolve from the pre-written intent.
                if (_refreshEngaged) DisengageRefresh(Str.T("Str.AutoSessionRefreshReasonToggle"));
                return;
            }
        }
    }

    private void DisengageRefresh(string reason)
    {
        try
        {
            using var gate = SystemMutationGate.Acquire(TimeSpan.FromSeconds(2));
            var journal = ReadRefresh();
            if (journal is null && _lastRefresh is not null)
            {
                journal = _lastRefresh;
                PublishRefresh(journal);
            }
            if (journal is null) { _refreshEngaged = false; return; }
            _refreshEngaged = true;
            if (journal.Owner.OtherInstanceAlive) return;
            var boot = WindowsBootSession.Read();
            if (boot == Guid.Empty) return;
            if (boot != journal.Boot)
            {
                File.Delete(RefreshFile);
                _lastRefresh = null;
                _refreshEngaged = false;
                return;
            }

            var api = ModeApi ?? new WindowsDisplayModeApi();
            foreach (var entry in journal.Entries.ToArray())
            {
                try
                {
                    var display = CurrentDisplays().SingleOrDefault(entry.Matches);
                    if (display is null || ResolutionService.Deadline(entry.Identity) is not null) continue;
                    var current = api.Read(display);
                    if (current == entry.Target)
                    {
                        if (!api.Modes(display).Contains(entry.Before) || CurrentDisplays().SingleOrDefault(entry.Matches) != display
                            || api.Read(display) != entry.Target) continue;
                        api.Apply(display, entry.Before);
                        if (api.Read(display) != entry.Before) continue;
                        Audit(Str.T("Str.AutoSessionRefreshOff", display.FriendlyName, entry.Before.Hz));
                    }
                    else if (current != entry.Before)
                        Audit(Str.T("Str.GuardRefreshDrift", display.FriendlyName));
                }
                catch (Exception ex)
                {
                    Audit(Str.T("Str.AutoSessionRefreshError", entry.Device, PrivacyScrub.Sanitize(ex.Message)));
                    continue;
                }
                journal.Entries.Remove(entry);
                PublishRefresh(journal);
            }
            _refreshEngaged = journal.Entries.Count != 0;
            if (!_refreshEngaged) Audit(Str.T("Str.AutoSessionRefreshReason", reason));
        }
        catch (Exception ex)
        {
            _refreshEngaged = true;
            Audit(Str.T("Str.AutoSessionAuditFailed", PrivacyScrub.Sanitize(ex.Message)));
        }
        finally { _nextRefreshRetryAt = _refreshEngaged ? DateTime.UtcNow.Add(RefreshRetryBackoff) : DateTime.MinValue; }
    }
}
