using System.Diagnostics;
using System.Globalization;
using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

public sealed record DeltaFrameScan(
    bool GameFound,
    string? GameDir,
    long PsoCacheBytes,
    long SavedBytes,
    long DxCacheBytes,
    string? PsoCacheDir,
    string? SavedDir,
    string? Error,
    string? PsoBackup = null,
    string? SavedBackup = null,
    string? DxBackup = null,
    bool GameRunning = false,
    string? DxError = null)
{
    internal DeltaRestoreTarget? PsoRestore { get; init; }
    internal DeltaRestoreTarget? SavedRestore { get; init; }
    internal DeltaRestoreTarget? DxRestore { get; init; }
    internal SharedCachePlan? CachePlan { get; init; }
    internal string? PreviousPsoBackup { get; init; }
    internal string? PreviousSavedBackup { get; init; }
}

internal sealed record SharedCachePlan(string Game, string Directory, string? Live, DeltaRestoreTarget? Restore, string? Original);

internal sealed record DeltaRestoreTarget(string Backup, string Directory, bool HasCurrent);

public sealed record DeltaFixStep(string Name, bool Succeeded, string Detail)
{
    // Location of the pre-restore contents after attempting to replace a rebuilt directory.
    internal string? CurrentContentPath { get; init; }
}

/// <summary>Backs up or restores named cache directories by renaming them in place.</summary>
public static class DeltaFrameFixService
{
    public const string GameExecutable = DeltaPreparation.GameExecutable;

    internal static string? DxCacheDirOverride { get; set; }
    internal static Func<bool>? GameRunningOverride { get; set; }

    private sealed record Installation(string Root, string Saved, string Pso, string? PreviousSaved)
    {
        internal string? PreviousPso => PreviousSaved is null ? null : Path.Combine(PreviousSaved, "PSOCache");
    }

    private const string OriginalBackupStamp = "yyyyMMdd-HHmmss";
    private const string BackupStamp = "yyyyMMdd-HHmmss-fffffff";

