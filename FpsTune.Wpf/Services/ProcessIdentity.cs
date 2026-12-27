using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FpsTune.Wpf.Core;
using Microsoft.Win32.SafeHandles;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 进程身份校验：进程名之外再比对可执行文件完整路径。
/// 进程名可被任意程序改名冒充；AutoProfile 自动应用与 FPS 采样都以此确认目标确实是档案里的游戏本体。
/// </summary>
internal static class ProcessIdentity
{
    /// <summary>测试替换路径解析（真实实现走 QueryFullProcessImageName，仅 Windows）。</summary>
    internal static Func<Process, string?>? ImagePathOverride;

    /// <summary>返回进程可执行文件的完整路径；取不到（权限、已退出、受保护进程）返回 null。</summary>
    public static string? TryGetImagePath(Process process)
    {
        if (ImagePathOverride is not null)
            return ImagePathOverride(process);
        try { return ReadInstance(process.Id)?.Path; }
        catch (InvalidOperationException) { return null; }
    }

    // 只打开查询句柄。路径、创建时刻和会话必须属于同一实例，不能用两次 PID 查询拼接身份。
    internal static (string Path, long Started, uint Session)? ReadInstance(int pid)
    {
        try
        {
            using var handle = OpenProcess(0x1000u, false, pid);
            if (handle.IsInvalid || !GetProcessTimes(handle, out var created, out _, out _, out _) || created <= 0
                || !ProcessIdToSessionId(pid, out var session)) return null;
            var buffer = new StringBuilder(260);
            var length = buffer.Capacity;
            if (!QueryFullProcessImageNameW(handle, 0, buffer, ref length))
            {
                if (Marshal.GetLastWin32Error() != 122) return null;
                buffer = new StringBuilder(32768);
                length = buffer.Capacity;
                if (!QueryFullProcessImageNameW(handle, 0, buffer, ref length)) return null;
            }
            if (!GetExitCodeProcess(handle, out var exit) || exit != 259) return null;
            return (buffer.ToString(), DateTime.FromFileTimeUtc(created).Ticks, session);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return null; }
    }

