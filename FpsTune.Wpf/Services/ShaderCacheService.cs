using System.IO;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>Scans and cleans named GPU shader cache directories under the current user's LocalAppData.</summary>
internal sealed class ShaderCacheService
{
    private const int MaxFiles = 20000;
    private readonly Guid _owner = Guid.NewGuid();
    private readonly string _base;
    private readonly string[] _roots;
    private static readonly string[] RelativeRoots = ["D3DSCache", @"NVIDIA\DXCache", @"NVIDIA\GLCache", @"NVIDIA Corporation\NV_Cache"];

    internal sealed record Entry(string Path, string Root, long Bytes, long WriteTime);
    internal sealed record Folder(string Path, int Files, long Bytes);
    internal sealed record Preview(Guid Owner, IReadOnlyList<Entry> Entries, IReadOnlyList<Folder> Folders, IReadOnlyList<string> Skipped, bool Truncated)
    {
        public long Bytes => Entries.Sum(e => e.Bytes);
    }
    internal sealed record Result(int Deleted, long Bytes, IReadOnlyList<string> Skipped);

    internal ShaderCacheService(string localAppData)
    {
        _base = Path.GetFullPath(localAppData).TrimEnd(Path.DirectorySeparatorChar);
        if (_base.Length <= 3 || _base.StartsWith(@"\\", StringComparison.Ordinal)) throw new ArgumentException("A local user directory is required.");
        _roots = RelativeRoots.Select(r => Path.Combine(_base, r)).ToArray();
    }
    internal static ShaderCacheService ForCurrentUser() => new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    internal Preview Scan()
    {
        var files = new List<Entry>();
        var skipped = new List<string>();
        var folders = new List<Folder>();
        var truncated = false;
        var inspected = 0;
        foreach (var root in _roots)
        {
            if (!Directory.Exists(root)) continue;
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) { skipped.Add(root); continue; }
            var first = files.Count;
            var pending = new Stack<(string Path, int Depth)>(); pending.Push((root, 0));
            while (pending.Count > 0)
            {
                var (directory, depth) = pending.Pop();
                try
                {
                    foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                    {
                        if (++inspected > MaxFiles) { truncated = true; break; }
                        try
                        {
                            var attrs = File.GetAttributes(path);
                            if ((attrs & FileAttributes.ReparsePoint) != 0) { skipped.Add(path); continue; }
                            if ((attrs & FileAttributes.Directory) != 0)
                            {
                                if (depth < 4) pending.Push((path, depth + 1)); else skipped.Add(path);
                                continue;
                            }
                            if ((attrs & FileAttributes.ReadOnly) != 0) { skipped.Add(path); continue; }
                            var info = new FileInfo(path);
                            files.Add(new(path, root, info.Length, info.LastWriteTimeUtc.Ticks));
                        }
                        catch (Exception ex) when (IsFileFailure(ex)) { skipped.Add(path); }
                    }
                }
                catch (Exception ex) when (IsFileFailure(ex)) { skipped.Add(directory); }
                if (truncated) break;
            }
            folders.Add(new(root, files.Count - first, files.Skip(first).Sum(f => f.Bytes)));
            if (truncated) break;
        }
        return new(_owner, files.AsReadOnly(), folders.AsReadOnly(), skipped.AsReadOnly(), truncated);
    }

    internal Result Clean(Preview preview, CancellationToken token = default)
    {
        if (preview.Owner != _owner || preview.Truncated) throw new InvalidOperationException("Scan again before cleaning.");
        using var gate = SystemMutationGate.Acquire();
        if (App.SessionService.IsRunning) throw new InvalidOperationException(Str.T("Str.CacheBusy"));
        var skipped = new List<string>();
        var deleted = 0; long bytes = 0;
        foreach (var entry in preview.Entries)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!IsWithinRoot(entry.Path, entry.Root)) throw new IOException("Outside cache root.");
                var info = new FileInfo(entry.Path);
                if (!info.Exists || info.Attributes.HasFlag(FileAttributes.Directory)
                    || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || info.Attributes.HasFlag(FileAttributes.ReadOnly)
                    || info.Length != entry.Bytes || info.LastWriteTimeUtc.Ticks != entry.WriteTime)
                {
                    skipped.Add(entry.Path);
                    continue;
                }
                using (new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Delete))
                {
                    File.Delete(entry.Path);
                }
                deleted++; bytes += entry.Bytes;
            }
            catch (Exception ex) when (IsFileFailure(ex)) { skipped.Add(entry.Path); }
        }
        return new(deleted, bytes, skipped.AsReadOnly());
    }

    private bool IsWithinRoot(string path, string root)
    {
        if (!_roots.Contains(root, StringComparer.OrdinalIgnoreCase)) return false;
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return false;
        var full = Path.GetFullPath(path);
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFileFailure(Exception ex) => ex is IOException or UnauthorizedAccessException;
}