    private static readonly EnumerationOptions OrdinaryEntries = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
    };

    private static readonly EnumerationOptions OrdinaryDescendants = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
        RecurseSubdirectories = true,
    };

    public static DeltaFrameScan Scan() => Scan(AppState.GamePath);

    public static DeltaFrameScan Scan(string? gameExe)
    {
        try
        {
            var install = ResolveInstall(gameExe);
            var psoBytes = DirectorySize(install.Pso);
            var savedBytes = DirectorySize(install.Saved, install.Pso);
            var (dxBytes, plan, dxError) = ScanDxCache(install, gameExe!);
            var dx = plan?.Restore;
            var previousPso = FindPreviousBackup(install.PreviousPso);
            var previousSaved = FindPreviousBackup(install.PreviousSaved);
            var pso = FindRestoreTarget(install.Pso) ?? previousPso;
            var saved = FindRestoreTarget(install.Saved) ?? previousSaved;
            return new(true, install.Root, psoBytes, savedBytes, dxBytes, install.Pso, install.Saved, null,
                pso?.Backup, saved?.Backup, dx?.Backup, IsGameRunning(), dxError)
            {
                PsoRestore = pso,
                SavedRestore = saved,
                DxRestore = dx,
                CachePlan = plan,
                PreviousPsoBackup = previousPso?.Backup,
                PreviousSavedBackup = previousSaved?.Backup,
            };
        }
        catch (Exception ex) when (IsPathError(ex))
        {
            return new(false, null, 0, 0, 0, null, null, PrivacyScrub.Sanitize(ex.Message));
        }
    }

    // Legacy callers can still inspect their backups, but no operation targets a game directory.
    private static DeltaFixStep ReadOnly() => new(Str.T("Str.DeltaFixSavedName"), false, Str.T("Str.TuneGameReadOnly"));
    public static DeltaFixStep FixPsoCache(string? gameExe) => ReadOnly();
    public static IReadOnlyList<DeltaFixStep> FixLegacy(string? gameExe) => [ReadOnly()];
    public static DeltaFixStep RestorePsoCache(string? gameExe) => ReadOnly();
    public static DeltaFixStep RestoreSaved(string? gameExe) => ReadOnly();
    public static IReadOnlyList<DeltaFixStep> RestoreLegacy(string? gameExe) => [ReadOnly()];

    internal static DeltaFixStep ChangeSharedCache(string? gameExe, SharedCachePlan confirmed, bool restore)
    {
        var name = Str.T("Str.DeltaFixDxName");
        try
        {
            using var gate = SystemMutationGate.Acquire();
            var install = ResolveInstall(gameExe);
            RequireGameExited();
            var plan = InspectSharedCache(install, gameExe!, true, out _);
            if (confirmed != plan) throw new IOException(Str.T("Str.DeltaFixPathChanged"));
            if (restore)
            {
                if (plan.Restore is not { } source) return new(name, false, Str.T("Str.DeltaFixRestoreNothing"));
                if (source.HasCurrent) return RestoreKeepingCurrent(source, name);
                MoveDirectory(source.Backup, source.Directory);
                return new(name, true, Str.T("Str.DeltaFixRestored", source.Directory));
            }
            if (plan.Live is null) return new(name, false, Str.T("Str.DeltaFixNothingToClean"));
            return RenameDirectory(plan.Directory, name);
        }
        catch (Exception ex) when (IsPathError(ex) || ex is TimeoutException)
        {
            return new(name, false, OperationDiagnostics.Scrub(ex.Message));
        }
    }

    private static Installation ResolveInstall(string? gameExe)
    {
        if (!DeltaPreparation.IsGameExecutable(gameExe))
            throw new InvalidDataException(Str.T("Str.DeltaFixNeedGame"));
        var exe = LocalPath(gameExe!);
        var exeDir = Path.GetDirectoryName(exe)!;
        CheckAncestors(exeDir);
        if (!DirectoryExistsSafely(exeDir) || ReadAttributes(exe) is not { } attrs || attrs.HasFlag(FileAttributes.Directory))
            throw new InvalidDataException(Str.T("Str.DeltaFixNeedGame"));
        RejectLink(exe, attrs);

        var binaries = Path.GetDirectoryName(exeDir);
        var modern = Path.GetFileName(exeDir).Equals("Win64", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(binaries), "Binaries", StringComparison.OrdinalIgnoreCase);
        var root = modern ? Path.GetDirectoryName(binaries!)! : exeDir;
        var saved = Path.Combine(root, "Saved");

        // With a flat legacy layout require evidence at this exact level. A renamed Saved
        // still identifies the layout so recovery remains possible after legacy repair.
        if (!DirectoryExistsSafely(saved) && !modern && LatestBackup(saved) is null)
            throw new InvalidDataException(Str.T("Str.DeltaFixUnknownLayout"));
        return new(root, saved, Path.Combine(saved, "PSOCache"), modern ? Path.Combine(exeDir, "Saved") : null);
    }

    private static (long Bytes, SharedCachePlan? Plan, string? Error) ScanDxCache(Installation install, string game)
    {
        try
        {
            var plan = InspectSharedCache(install, game, false, out var bytes);
            return (bytes, plan, null);
        }
        catch (Exception ex) when (IsPathError(ex))
        {
            return (0, null, OperationDiagnostics.Scrub(ex.Message));
        }
    }

    private static void CheckAncestors(string directory)
    {
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
            if (ReadAttributes(current.FullName) is { } attributes) RejectLink(current.FullName, attributes);
    }

    private static SharedCachePlan InspectSharedCache(Installation install, string game, bool exclusive, out long bytes)
    {
        var dx = DxCacheDir();
        CheckAncestors(dx);
        static bool Inside(string candidate, string parent)
        {
            var relative = Path.GetRelativePath(parent, candidate);
            return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(@"..\", StringComparison.Ordinal);
        }
        if (Inside(dx, install.Root) || Inside(install.Root, dx))
            throw new IOException(Str.T("Str.TuneGameReadOnly"));
        var target = FindRestoreTarget(dx);
        if (target is not null && Inside(install.Root, target.Backup))
            throw new IOException(Str.T("Str.TuneGameReadOnly"));
        var live = InspectDirectory(dx, exclusive, out bytes);
        var backup = target is null ? null : InspectDirectory(target.Backup, exclusive, out _);
        return new(LocalPath(game), dx, live, target, backup);
    }

    // Confirm the same local tree at execution time. Cache file contents are never loaded.
    private static string? InspectDirectory(string path, bool exclusive, out long bytes)
    {
        bytes = 0;
        if (!DirectoryExistsSafely(path)) return null;
        var tree = new Stack<DirectoryInfo>();
        tree.Push(new DirectoryInfo(path));
        var entries = new List<string>();
        while (tree.TryPop(out var dir))
        {
            RejectLink(dir.FullName, dir.Attributes);
            entries.Add($"{dir.FullName}|{dir.CreationTimeUtc.Ticks}|{dir.LastWriteTimeUtc.Ticks}");
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if (entries.Count + tree.Count >= 100_000) throw new IOException(Str.T("Str.TuneCacheTooLarge"));
                RejectLink(entry.FullName, entry.Attributes);
                if (entry is DirectoryInfo nested) { tree.Push(nested); continue; }
                var file = (FileInfo)entry;
                if (exclusive)
                {
                    try { using var probe = File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.None); }
                    catch (IOException) { throw new IOException(Str.T("Str.TuneCacheInUse")); }
                }
                bytes += file.Length;
                entries.Add($"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{file.CreationTimeUtc.Ticks}");
            }
        }
        entries.Sort(StringComparer.Ordinal);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join('\n', entries))));
    }

    /// <summary>Finds the newest ordinary directory with a supported backup timestamp.</summary>
    public static string? LatestBackup(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        var parent = Path.GetDirectoryName(dir);
        if (parent is null || !DirectoryExistsSafely(parent)) return null;
        var prefix = Path.GetFileName(dir) + ".bak-";
        return Directory.EnumerateDirectories(parent, prefix + "*", OrdinaryEntries)
            .Where(path =>
            {
                var name = Path.GetFileName(path);
                return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && DateTime.TryParseExact(name[prefix.Length..], [OriginalBackupStamp, BackupStamp],
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
            })
            .OrderByDescending(path => path, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static DeltaFixStep RenameDirectory(string dir, string name)
    {
        if (!DirectoryExistsSafely(dir))
            return new(name, true, Str.T("Str.DeltaFixNothingToClean"));
        var backup = dir + ".bak-" + DateTime.Now.ToString(BackupStamp, CultureInfo.InvariantCulture);
        MoveDirectory(dir, backup);
        return new(name, true, Str.T("Str.DeltaFixRenamed", backup));
    }

    private static DeltaRestoreTarget? FindRestoreTarget(string directory)
        => LatestBackup(directory) is { } backup
            ? new(backup, directory, DirectoryExistsSafely(directory))
            : null;

    private static DeltaRestoreTarget? FindPreviousBackup(string? directory)
    {
        if (directory is null) return null;
        try { return FindRestoreTarget(directory); }
        catch (Exception ex) when (IsPathError(ex)) { return null; }
    }

    private static DeltaFixStep RestoreKeepingCurrent(DeltaRestoreTarget target, string name)
    {
        if (!DirectoryExistsSafely(target.Backup)) throw new IOException(Str.T("Str.DeltaFixPathChanged"));
        // Keep the displaced directory outside the automatic backup list.
        var preserved = target.Directory + ".preserved-" + DateTime.Now.ToString(BackupStamp, CultureInfo.InvariantCulture);
        MoveDirectory(target.Directory, preserved);
        try
        {
            MoveDirectory(target.Backup, target.Directory);
            return new(name, true, Str.T("Str.DeltaFixRestoredWithCurrent", target.Directory, preserved))
            { CurrentContentPath = preserved };
        }
        catch (Exception ex) when (IsPathError(ex))
        {
            var error = PrivacyScrub.Sanitize(ex.Message);
            try
            {
                MoveDirectory(preserved, target.Directory);
                return new(name, false, Str.T("Str.DeltaFixRestoreRolledBack", target.Directory, target.Backup, error))
                { CurrentContentPath = target.Directory };
            }
            catch (Exception rollback) when (IsPathError(rollback))
            {
                return new(name, false, Str.T("Str.DeltaFixRestorePreserved", preserved, error, PrivacyScrub.Sanitize(rollback.Message)))
                { CurrentContentPath = preserved };
            }
        }
    }

    private static void MoveDirectory(string source, string destination)
    {
        var dx = DxCacheDir();
        var parent = Path.GetDirectoryName(dx)!;
        CheckAncestors(parent);
        if (!string.Equals(Path.GetDirectoryName(source), parent, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(destination), parent, StringComparison.OrdinalIgnoreCase) ||
            source != dx && destination != dx)
            throw new IOException(Str.T("Str.DeltaFixPathChanged"));
        RequireGameExited();
        if (!DirectoryExistsSafely(source) || ReadAttributes(destination) is not null)
            throw new IOException(Str.T("Str.DeltaFixPathChanged"));
        // Both names share the validated parent. Directory.Move refuses an existing destination.
        Directory.Move(source, destination);
    }

    private static bool IsGameRunning()
    {
        if (GameRunningOverride is { } probe) return probe();
        try
        {
            foreach (var name in new[] { Path.GetFileNameWithoutExtension(GameExecutable), "DeltaForceClient" })
            {
                var processes = Process.GetProcessesByName(name);
                try { if (processes.Length > 0) return true; }
                finally { foreach (var process in processes) process.Dispose(); }
            }
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new IOException(Str.T("Str.DeltaFixGameStateUnknown"), ex);
        }
    }

    private static void RequireGameExited()
    {
        if (IsGameRunning()) throw new IOException(Str.T("Str.DeltaFixCloseGame"));
    }

    private static string LocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidDataException(Str.T("Str.DeltaFixUnknownLayout"));
        var full = Path.GetFullPath(path);
        if (Path.GetPathRoot(full) is not { Length: 3 } root || root[1] != ':')
            throw new InvalidDataException(Str.T("Str.DeltaFixUnknownLayout"));
        return full;
    }

    private static bool DirectoryExistsSafely(string dir)
    {
        if (ReadAttributes(dir) is not { } attrs) return false;
        RejectLink(dir, attrs);
        if (!attrs.HasFlag(FileAttributes.Directory)) throw new IOException(Str.T("Str.DeltaFixPathChanged"));
        return true;
    }

    private static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void RejectLink(string path, FileAttributes attrs)
    {
        if (attrs.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(Str.T("Str.DeltaFixLinkedPath", path));
    }

    private static bool IsPathError(Exception ex)
        => ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static long DirectorySize(string dir, string? excludedChild = null)
    {
        if (!DirectoryExistsSafely(dir)) return 0;
        if (excludedChild is null) return SumFiles(dir, OrdinaryDescendants);
        return SumFiles(dir, OrdinaryEntries) + Directory.EnumerateDirectories(dir, "*", OrdinaryEntries)
            .Where(child => !child.Equals(excludedChild, StringComparison.OrdinalIgnoreCase))
            .Sum(child => SumFiles(child, OrdinaryDescendants));
    }

    private static long SumFiles(string dir, EnumerationOptions options)
        => Directory.EnumerateFiles(dir, "*", options).Sum(path =>
        {
            try { return new FileInfo(path).Length; }
            catch (IOException) { return 0L; }
            catch (UnauthorizedAccessException) { return 0L; }
        });

    private static string DxCacheDir()
        => LocalPath(DxCacheDirOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NVIDIA", "DXCache"));
}