    /// <summary>进程可执行文件路径与期望的完全限定路径一致（忽略大小写）；期望为空或取不到路径都算不匹配。</summary>
    public static bool MatchesPath(Process process, string? expectedExePath)
    {
        if (string.IsNullOrWhiteSpace(expectedExePath))
            return false;
        var path = TryGetImagePath(process);
        return path is not null
            && string.Equals(path, expectedExePath.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Strict path match whenever image path is readable; only falls back to exe-name match
    /// when kernel anti-cheat or elevation blocks OpenProcess(0x1000) AND there is exactly one
    /// matching live process in the current user session.
    /// </summary>
    internal static bool MatchesPathOrProtectedUnique(Process process, string? expectedExePath, int sameSessionCandidateCount)
    {
        if (string.IsNullOrWhiteSpace(expectedExePath))
            return false;
        var path = TryGetImagePath(process);
        if (path is not null)
            return string.Equals(path, expectedExePath.Trim(), StringComparison.OrdinalIgnoreCase);

        if (sameSessionCandidateCount != 1)
            return false;
        try
        {
            return !process.HasExited;
        }
        catch
        {
            // Anti-cheat protected processes can throw Win32Exception even on HasExited; PID + unique name in same session is still valid.
            return true;
        }
    }

    internal static bool LooksLikeLauncherExecutable(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return false;
        var name = Path.GetFileNameWithoutExtension(exePath);
        return name.Contains("launcher", StringComparison.OrdinalIgnoreCase)
            || name.Contains("bootstrap", StringComparison.OrdinalIgnoreCase)
            || name.Contains("updater", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Locates the running game process for <paramref name="gamePath"/>.
    /// Supports protected anti-cheat processes (unique same-session exe when OpenProcess is denied)
    /// and resolves real sibling render executables when the user configured a launcher executable.
    /// When a launcher executable is configured, waits for the real sibling game binary instead of
    /// binding to the launcher itself.
    /// </summary>
    internal static Process? FindGameProcess(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return null;

        string normalized;
        try { normalized = Path.GetFullPath(gamePath.Trim()); }
        catch { return null; }

        // If the configured executable is a launcher, only bind once its corresponding game binary is running.
        // Never bind to the launcher process itself, otherwise delayed auto-attach stops waiting prematurely.
        if (LooksLikeLauncherExecutable(normalized))
            return FindSiblingGameProcess(normalized);

        var direct = FindSingleProcessByPath(normalized);
        if (direct is not null)
            return direct;

        // If the configured exe isn't running yet, check other official binaries of the SAME known game under its install root
        // (e.g. r5apex.exe profile when r5apex_dx12.exe is launched).
        return FindSiblingGameProcess(normalized);
    }

    private static Process? FindSingleProcessByPath(string expectedExePath)
    {
        var name = Path.GetFileNameWithoutExtension(expectedExePath);
        if (string.IsNullOrWhiteSpace(name))
            return null;

        Process[] procs;
        try { procs = Process.GetProcessesByName(name); }
        catch { return null; }

        if (procs.Length == 0)
            return null;

        var ownSession = -1;
        try
        {
            using var own = Process.GetCurrentProcess();
            ownSession = own.SessionId;
        }
        catch { }

        var sameSessionCount = 0;
        foreach (var p in procs)
        {
            try
            {
                if (ownSession < 0 || p.SessionId == ownSession)
                    sameSessionCount++;
            }
            catch { sameSessionCount++; }
        }

        Process? matched = null;
        try
        {
            // Pass 1: strict readable full-path match always wins.
            foreach (var p in procs)
            {
                if (MatchesPath(p, expectedExePath))
                {
                    matched = p;
                    return matched;
                }
            }
            // Pass 2: protected anti-cheat process fallback when OpenProcess is denied and exe is unique in this session.
            if (sameSessionCount == 1)
            {
                foreach (var p in procs)
                {
                    var inSession = true;
                    try { inSession = ownSession < 0 || p.SessionId == ownSession; } catch { }
                    if (inSession && MatchesPathOrProtectedUnique(p, expectedExePath, sameSessionCount))
                    {
                        matched = p;
                        return matched;
                    }
                }
            }
            return null;
        }
        finally
        {
            foreach (var p in procs)
            {
                if (!ReferenceEquals(p, matched))
                    p.Dispose();
            }
        }
    }

    /// <summary>
    /// Resolves the specific catalog game and its exact install directory root for <paramref name="configuredExePath"/>.
    /// Never climbs into shared library roots and never maps one game's path to another game's executables.
    /// </summary>
    internal static (string InstallRoot, HashSet<string> AllowedProcessNames)? ResolveSiblingScope(string configuredExePath)
    {
        var dir = Path.GetDirectoryName(configuredExePath);
        if (string.IsNullOrWhiteSpace(dir))
            return null;

        var fileName = Path.GetFileName(configuredExePath);
        KnownGame? matchedGame = null;
        string? installRoot = null;

        // 1. Exact executable match in catalog -> lock scope to this exact KnownGame.
        foreach (var game in GameCatalog.All)
        {
            if (game.Executables.Any(e => e.Equals(fileName, StringComparison.OrdinalIgnoreCase)))
            {
                matchedGame = game;
                installRoot = FindMatchingDirectoryAncestor(dir, game.Directories) ?? dir;
                break;
            }
        }

        // 2. Launcher or alternate exe inside a known game's own directory -> match by catalog directory name.
        if (matchedGame is null)
        {
            var current = new DirectoryInfo(dir);
            for (var depth = 0; depth < 4 && current is not null && current.Parent is not null; depth++, current = current.Parent)
            {
                var found = GameCatalog.All.FirstOrDefault(g =>
                    g.Directories.Any(d => d.Equals(current.Name, StringComparison.OrdinalIgnoreCase)));
                if (found is not null)
                {
                    matchedGame = found;
                    installRoot = current.FullName;
                    break;
                }
            }
        }

        if (matchedGame is null || string.IsNullOrWhiteSpace(installRoot))
            return null;

        var allowed = matchedGame.Executables
            .Select(exe => Path.GetFileNameWithoutExtension(exe))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return allowed.Count == 0 ? null : (installRoot, allowed);
    }

    private static string? FindMatchingDirectoryAncestor(string startDir, IReadOnlyList<string> expectedNames)
    {
        var current = new DirectoryInfo(startDir);
        for (var depth = 0; depth < 4 && current is not null && current.Parent is not null; depth++, current = current.Parent)
        {
            if (expectedNames.Any(d => d.Equals(current.Name, StringComparison.OrdinalIgnoreCase)))
                return current.FullName;
        }
        return null;
    }

    private static Process? FindSiblingGameProcess(string configuredExePath)
    {
        var scope = ResolveSiblingScope(configuredExePath);
        if (scope is null)
            return null;

        var (root, allowedNames) = scope.Value;
        var configuredName = Path.GetFileNameWithoutExtension(configuredExePath);
        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        Process[] all;
        try { all = Process.GetProcesses(); }
        catch { return null; }

        Process? matched = null;
        try
        {
            foreach (var p in all)
            {
                string name;
                try { name = p.ProcessName; }
                catch { continue; }
                if (name.Equals(configuredName, StringComparison.OrdinalIgnoreCase) || !allowedNames.Contains(name))
                    continue;
                var img = TryGetImagePath(p);
                if (img is not null && img.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    matched = p;
                    return matched;
                }
            }
            return null;
        }
        finally
        {
            foreach (var p in all)
            {
                if (!ReferenceEquals(p, matched))
                    p.Dispose();
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(int pid, out uint session);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
}
