using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

internal enum RebootStep { Applying = 1, AwaitingRestart, RecoverOnly, Preparing }

// A single active receipt. Preserve the backup anchor independently of any frame parser or
// target application: damaged samples, deleted games and unsupported hardware must not
// prevent an explicit rollback. Raw executable paths do not belong in this marker.
internal sealed record RebootComparison(int Schema, RebootStep Step, string ItemId, Guid BootId,
    string BackupName, string OperationId, int? QueueDepth, RebootConditions Environment,
    CaptureRun Before, string CsvDigest)
{
    public string? BackupDigest { get; init; }
    public string? TargetDigest { get; init; }
    public string? EvidenceDigest { get; init; }
    public string? GameName { get; init; }
    internal static string Marker => Path.Combine(UserDataPaths.Root, "reboot-comparison.json");
    private static string Recovery => Path.Combine(UserDataPaths.Root, "reboot-rollback.json");
    internal static bool Pending => Exists(Marker) || Exists(Recovery);
    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    // Backup authority survives a damaged recording. Only a sealed set of conditions can
    // resume a comparison. Changing step to RecoverOnly must not silently re-seal it.
    internal RebootComparison SealEvidence() => this with { EvidenceDigest = EvidenceFingerprint() };
    private string EvidenceFingerprint() => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            Schema, OperationId, ItemId, BootId, BackupName, QueueDepth, Environment, Before, CsvDigest,
            GameName, TargetDigest, BackupDigest
        })));

    internal static string Label(string code) => code switch
    {
        "keep" or VerdictCodes.VerdictConfirmed => "Str.RebootImproved",
        VerdictCodes.VerdictHarmful or VerdictCodes.VerdictTradeoff or "rollback" => "Str.RebootRegressed",
        VerdictCodes.VerdictNegligible => "Str.RebootNegligible",
        _ => "Str.VerdictBadgeUncertain"
    };

    internal static FileStream Lock()
    {
        Directory.CreateDirectory(UserDataPaths.Root);
        return new FileStream(Marker + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal static FileStream? TryLock()
    {
        try { return Lock(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static RebootComparison Load()
    {
        try { return Read(Marker); }
        catch (Exception ex) when (ex is FileNotFoundException or JsonException)
        {
            // Loss of the UI document never authorizes sampling or selection of another backup.
            // An unsupported schema or bad target is a conflict, not a missing document.
            var fallback = Read(Recovery);
            if (fallback.Step is not (RebootStep.Applying or RebootStep.RecoverOnly))
                throw new InvalidDataException(Str.T("Str.RebootMarkerInvalid"));
            return fallback;
        }
    }

    private static RebootComparison Read(string path)
    {
        if (new FileInfo(path).Length > 512 * 1024)
            throw new InvalidDataException(Str.T("Str.RebootMarkerInvalid"));
        var job = JsonSerializer.Deserialize<RebootComparison>(File.ReadAllText(path),
            new JsonSerializerOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
        if (job is not { Schema: 1 } || !Enum.IsDefined(job.Step) ||
            !Guid.TryParseExact(job.OperationId, "N", out _) ||
            // The rollback anchor must remain readable if an unrelated power probe fails.
            // Starting a new comparison still requires a live, available reboot item.
            OptimizationCatalog.MetadataFor(job.ItemId) is not { Reboot: true })
            throw new InvalidDataException(Str.T("Str.RebootMarkerInvalid"));
        _ = BackupService.ComparisonFile(job.BackupName);
        return job;
    }

    internal void Publish() => Save(Marker);

    internal void SaveRollback()
    {
        if (Step is not (RebootStep.Applying or RebootStep.AwaitingRestart))
            throw new InvalidOperationException(Str.T("Str.RebootMarkerInvalid"));
        (Step == RebootStep.Applying ? this : this with { Step = RebootStep.RecoverOnly }).Save(Recovery);
    }

    private void Save(string destination)
    {
        var json = JsonSerializer.Serialize(this);
        if (Encoding.UTF8.GetByteCount(json) > 512 * 1024)
            throw new InvalidDataException(Str.T("Str.RebootMarkerInvalid"));
        AtomicFile.WriteAllTextDurable(destination, json, new UTF8Encoding(false));
    }

    internal void RequireOwner(bool completing = false, bool restoring = false)
    {
        var current = Load();
        bool SameAnchor(RebootComparison other) => other.OperationId == OperationId && other.ItemId == ItemId
            && other.BackupName == BackupName && other.TargetDigest == TargetDigest;
        if (!SameAnchor(current) ||
            completing && (current.Step != RebootStep.RecoverOnly || current.EvidenceFingerprint() != EvidenceDigest))
            throw new InvalidDataException(Str.T("Str.RebootMarkerInvalid"));
        if (!Exists(Recovery)) return;
        try
        {
            if (!SameAnchor(Read(Recovery)))
                throw new InvalidDataException(Str.T("Str.RebootMarkerInvalid"));
        }
        catch (JsonException) when (restoring && current.TargetDigest is { Length: 64 })
        {
            // A truncated spare must not veto a verified rollback. Preserve the damaged
            // bytes, and never replace a readable receipt belonging to another operation.
            if (!SameAnchor(Read(Marker))) throw;
            _ = BackupService.ComparisonRecords(current);
            File.Move(Recovery, Recovery + ".invalid-" + Guid.NewGuid().ToString("N"));
            (current.Step == RebootStep.Applying ? current : current with { Step = RebootStep.RecoverOnly }).Save(Recovery);
        }
    }

    internal void Retire()
    {
        RequireOwner();
        // The remaining document is rollback-only, even if deletion itself is interrupted.
        File.Delete(Marker);
        File.Delete(Recovery);
    }

    internal string? ResumeBlock(Guid current)
    {
        if (Step != RebootStep.AwaitingRestart) return "Str.RebootInterrupted";
        if (BackupDigest is not { Length: 64 } || TargetDigest is not { Length: 64 }
            || EvidenceDigest != EvidenceFingerprint()) return "Str.RebootMarkerInvalid";
        if (current == Guid.Empty || BootId == Guid.Empty) return "Str.RebootUnverified";
        return current == BootId ? "Str.RebootWaiting" : null;
    }

    internal static string SamplePath(string captureId)
    {
        if (captureId is not { Length: > 8 and <= 80 } || !captureId.StartsWith("capture-", StringComparison.Ordinal)
            || captureId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new InvalidDataException(Str.T("Str.RebootBadSample"));
        return Path.Combine(CaptureOrchestrator.CapturesRoot, captureId, "frames.csv");
    }

    internal static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is 0 or > 128 * 1024 * 1024)
            throw new InvalidDataException(Str.T("Str.RebootBadSample"));
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static Func<Guid>? BootOverride { get => WindowsBootSession.ReadOverride; set => WindowsBootSession.ReadOverride = value; }
    internal static Guid Boot() => WindowsBootSession.Read();
}

internal sealed record RebootConditions(string GameKey, long ExecutableSize, long LastWriteUtc,
    string Machine, string Hardware, string Displays, GainEnvironment Versions)
{
    public bool? OnAcPower { get; init; }
    public string? PowerScheme { get; init; }
    internal static Func<string, RebootConditions>? ReadOverride { get; set; }
    internal static Func<string?>? MachineOverride { get; set; }
    internal static string? CurrentMachine => MachineOverride is { } read ? read() : GainArchiveService.CurrentMachineKey();

    internal static RebootConditions Read(string path)
    {
        if (ReadOverride is { } read) return read(path);
        var file = new FileInfo(path);
        var modes = new WindowsDisplayModeApi();
        var displays = DisplayTopology.GetDisplays().Select(d => new
        {
            Id = DisplayTopology.Identity(d), Mode = modes.Read(d)
        }).OrderBy(d => d.Id, StringComparer.Ordinal).ToArray();
        var gameKey = SessionConditionRules.CaptureGame(path, null).GameKey;
        var machine = CurrentMachine;
        var hardware = GainArchiveService.CurrentFingerprint();
        if (displays.Length == 0 || string.IsNullOrEmpty(gameKey) || string.IsNullOrEmpty(machine)
            || string.IsNullOrEmpty(hardware) || !file.Exists)
            throw new InvalidDataException(Str.T("Str.ComparisonConditionsIncomplete"));
        return new(gameKey, file.Length, file.LastWriteTimeUtc.Ticks, machine, hardware,
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(displays))),
            GainEnvironment.Read(path))
        {
            OnAcPower = HardwareInfoService.OnAcPower(),
            PowerScheme = NativeSystem.GetActivePowerSchemeGuid()
        };
    }
}
