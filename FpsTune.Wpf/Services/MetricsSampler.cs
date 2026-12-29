using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace FpsTune.Wpf.Services;

/// <summary>一次指标采样。null 表示该指标本轮不可用（原因见 UnavailableReasons）。</summary>
public sealed record MetricSample(
    DateTime Timestamp,
    double? CpuPercent,
    double? MemoryPercent,
    double? GpuPercent,
    double? VramUsedBytes,
    double? VramTotalBytes);

/// <summary>
/// 可释放、实例拥有的本地性能采样内核：CPU / 内存 / GPU 利用率 / GPU 专用显存。
/// 全部只读性能数据（性能计数器 + GlobalMemoryStatusEx + 显示类注册表键），
/// 不需要管理员权限，不触碰任何游戏进程，不读进程路径或进程内存。
///
/// 生命周期归调用方所有：Start/Stop 可重复，Dispose 释放全部计数器与计时器；
/// 缓冲区有界（capacity），不会无限增长。
/// </summary>
public sealed class MetricsSampler : ISessionSampler
{
    private TimeSpan _interval;
    private readonly int _capacity;
    private DispatcherTimer? _timer;
    private readonly List<MetricSample> _buffer = new();
    private readonly Dictionary<string, string> _unavailable = new();
    private IReadOnlyDictionary<string, string> _publishedReasons = new Dictionary<string, string>();
    private readonly object _counterGate = new();
    private readonly object _publicationGate = new();
    // Capture/diagnostics call SampleOnce on pooled threads. Only a UI consumer needs a dispatcher.
    private Dispatcher? _dispatcher = CurrentUiDispatcher();
    private readonly Func<MetricSample>? _readOverride;
    private Func<DateTime>? _sessionTimestamp;
    private int _sampling;
    private int _generation;
    private double? _publishedVramTotal;

    private PerformanceCounter? _cpu;
    private bool _cpuPrimed;
    private Dictionary<string, CounterSample> _gpuPrevious = new(StringComparer.Ordinal);
    private double? _vramTotalBytes;
    private bool _vramTotalQueried;
    private int _disposed;

    private static Dispatcher? CurrentUiDispatcher()
    {
        if (!OperatingSystem.IsWindows() || Dispatcher.FromThread(Thread.CurrentThread) is not { } current)
            return null;
        // A DispatcherObject can create a dispatcher on a worker that never pumps.
        // Only a WPF synchronization context, Application or explicit Start owns publication.
        return SynchronizationContext.Current is DispatcherSynchronizationContext ||
            ReferenceEquals(current, System.Windows.Application.Current?.Dispatcher) ? current : null;
    }

    /// <summary>定时采样和有所属 Dispatcher 的异步采样在其上发布。独立后台读取不创建消息循环。</summary>
    public event Action<MetricSample>? Sampled;
    internal bool HasSubscribers => Sampled is not null;

    internal void PublishExternal(MetricSample sample, IReadOnlyDictionary<string, string> reasons)
        => Publish(sample, reasons);

    public MetricsSampler(TimeSpan? interval = null, int capacity = 600)
        : this(interval, capacity, null) { }

    internal MetricsSampler(TimeSpan? interval, int capacity, Func<MetricSample>? readOverride)
    {
        _readOverride = readOverride;
        _interval = interval ?? TimeSpan.FromSeconds(1);
        _capacity = Math.Max(1, capacity);
        // 计时器不随构造创建：实例可能在后台线程构造（如诊断导出只用 SampleOnce），
        // 那种 Dispatcher 永远不会泵，构造期建计时器会得到永不 tick 的摆设。
        // 改为 Start() 时在调用线程上创建——Start 必须在 UI 线程调用。
    }

    /// <summary>采样间隔。</summary>
    public TimeSpan Interval => _interval;
    internal void SetInterval(TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        _interval = interval;
        if (_timer is not null) _timer.Interval = interval;
    }

    /// <summary>是否正在采样。</summary>
    public bool IsRunning => _timer?.IsEnabled == true;

    /// <summary>有界历史缓冲（最多 capacity 个样本，FIFO 淘汰）。</summary>
    public IReadOnlyList<MetricSample> Buffer => _buffer;

    /// <summary>各指标最近一次不可用的原因（键：cpu/mem/gpu/vram/vram-total）。</summary>
    public IReadOnlyDictionary<string, string> UnavailableReasons => _publishedReasons;

    /// <summary>GPU 专用显存容量（字节）；0 = 未能可靠取得。</summary>
    public double? VramTotalBytes => _publishedVramTotal;

