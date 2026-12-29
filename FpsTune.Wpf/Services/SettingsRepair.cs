using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FpsTune.Wpf.Services;

/// <summary>Authorizes one repair of the exact settings revision that failed to load.</summary>
internal sealed class SettingsRepair
{
    private readonly byte[] _digest;
    internal string ArchivePath { get; }

    private SettingsRepair(string archive, byte[] original)
    {
        ArchivePath = archive;
        _digest = SHA256.HashData(original);
    }

    internal static SettingsRepair? Preserve(string path, byte[] original)
        => AtomicFile.TryPreserveCorrupt(path, original) is { } archive ? new(archive, original) : null;

    internal bool TryWrite(string path, string json, Action<string, string, string>? replace = null)
        => AtomicFile.WriteStagedText(path, json, new UTF8Encoding(false), staged =>
        {
            // Keep the actual displaced file until we also know what happened
            // between this last check and the OS replace operation.
            var ours = SHA256.HashData(Encoding.UTF8.GetBytes(json));
            var displaced = ConflictPath(path);
            if (!AtomicFile.Matches(ArchivePath, _digest) || !AtomicFile.Matches(path, _digest))
                return false;
            (replace ?? File.Replace)(staged, path, displaced);
            if (AtomicFile.Matches(displaced, _digest))
            {
                if (AtomicFile.Matches(ArchivePath, _digest)) DiscardDuplicate(displaced);
                return true;
            }

            // Restore the concurrent writer only while our output is still there.
            // The rollback also keeps its displaced copy in case a third writer won.
            try
            {
                if (AtomicFile.Matches(path, ours))
                {
                    var rollback = ConflictPath(path);
                    File.Replace(displaced, path, rollback);
                    displaced = rollback;
                    if (AtomicFile.Matches(rollback, ours))
                    {
                        DiscardDuplicate(rollback);
                        return false;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Conflict(displaced, ex);
            }
            throw Conflict(displaced);
        });

    private static string ConflictPath(string path) => path + "." + Guid.NewGuid().ToString("N") + ".conflict";

    private static IOException Conflict(string file, Exception? inner = null)
        => new(Str.T("Str.SettingsRepairConflict", Path.GetFileName(file)), inner);

    private static void DiscardDuplicate(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A redundant private backup is safer than failing an already completed save.
        }
    }
}
