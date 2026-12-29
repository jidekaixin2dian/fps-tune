using System.IO;
using System.Text.Json;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

internal sealed record ConsoleDashboardSnapshot(
    string? Cpu, string? Gpu, double? MemoryTotalGiB,
    int? DisplayWidth, int? DisplayHeight, int? DisplayHz, ConsoleDashboardComparison? RecentComparison,
    int? PhysicalCores = null, MemoryTopology? MemoryTopology = null,
    int BottleneckAttentionCount = 0, string? BottleneckSummary = null);

internal sealed record ConsoleDashboardComparison(
    DateTimeOffset At, double AverageBefore, double AverageAfter,
    double? OnePercentLowBefore, double? OnePercentLowAfter);

internal static class ConsoleDashboardData
{
    internal static (int Optimized, int Total)? TunedCounts(IReadOnlyList<OptimizationItem> items)
    {
        if (items.Count == 0) return (0, 0);
        if (OptimizationCatalog.DisplayItems is not { } catalog) return null;
        var tuned = items.Where(i => catalog.FirstOrDefault(d => d.Id == i.Id)?.Available != false).ToArray();
        return (tuned.Count(i => i.Optimized), tuned.Length);
    }

    // Raised on the completing thread. Views marshal to their dispatcher and unsubscribe on unload.
    internal static event Action? ComparisonCompleted
    {
        add => GainArchiveService.ArchiveChanged += value;
        remove => GainArchiveService.ArchiveChanged -= value;
    }

    internal static Task<ConsoleDashboardSnapshot> LoadAsync(string? gamePath, nint ownerWindow,
        CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hardware = HardwareInfoService.Get();
            var physicalCores = HardwareInfoService.GetPhysicalCoreCount();
            var memoryTopology = HardwareInfoService.GetMemoryTopology();
            var bottleneckChecks = BottleneckDiagnostics.BuildChecks(gamePath);
            var bottleneckIssues = bottleneckChecks
                .Where(c => string.Equals(c.Status, "attention", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var bottleneckSummary = bottleneckIssues.Length > 0
                ? string.Join("\n", bottleneckIssues.Select(c => $"{c.Name}: {c.Message}"))
                : null;
            var mode = ReadWindowDisplay(ownerWindow);
            cancellationToken.ThrowIfCancellationRequested();
            var gameKey = GameKey(gamePath);
            var recent = gameKey is null ? null : SelectRecent(GainArchiveService.LoadReadOnly(), gameKey,
                Path.GetFileNameWithoutExtension(gamePath)!, GainArchiveService.CurrentMachineKey(),
                GainArchiveService.CurrentFingerprint(), ReadLegacyGameKey, cancellationToken, GainEnvironment.Read(gamePath));
            return new ConsoleDashboardSnapshot(
                HardwareName(hardware.Cpu, "Str.CpuUnknown"), HardwareName(hardware.Gpu, "Str.GpuUnknown"),
                Positive(hardware.RamGB), mode is { Width: > 0 } ? mode.Width : null,
                mode is { Height: > 0 } ? mode.Height : null, mode is { Hz: > 1 } ? mode.Hz : null, recent,
                physicalCores > 0 ? physicalCores : null, memoryTopology,
                bottleneckIssues.Length, bottleneckSummary);
        }, cancellationToken);

    private static DisplayMode? ReadWindowDisplay(nint ownerWindow)
    {
        if (ownerWindow == 0) return null;
        try
        {
            if (!new Win32ForegroundProbe().TryGetMonitor(ownerWindow, out _, out var device))
                return null;
            var display = DisplayTopology.GetDisplays().FirstOrDefault(candidate =>
                string.Equals(device, candidate.GdiDeviceName, StringComparison.OrdinalIgnoreCase));
            return display is null ? null : new WindowsDisplayModeApi().Read(display);
        }
        catch (Exception ex)
        {
            FailureLog.Record("dashboard.display", ex);
            return null;
        }
    }

    private static string? HardwareName(string? name, string unknownKey) =>
        string.IsNullOrWhiteSpace(name) || name.StartsWith("!Str.", StringComparison.Ordinal)
        || name == Str.T(unknownKey) ? null : name.Trim();

    internal static string ShortCpuLabel(string? full)
    {
        if (string.IsNullOrWhiteSpace(full)) return "—";
        var s = full.Trim();
        s = System.Text.RegularExpressions.Regex.Replace(s, @"^\d+(?:st|nd|rd|th)\s+Gen\s+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = s.Replace("Intel(R) ", "", StringComparison.OrdinalIgnoreCase)
             .Replace("Core(TM) ", "Core ", StringComparison.OrdinalIgnoreCase)
             .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
             .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
             .Replace("Processor", "", StringComparison.OrdinalIgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
    }

    internal static string ShortGpuLabel(string? full)
    {
        if (string.IsNullOrWhiteSpace(full)) return "—";
        var s = full.Trim();
        if (s.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase)) s = s[7..].Trim();
        s = s.Replace(" Laptop GPU", " Laptop", StringComparison.OrdinalIgnoreCase)
             .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
             .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
    }

    internal static (string Name, string Detail) SplitGpuLabel(string? full)
    {
        if (string.IsNullOrWhiteSpace(full)) return ("—", string.Empty);
        var idx = full.IndexOf(" · ", StringComparison.Ordinal);
        if (idx <= 0) return (ShortGpuLabel(full), string.Empty);
        var name = ShortGpuLabel(full[..idx]);
        var detail = full[(idx + 3)..].Trim();
        return (name, detail.Length > 0 ? Str.T("Str.ConsoleVram", detail) : string.Empty);
    }

    internal static ConsoleDashboardComparison? SelectRecent(GainArchive archive, string gameKey, string gameId,
        string? machineKey, string fingerprint, Func<GainArchiveEntry, string?> legacyGameKey,
        CancellationToken cancellationToken = default, GainEnvironment? environment = null)
    {
        foreach (var entry in archive.Entries.Where(entry => entry is not null).OrderByDescending(entry => entry.At))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.At == default || !(entry.Verdict is "keep" or "rollback")
                || environment?.ChangedFrom(entry.Environment) == true
                || !string.Equals(entry.MachineFingerprint, fingerprint, StringComparison.Ordinal)
                || Positive(entry.AvgBase) is not { } before || Positive(entry.AvgTest) is not { } after)
                continue;
            if (entry.MachineKey is not null && !string.Equals(entry.MachineKey, machineKey, StringComparison.Ordinal))
                continue;

            // A current entry has both keys. Older entries need an independent, original local backup anchor.
            var verified = entry.MachineKey is not null && entry.GameKey is not null
                ? string.Equals(entry.GameKey, gameKey, StringComparison.Ordinal)
                : (entry.GameKey is null || string.Equals(entry.GameKey, gameKey, StringComparison.Ordinal))
                  && string.Equals(entry.GameId, gameId, StringComparison.OrdinalIgnoreCase)
                  && string.Equals(legacyGameKey(entry), gameKey, StringComparison.Ordinal);
            if (verified)
                return new(entry.At, before, after, Positive(entry.P1Base), Positive(entry.P1Test));
        }
        return null;
    }