    void ISessionSampler.Start(Func<DateTime> timestamp)
    {
        _sessionTimestamp = timestamp;
        Start();
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (IsRunning) return;
        if (_timer is null)
        {
            var timer = new DispatcherTimer { Interval = _interval };
            Volatile.Write(ref _dispatcher, timer.Dispatcher);
            timer.Tick += async (_, _) => await SampleOnceAsync();
            _timer = timer;
        }
        _timer.Start();
        _ = SampleOnceAsync();
    }

    public void Stop()
    {
        _timer?.Stop();
        Interlocked.Increment(ref _generation);
    }

    /// <summary>立即采样一次并写入缓冲、触发 Sampled。</summary>
    public MetricSample SampleOnce()
    {
        lock (_counterGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var sample = ReadSample();
            Publish(sample, new Dictionary<string, string>(_unavailable));
            return sample;
        }
    }

    /// <summary>后台读取计数器；最多一轮在途，停止/释放后丢弃迟到结果。</summary>
    public async Task SampleOnceAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.CompareExchange(ref _sampling, 1, 0) != 0)
            return;
        var generation = Volatile.Read(ref _generation);
        try
        {
            // CurrentDispatcher creates a dispatcher if none exists. A standalone worker
            // has no message pump and would wait forever for its own queued callback.
            if (_dispatcher is null && CurrentUiDispatcher() is { } owner)
                Interlocked.CompareExchange(ref _dispatcher, owner, null);
            var result = await Task.Run(() =>
            {
                lock (_counterGate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || generation != Volatile.Read(ref _generation))
                        return ((MetricSample?)null, new Dictionary<string, string>());
                    return ((MetricSample?)ReadSample(), new Dictionary<string, string>(_unavailable));
                }
            }).ConfigureAwait(false);
            if (result.Item1 is null) return;
            void Commit()
            {
                if (Volatile.Read(ref _disposed) == 0 && generation == Volatile.Read(ref _generation))
                    Publish(result.Item1, result.Item2);
            }
            var dispatcher = Volatile.Read(ref _dispatcher);
            if (dispatcher is null) Commit();
            else if (!dispatcher.HasShutdownStarted) await dispatcher.InvokeAsync(Commit);
        }
        catch (OperationCanceledException) when (_dispatcher?.HasShutdownStarted == true) { }
        finally { Interlocked.Exchange(ref _sampling, 0); }
    }

    // A capture owns its sampler. It needs a single reading, without a second history or UI publication.
    internal MetricSample ReadContext(bool includeGpu)
    {
        lock (_counterGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return ReadSample(includeGpu);
        }
    }

    private MetricSample ReadSample(bool includeGpu = true)
    {
        if (_readOverride is not null)
        {
            var sample = _readOverride();
            return includeGpu ? sample : sample with { GpuPercent = null, VramUsedBytes = null, VramTotalBytes = null };
        }
        var now = _sessionTimestamp?.Invoke() ?? DateTime.Now;
        var vramUsed = includeGpu ? ReadVramUsedBytes() : null;

        return new MetricSample(
            now,
            ReadCpuPercent(),
            ReadMemoryPercent(),
            includeGpu ? ReadGpuPercent() : null,
            vramUsed,
            includeGpu ? ReadVramTotalBytes() : null);
    }

    // 单独取整机 GPU 数据，不启动计时器，也不打开 CPU 计数器。
    // 多卡下注册表容量不一定对应在线适配器集合，只报告计数器提供的专用显存用量。
    internal MetricSample ReadGpuOnly() =>
        new(DateTime.Now, null, null, ReadGpuPercent(), ReadVramUsedBytes(), null);

    private void Publish(MetricSample sample, IReadOnlyDictionary<string, string> reasons)
    {
        // Dispose must not wait on the driver lock. Serialize just the short commit with disposal.
        lock (_publicationGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _publishedReasons = reasons;
            _publishedVramTotal = sample.VramTotalBytes;
            _buffer.Add(sample);
            if (_buffer.Count > _capacity) _buffer.RemoveAt(0);
        }

        foreach (var subscriber in Delegate.EnumerateInvocationList(Sampled))
        {
            if (Volatile.Read(ref _disposed) != 0) break;
            try { subscriber(sample); }
            catch { /* A failing preview must not starve the remaining consumers. */ }
        }
    }

    public void ClearBuffer()
    {
        lock (_publicationGate) _buffer.Clear();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Stop();
        Sampled = null;
        lock (_publicationGate)
        {
            _buffer.Clear();
            _publishedReasons = new Dictionary<string, string>();
            _publishedVramTotal = null;
        }
        // 不能在 UI 线程等待一次慢的驱动查询结束；计数器只在后台锁内释放。
        _ = Task.Run(() =>
        {
            lock (_counterGate)
            {
                _cpu?.Dispose();
                _cpu = null;
                _gpuPrevious.Clear();
                _unavailable.Clear();
            }
        });
    }

    // ---------- 各指标读取 ----------

    private double? ReadCpuPercent()
    {
        try
        {
            _cpu ??= new PerformanceCounter("Processor", "% Processor Time", "_Total", readOnly: true);
            var v = _cpu.NextValue();
            if (!_cpuPrimed)
            {
                // 首次 NextValue 恒为 0，仅作基线
                _cpuPrimed = true;
                return SetReason("cpu", "首次采样仅作基线");
            }
            _unavailable.Remove("cpu");
            return Math.Clamp(v, 0, 100);
        }
        catch (Exception ex)
        {
            _cpu?.Dispose();
            _cpu = null;
            _cpuPrimed = false;
            return SetReason("cpu", "CPU 计数器不可用：" + ex.Message);
        }
    }

    private double? ReadMemoryPercent()
    {
        try
        {
            var st = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref st))
                return SetReason("mem", "内存状态查询失败");
            _unavailable.Remove("mem");
            return st.dwMemoryLoad;
        }
        catch (Exception ex)
        {
            return SetReason("mem", "内存状态不可用：" + ex.Message);
        }
    }

    private double? ReadGpuPercent()
    {
        try
        {
            var current = ReadCategorySamples("GPU Engine", "Utilization Percentage");
            var aggregated = GpuCounterMath.AggregateGpuUtilization(
                GpuCounterMath.CalculateRates(current, _gpuPrevious));
            _gpuPrevious = current;
            if (aggregated is null)
            {
                return SetReason("gpu", current.Count == 0
                    ? "系统未提供 GPU Engine 性能计数器"
                    : "GPU 正在建立采样基线，或当前实例尚无有效读数");
            }
            _unavailable.Remove("gpu");
            return aggregated;
        }
        catch (Exception ex)
        {
            _gpuPrevious.Clear();
            return SetReason("gpu", "GPU 计数器不可用：" + ex.Message);
        }
    }

    private double? ReadVramUsedBytes()
    {
        try
        {
            // Dedicated Usage 是当前字节数，不是两次读数相减的利用率，无需抛弃首个读数。
            var values = ReadCategorySamples("GPU Adapter Memory", "Dedicated Usage");
            var total = GpuCounterMath.AggregateAdapterDedicatedBytes(
                values.Select(pair => (pair.Key, (double)pair.Value.RawValue)));
            if (total is null)
            {
                return SetReason("vram", "系统未提供有效的专用显存读数");
            }
            _unavailable.Remove("vram");
            return total;
        }
        catch (Exception ex) { return SetReason("vram", "显存计数器不可用：" + ex.Message); }
    }

    private double? ReadVramTotalBytes()
    {
        if (_vramTotalQueried)
            return _vramTotalBytes > 0 ? _vramTotalBytes : null;
        _vramTotalQueried = true;
        try
        {
            _vramTotalBytes = VramCapacityQuery.ReadTotalBytes();
            if (_vramTotalBytes <= 0)
                SetReason("vram-total", "无法从注册表读取显卡显存容量");
            else
                _unavailable.Remove("vram-total");
        }
        catch (Exception ex)
        {
            _vramTotalBytes = 0;
            SetReason("vram-total", "显存容量读取失败：" + ex.Message);
        }
        return _vramTotalBytes > 0 ? _vramTotalBytes : null;
    }

    // ReadCategory takes one snapshot for all instances. NextValue per GPU instance
    // repeatedly reads the same large category and creates hundreds of native handles.
    private static Dictionary<string, CounterSample> ReadCategorySamples(string category, string counter)
    {
        var data = new PerformanceCounterCategory(category).ReadCategory()[counter];
        return data.Values.Cast<InstanceData>()
            .ToDictionary(instance => instance.InstanceName, instance => instance.Sample, StringComparer.Ordinal);
    }

    private double? SetReason(string key, string reason)
    {
        _unavailable[key] = reason;
        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }
}

/// <summary>
/// 显存容量查询：注册表显示类键的 HardwareInformation.qwMemorySize，
/// 按 MatchingDeviceId 去重后求和。只读，取不到时返回 0。
/// </summary>
public static class VramCapacityQuery
{
    public static long ReadTotalBytes()
    {
        const string classPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(
            Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(classPath);
        if (key is null)
            return 0;
        foreach (var sub in key.GetSubKeyNames())
        {
            if (sub.Length != 4 || !sub.StartsWith("00", StringComparison.Ordinal))
                continue;
            using var sk = key.OpenSubKey(sub);
            if (sk is null)
                continue;
            var matchId = sk.GetValue("MatchingDeviceId")?.ToString() ?? sub;
            if (!seen.Add(matchId))
                continue;
            var mem = sk.GetValue("HardwareInformation.qwMemorySize");
            long bytes = mem switch
            {
                long l when l > 0 => l,
                int i when i > 0 => i,
                _ => 0
            };
            total += bytes;
        }
        return total;
    }
}
