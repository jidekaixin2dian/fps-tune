using System.Runtime.InteropServices;

namespace FpsTune.Wpf.Services;

internal static class WindowsBootSession
{
    internal static Func<Guid>? ReadOverride { get; set; }

    // Compare Windows boot sessions. Never infer a restart from wall-clock time, process
    // lifetime, sleep or a change of PID. Failure to query is a non-resumable state.
    internal static Guid Read()
    {
        if (ReadOverride is { } read) return read();
        try
        {
            const int systemBootEnvironmentInformation = 90;
            return NtQuerySystemInformation(systemBootEnvironmentInformation, out var info, 32, out _) == 0
                ? info.BootIdentifier : Guid.Empty;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return Guid.Empty; }
    }

    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private struct BootInfo { internal Guid BootIdentifier; }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int type, out BootInfo info, int size, out int written);
}
