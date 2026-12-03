using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace FpsTune.Wpf.Services;

/// <summary>
/// 托盘常驻时的进程内存回收：窗口隐藏进托盘后，压缩托管堆并释放未使用的工作集页。
/// 不退出主进程、不中断托盘菜单/全局热键/高精度计时器/滤镜守护，恢复主窗零冷启动。
/// 正在录制性能会话时自动跳过，避免 GC 停顿干扰帧时间采样。
/// </summary>
internal static class MemoryTrimService
{
    /// <summary>测试注入点：替换原生工作集裁剪调用，便于验证触发时机与录制避让。</summary>
    internal static Action? TrimWorkingSetOverride { get; set; }

    private static int _trimInProgress;

    internal static bool TryTrimForTray(bool isRecording = false, CancellationToken token = default)
    {
        if (isRecording || token.IsCancellationRequested || Interlocked.Exchange(ref _trimInProgress, 1) != 0) return false;
        try
        {
            if (token.IsCancellationRequested) return false;
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            if (token.IsCancellationRequested) return false;

            if (TrimWorkingSetOverride is { } hook)
            {
                hook();
                return true;
            }
            return TrimCurrentProcessWorkingSet();
        }
        catch
        {
            return false;
        }
        finally { Interlocked.Exchange(ref _trimInProgress, 0); }
    }

    internal static bool TrimCurrentProcessWorkingSet()
    {
        var handle = GetCurrentProcess();
        if (K32EmptyWorkingSet(handle))
            return true;
        return SetProcessWorkingSetSizeEx(handle, (nint)(-1), (nint)(-1), 0);
    }

    internal static long CurrentWorkingSetBytes()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return process.WorkingSet64;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32EmptyWorkingSet(nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize, uint flags);
}