    private static double? Positive(double? value) =>
        value is { } number && double.IsFinite(number) && number > 0 ? number : null;

    internal static string? GameKey(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable)
            || !string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase))
            return null;
        try { return SessionConditionRules.CaptureGame(executable, null).GameKey; }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static string? ReadLegacyGameKey(GainArchiveEntry entry)
    {
        try
        {
            // Imported gain archives can include a path string; only open an original v2 backup
            // directly inside this instance's backup directory, and never create an origin marker here.
            if (string.IsNullOrWhiteSpace(entry.BackupFile) || !Path.IsPathFullyQualified(entry.BackupFile))
                return null;
            var backupRoot = Path.GetFullPath(Path.Combine(UserDataPaths.Root, "backup"));
            var backup = Path.GetFullPath(entry.BackupFile);
            if (!string.Equals(Path.GetDirectoryName(backup), backupRoot, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(backup).StartsWith("v2-backup-", StringComparison.OrdinalIgnoreCase)
                || !backup.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return null;
            var origin = Path.Combine(backupRoot, ".origin-id");
            if (!OrdinaryFile(origin, 128)) return null;
            if (!File.Exists(backup)) backup += ".restored";
            if (!OrdinaryFile(backup, 10 * 1024 * 1024)) return null;

            using var stream = File.OpenRead(backup);
            var document = JsonSerializer.Deserialize<BackupDocument>(stream, new JsonSerializerOptions { MaxDepth = 64 });
            return LegacyGameKey(entry, document, File.ReadAllText(origin).Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException or JsonException)
        {
            return null;
        }
    }

    internal static string? LegacyGameKey(GainArchiveEntry entry, BackupDocument? document, string origin)
    {
        if (document is not { SchemaVersion: 2, ImportedOriginId: null, Records: { } records }
            || !Guid.TryParse(origin, out _) || !Guid.TryParse(document.OperationId, out _)
            || !string.Equals(origin, document.OriginId, StringComparison.Ordinal) || entry.Items is null)
            return null;
        var anchors = records.Where(record => record is not null && entry.Items.Contains(record.Id)
            && record.Kind == "registry" && record.Hive == "CurrentUser"
            && (record.Id == "gpu-pref" && record.Path == @"Software\Microsoft\DirectX\UserGpuPreferences"
                || record.Id == "fso-off" && record.Path == @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers"))
            .Select(record => GameKey(record.Name)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return anchors.Length == 1 ? anchors[0] : null;
    }

    private static bool OrdinaryFile(string file, long maxBytes)
        => new FileInfo(file) is { Exists: true } info && info.Length <= maxBytes;
}
