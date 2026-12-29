using System.Buffers;

namespace FpsTune.Wpf.Services;

public sealed record LiveFpsSnapshot(int Samples, double WindowSeconds, double Fps, double P1Low, bool HasPerFrameMetrics = true);

/// <summary>At most five seconds / 32768 frame times; allocated only while the HUD requests data.</summary>
internal sealed class LiveFrameWindow(Func<long>? milliseconds = null)
{
    private const int Capacity = 32768;
    private readonly object _gate = new();
    private readonly Func<long> _milliseconds = milliseconds ?? (() => Environment.TickCount64);
    private double[]? _frames;
    private int _start, _count;
    private double _total;
    private long _lastFrame;
    private bool _enabled;
    private long _revision;
    private LiveFpsSnapshot? _snapshot;

    internal void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_enabled == enabled) return;
            Volatile.Write(ref _enabled, enabled);
            _frames = null;
            Reset();
        }
    }

    internal void Clear()
    {
        lock (_gate) Reset();
    }

    private void Reset()
    {
        _start = _count = 0; _total = 0; _lastFrame = 0;
        _snapshot = null;
        _revision++;
    }

    internal void Add(double ms)
    {
        if (!Volatile.Read(ref _enabled) || !double.IsFinite(ms) || ms <= 0) return;
        lock (_gate)
        {
            if (!_enabled) return;
            _frames ??= new double[Capacity];
            var now = _milliseconds();
            if (_count > 0 && now - _lastFrame > 3000) Reset();
            while (_count > 0 && (_count == Capacity || _total + ms > 5000))
            {
                _total -= _frames[_start]; _start = (_start + 1) % Capacity; _count--;
                if (_count == 0) _total = 0;
            }
            _frames[(_start + _count) % Capacity] = ms; _count++; _total += ms;
            _lastFrame = now;
            _snapshot = null;
            _revision++;
        }
    }

    internal LiveFpsSnapshot? Read()
    {
        double[] values; double total; int count; long revision;
        lock (_gate)
        {
            if (!_enabled || _count < 30 || _milliseconds() - _lastFrame > 3000) return null;
            if (_snapshot is not null) return _snapshot;
            revision = _revision;
            count = _count;
            total = _total;
            values = ArrayPool<double>.Shared.Rent(count);
            var first = Math.Min(count, Capacity - _start);
            Array.Copy(_frames!, _start, values, 0, first);
            if (first < count) Array.Copy(_frames!, 0, values, first, count - first);
        }
        try
        {
            // Sorting must not hold up the frame reader. Never cache a result across a reset or append.
            Array.Sort(values, 0, count);
            var snapshot = new LiveFpsSnapshot(count, total / 1000, count * 1000 / total,
                1000 / values[Math.Min((int)Math.Floor(count * .99), count - 1)]);
            lock (_gate)
                if (revision == _revision) _snapshot = snapshot;
            return snapshot;
        }
        finally { ArrayPool<double>.Shared.Return(values); }
    }
}

/// <summary>
/// Rolling average present-rate window for DXGI Desktop Duplication fallback.
/// Sums real (elapsedMs, accumulatedFrames) batches without fabricating synthetic per-frame 1% Low percentiles.
/// </summary>
internal sealed class DesktopRateWindow(Func<long>? milliseconds = null)
{
    private const int Capacity = 2048;
    private readonly object _gate = new();
    private readonly Func<long> _milliseconds = milliseconds ?? (() => Environment.TickCount64);
    private readonly (double ElapsedMs, uint Frames)[] _batches = new (double, uint)[Capacity];
    private int _start, _count;
    private double _totalMs;
    private long _totalFrames;
    private long _lastUpdate;
    private bool _enabled;

    internal void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_enabled == enabled) return;
            _enabled = enabled; _start = _count = 0; _totalMs = 0; _totalFrames = 0; _lastUpdate = 0;
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _start = _count = 0; _totalMs = 0; _totalFrames = 0; _lastUpdate = 0;
        }
    }

    internal void Add(double elapsedMs, uint frames)
    {
        if (!Volatile.Read(ref _enabled) || !double.IsFinite(elapsedMs) || elapsedMs <= 0 || frames == 0) return;
        lock (_gate)
        {
            if (!_enabled) return;
            var now = _milliseconds();
            if (_count > 0 && now - _lastUpdate > 3000) { _start = _count = 0; _totalMs = 0; _totalFrames = 0; }
            while (_count > 0 && (_count == Capacity || _totalMs + elapsedMs > 5000))
            {
                var old = _batches[_start];
                _totalMs -= old.ElapsedMs;
                _totalFrames -= old.Frames;
                _start = (_start + 1) % Capacity;
                _count--;
                if (_count == 0) { _totalMs = 0; _totalFrames = 0; }
            }
            _batches[(_start + _count) % Capacity] = (elapsedMs, frames);
            _count++;
            _totalMs += elapsedMs;
            _totalFrames += frames;
            _lastUpdate = now;
        }
    }

    internal LiveFpsSnapshot? Read()
    {
        lock (_gate)
        {
            if (!_enabled || _totalFrames < 15 || _totalMs < 200 || _milliseconds() - _lastUpdate > 3000)
                return null;
            var fps = _totalFrames * 1000.0 / _totalMs;
            return new((int)Math.Min(_totalFrames, int.MaxValue), _totalMs / 1000.0, fps, 0, HasPerFrameMetrics: false);
        }
    }
}
