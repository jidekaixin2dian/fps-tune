using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FpsTune.Wpf.Services;

/// <summary>
/// Pure read-only DXGI Desktop Duplication monitor for live HUD fallback when PresentMon ETW
/// is unavailable (e.g., standard non-admin launch or blocked ETW events).
/// Uses zero injection, zero admin rights, and never fabricates refresh-rate FPS on static screens:
/// only emits frame intervals when DXGI reports real desktop presents (LastPresentTime &gt; 0 and AccumulatedFrames &gt; 0).
/// Always labeled honestly in the UI as screen-output FPS rather than per-process game render FPS.
/// </summary>
internal sealed class DxgiScreenFpsMonitor : IDisposable
{
    private const uint D3dDriverTypeUnknown = 0;
    private const uint D3d11SdkVersion = 7;
    private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);
    private const int DxgiErrorAccessLost = unchecked((int)0x887A0026);
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const uint MonitorDefaultToPrimary = 1;
    private const uint MonitorDefaultToNearest = 2;

    private static readonly Guid IidIdxgifactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidIdxgiOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");

    private readonly Action<double, uint> _onPresentBatch;
    private readonly Action<bool>? _onAvailabilityChanged;
    private readonly Action? _onMonitorChanged;
    private readonly CancellationTokenSource _cts = new();
    private Task? _worker;
    private int _disposed;
    private bool? _healthy;

    internal bool IsHealthy => _healthy == true;

    internal DxgiScreenFpsMonitor(
        Action<double, uint> onPresentBatch,
        Action<bool>? onAvailabilityChanged = null,
        Action? onMonitorChanged = null)
    {
        _onPresentBatch = onPresentBatch;
        _onAvailabilityChanged = onAvailabilityChanged;
        _onMonitorChanged = onMonitorChanged;
    }

    internal void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || _worker is not null)
            return;
        var token = _cts.Token;
        _worker = Task.Run(() => RunLoop(token));
    }

    /// <summary>
    /// Converts two consecutive DXGI QPC LastPresentTime timestamps plus AccumulatedFrames
    /// into an honest elapsed-ms + present-count batch (without synthesizing fake equal per-frame intervals).
    /// </summary>
    internal static bool TryComputePresentBatch(long previousPresentQpc, long currentPresentQpc, uint accumulatedFrames, long qpcFrequency,
        out double elapsedMs, out uint frames)
    {
        elapsedMs = 0;
        frames = 0;
        if (currentPresentQpc <= 0 || accumulatedFrames == 0 || qpcFrequency <= 0 || previousPresentQpc <= 0)
            return false;
        var deltaTicks = currentPresentQpc - previousPresentQpc;
        if (deltaTicks <= 0)
            return false;

        var totalMs = deltaTicks * 1000.0 / qpcFrequency;
        if (!double.IsFinite(totalMs) || totalMs <= 0 || totalMs > 2500.0)
            return false;

        // Never silently clamp accumulatedFrames (which would under-report FPS); discard unreasonable overflows instead.
        if (accumulatedFrames > 1000u)
            return false;
        var avgPerFrameMs = totalMs / accumulatedFrames;
        if (!double.IsFinite(avgPerFrameMs) || avgPerFrameMs < 0.5 || avgPerFrameMs > 1000.0)
            return false;

        elapsedMs = totalMs;
        frames = accumulatedFrames;
        return true;
    }

    private void RunLoop(CancellationToken ct)
    {
        var frequency = Stopwatch.Frequency;
        var backoffMs = 400;
        nint currentMonitor = 0;

        while (!ct.IsCancellationRequested)
        {
            nint factory = 0, adapter = 0, output = 0, output1 = 0, device = 0, context = 0, duplication = 0;
            try
            {
                var targetMonitor = ResolveTargetMonitor();
                var iidFactory = IidIdxgifactory1;
                var hr = CreateDXGIFactory1(ref iidFactory, out factory);
                if (hr < 0 || factory == 0)
                {
                    SetHealthy(false);
                    if (WaitDelay(ref backoffMs, ct)) continue;
                    break;
                }

                if (!TryFindOutputForMonitor(factory, targetMonitor, out adapter, out output, out currentMonitor))
                {
                    SetHealthy(false);
                    if (WaitDelay(ref backoffMs, ct)) continue;
                    break;
                }

                hr = D3D11CreateDevice(adapter, D3dDriverTypeUnknown, 0, 0, 0, 0, D3d11SdkVersion, out device, out _, out context);
                if (hr < 0 || device == 0)
                {
                    SetHealthy(false);
                    if (WaitDelay(ref backoffMs, ct)) continue;
                    break;
                }

                var iidOut1 = IidIdxgiOutput1;
                hr = QueryInterface(output, ref iidOut1, out output1);
                if (hr < 0 || output1 == 0)
                {
                    SetHealthy(false);
                    if (WaitDelay(ref backoffMs, ct)) continue;
                    break;
                }

                hr = DuplicateOutput(output1, device, out duplication);
                if (hr < 0 || duplication == 0)
                {
                    SetHealthy(false);
                    if (WaitDelay(ref backoffMs, ct)) continue;
                    break;
                }

                SetHealthy(true);
                backoffMs = 400;
                long lastPresentQpc = 0;
                var lastMonitorCheck = Environment.TickCount64;

                while (!ct.IsCancellationRequested)
                {
                    var nowTick = Environment.TickCount64;
                    if (nowTick - lastMonitorCheck >= 2000)
                    {
                        lastMonitorCheck = nowTick;
                        var activeMonitor = ResolveTargetMonitor();
                        if (activeMonitor != 0 && currentMonitor != 0 && activeMonitor != currentMonitor)
                        {
                            try { _onMonitorChanged?.Invoke(); } catch { }
                            break; // Foreground moved to a different monitor; clear window and rebind cleanly.
                        }
                    }

                    nint desktopResource = 0;
                    hr = AcquireNextFrame(duplication, 100, out var info, out desktopResource);
                    if (hr == DxgiErrorWaitTimeout)
                        continue;
                    if (hr == DxgiErrorAccessLost || hr < 0)
                        break;

                    try
                    {
                        if (info.LastPresentTime > 0 && info.AccumulatedFrames > 0)
                        {
                            if (TryComputePresentBatch(lastPresentQpc, info.LastPresentTime, info.AccumulatedFrames, frequency, out var elapsedMs, out var frames))
                                _onPresentBatch(elapsedMs, frames);
                            lastPresentQpc = info.LastPresentTime;
                        }
                    }
                    finally
                    {
                        SafeRelease(ref desktopResource);
                        _ = ReleaseFrame(duplication);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                SetHealthy(false);
            }
            finally
            {
                SafeRelease(ref duplication);
                SafeRelease(ref output1);
                SafeRelease(ref output);
                SafeRelease(ref context);
                SafeRelease(ref device);
                SafeRelease(ref adapter);
                SafeRelease(ref factory);
            }

            if (!WaitDelay(ref backoffMs, ct))
                break;
        }
        SetHealthy(false);
    }

    private void SetHealthy(bool healthy)
    {
        if (_healthy == healthy) return;
        _healthy = healthy;
        try { _onAvailabilityChanged?.Invoke(healthy); } catch { }
    }

    private static bool WaitDelay(ref int backoffMs, CancellationToken ct)
    {
        try
        {
            if (ct.WaitHandle.WaitOne(backoffMs))
                return false;
            backoffMs = Math.Min(backoffMs * 2, 2500);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private static nint ResolveTargetMonitor()
    {
        var fg = GetForegroundWindow();
        if (fg != 0)
        {
            var m = MonitorFromWindow(fg, MonitorDefaultToNearest);
            if (m != 0) return m;
        }
        return MonitorFromWindow(0, MonitorDefaultToPrimary);
    }

    private static bool TryFindOutputForMonitor(nint factory, nint targetMonitor, out nint matchedAdapter, out nint matchedOutput, out nint matchedMonitor)
    {
        matchedAdapter = 0;
        matchedOutput = 0;
        matchedMonitor = 0;

        nint fallbackAdapter = 0;
        nint fallbackOutput = 0;
        nint fallbackMonitor = 0;

        for (uint adapterIndex = 0; ; adapterIndex++)
        {
            var hr = EnumAdapters1(factory, adapterIndex, out var adapter);
            if (hr == DxgiErrorNotFound || hr < 0 || adapter == 0)
                break;

            var keptAdapter = false;
            for (uint outputIndex = 0; ; outputIndex++)
            {
                hr = EnumOutputs(adapter, outputIndex, out var output);
                if (hr == DxgiErrorNotFound || hr < 0 || output == 0)
                    break;

                if (GetOutputDesc(output, out var desc) >= 0 && desc.AttachedToDesktop != 0)
                {
                    if (targetMonitor != 0 && desc.Monitor == targetMonitor)
                    {
                        SafeRelease(ref fallbackOutput);
                        if (fallbackAdapter != adapter)
                            SafeRelease(ref fallbackAdapter);
                        else
                            fallbackAdapter = 0;
                        matchedAdapter = adapter;
                        matchedOutput = output;
                        matchedMonitor = desc.Monitor;
                        return true;
                    }
                    if (fallbackOutput == 0)
                    {
                        fallbackAdapter = adapter;
                        fallbackOutput = output;
                        fallbackMonitor = desc.Monitor;
                        keptAdapter = true;
                        continue;
                    }
                }
                SafeRelease(ref output);
            }
            if (!keptAdapter)
                SafeRelease(ref adapter);
        }

        if (fallbackOutput != 0)
        {
            matchedAdapter = fallbackAdapter;
            matchedOutput = fallbackOutput;
            matchedMonitor = fallbackMonitor;
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _cts.Cancel(); } catch { }
        try { _worker?.Wait(TimeSpan.FromSeconds(1)); } catch { }
        if (_worker is { IsCompleted: false } worker)
        {
            // A stalled native call may outlive the bounded wait. Keep the wait handle alive
            // until that worker has released its COM objects and stopped using the token.
            _ = worker.ContinueWith(completed =>
            {
                if (completed.Exception is { } error) ErrorLog.Write("hud-dxgi", error);
                _cts.Dispose();
            }, TaskScheduler.Default);
        }
        else _cts.Dispose();
    }

    private static void SafeRelease(ref nint comPtr)
    {
        if (comPtr == 0) return;
        try { Marshal.Release(comPtr); } catch { }
        comPtr = 0;
    }

    private static TDelegate VTableDelegate<TDelegate>(nint comPtr, int slot) where TDelegate : Delegate
    {
        var vtable = Marshal.ReadIntPtr(comPtr);
        var fnPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(fnPtr);
    }

    // COM vtable calls (exact Windows SDK dxgi.h / dxgi1_2.h indices)
    private static int QueryInterface(nint ptr, ref Guid iid, out nint result)
        => VTableDelegate<QueryInterfaceDelegate>(ptr, 0)(ptr, ref iid, out result);

    private static int EnumAdapters1(nint factory, uint index, out nint adapter)
        => VTableDelegate<EnumAdapters1Delegate>(factory, 12)(factory, index, out adapter);

    private static int EnumOutputs(nint adapter, uint index, out nint output)
        => VTableDelegate<EnumOutputsDelegate>(adapter, 7)(adapter, index, out output);

    private static int GetOutputDesc(nint output, out DxgiOutputDesc desc)
        => VTableDelegate<GetOutputDescDelegate>(output, 7)(output, out desc);

    private static int DuplicateOutput(nint output1, nint device, out nint duplication)
        => VTableDelegate<DuplicateOutputDelegate>(output1, 22)(output1, device, out duplication);

    private static int AcquireNextFrame(nint duplication, uint timeoutMs, out DxgiOutduplFrameInfo frameInfo, out nint desktopResource)
        => VTableDelegate<AcquireNextFrameDelegate>(duplication, 8)(duplication, timeoutMs, out frameInfo, out desktopResource);

    private static int ReleaseFrame(nint duplication)
        => VTableDelegate<ReleaseFrameDelegate>(duplication, 14)(duplication);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceDelegate(nint thisPtr, ref Guid riid, out nint ppvObject);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(nint thisPtr, uint adapter, out nint ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumOutputsDelegate(nint thisPtr, uint output, out nint ppOutput);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetOutputDescDelegate(nint thisPtr, out DxgiOutputDesc desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DuplicateOutputDelegate(nint thisPtr, nint device, out nint ppOutputDuplication);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AcquireNextFrameDelegate(nint thisPtr, uint timeoutInMilliseconds, out DxgiOutduplFrameInfo pFrameInfo, out nint ppDesktopResource);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReleaseFrameDelegate(nint thisPtr);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiOutputDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public NativeRect DesktopCoordinates;
        public int AttachedToDesktop;
        public uint Rotation;
        public nint Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiOutduplFrameInfo
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public int PointerX;
        public int PointerY;
        public int PointerVisible;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out nint ppFactory);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        nint pAdapter, uint driverType, nint software, uint flags,
        nint pFeatureLevels, uint featureLevels, uint sdkVersion,
        out nint ppDevice, out uint pFeatureLevel, out nint ppImmediateContext);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);
}
