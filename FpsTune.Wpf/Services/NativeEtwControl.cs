using System.Runtime.InteropServices;

namespace FpsTune.Wpf.Services;

/// <summary>
/// Graceful ETW trace session control via advapi32 ControlTraceW.
/// Stopping a named PresentMon session before killing the child process allows PresentMon
/// to flush buffered CSV lines to stdout and prevents leaked kernel ETW sessions.
/// </summary>
internal static class NativeEtwControl
{
    private const uint EventTraceControlStop = 1;
    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const int NameBufferChars = 512;

    // sizeof(EVENT_TRACE_PROPERTIES): Wnode(48) + 14*DWORD(56) + HANDLE LoggerThreadId(8 on x64 / 4 on x86)
    // + DWORD LogFileNameOffset(4) + DWORD LoggerNameOffset(4) = 120 on x64, 116 on x86.
    internal static int PropertiesSize => IntPtr.Size == 8 ? 120 : 116;
    internal static int LogFileNameOffsetField => PropertiesSize - 8;
    internal static int LoggerNameOffsetField => PropertiesSize - 4;

    internal static Func<string, bool>? StopSessionOverride { get; set; }

    /// <summary>
    /// Attempts to stop an active ETW trace session by name.
    /// Returns true if the session was stopped cleanly; never throws on missing session or insufficient privileges.
    /// </summary>
    internal static bool StopSession(string sessionName)
    {
        if (string.IsNullOrWhiteSpace(sessionName))
            return false;
        if (StopSessionOverride is { } probe)
            return probe(sessionName);
        return StopSessionRaw(sessionName) == 0;
    }

    /// <summary>Invokes ControlTraceW(STOP) and returns the raw Win32 status code (0 = stopped, 4201 = not found).</summary>
    internal static uint StopSessionRaw(string sessionName)
    {
        if (string.IsNullOrWhiteSpace(sessionName))
            return 87; // ERROR_INVALID_PARAMETER

        var headerSize = PropertiesSize;
        var totalBytes = headerSize + (NameBufferChars * 2 * 2);
        var buffer = Marshal.AllocHGlobal(totalBytes);
        try
        {
            for (var i = 0; i < totalBytes; i++)
                Marshal.WriteByte(buffer, i, 0);

            // WNODE_HEADER.BufferSize (offset 0) & WNODE_HEADER.Flags (offset 44)
            Marshal.WriteInt32(buffer, 0, totalBytes);
            Marshal.WriteInt32(buffer, 44, unchecked((int)WnodeFlagTracedGuid));
            // EVENT_TRACE_PROPERTIES.LogFileNameOffset (112 on x64) & LoggerNameOffset (116 on x64)
            Marshal.WriteInt32(buffer, LogFileNameOffsetField, headerSize + (NameBufferChars * 2));
            Marshal.WriteInt32(buffer, LoggerNameOffsetField, headerSize);

            return ControlTraceW(0, sessionName, buffer, EventTraceControlStop);
        }
        catch
        {
            return uint.MaxValue;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ControlTraceW(ulong traceHandle, string instanceName, nint properties, uint controlCode);
}
