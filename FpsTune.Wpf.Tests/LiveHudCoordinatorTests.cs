using System.Threading.Channels;
using FpsTune.Wpf.Services;
using Xunit;
using Monitor = FpsTune.Wpf.Services.LiveHudFpsMonitor;

namespace FpsTune.Wpf.Tests;

public sealed class LiveHudCoordinatorTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Diagnostic_stream_drains_oversized_lines_and_classifies_the_final_unterminated_line()
    {
        var messages = new List<string>();
        await LiveFrameStream.ReadDiagnosticsAsync(new StringReader(new string('x', 200000) + "\n\npermission denied"),
            messages.Add);
        Assert.Equal(2, messages.Count);
        Assert.Equal(4096, messages[0].Length);
        Assert.Equal("permission denied", messages[1]);
    }

    private sealed class Reader : Monitor.IRenderCapture
    {
        public bool HasExited { get; set; }
        public int Disposals;
        public int Aborts;
        public void Abort() => Interlocked.Increment(ref Aborts);
        public Action? OnDispose;
        public void Dispose()
        {
            Interlocked.Increment(ref Disposals);
            OnDispose?.Invoke();
        }
    }

    private sealed class Drive
    {
        private readonly Channel<TaskCompletionSource> _steps = Channel.CreateUnbounded<TaskCompletionSource>();
        private TaskCompletionSource? _pending;
        public long Now;
        public Monitor.Target? Target = new(110, 1, "Friendly name", "game");
        public List<(Reader Reader, Monitor.RenderCallbacks Input)> Render { get; } = [];
        public List<(Reader Reader, Monitor.DesktopCallbacks Input)> Desktop { get; } = [];

        public Monitor Create() => new(new(() => Target,
            (_, input, _) => { var reader = new Reader(); Render.Add((reader, input)); return reader; },
            input => { var reader = new Reader(); Desktop.Add((reader, input)); return reader; },
            () => Now, async token =>
            {
                var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _steps.Writer.TryWrite(pending);
                await pending.Task.WaitAsync(token);
            }));

        public async Task Next(long now)
        {
            Now = now;
            _pending?.TrySetResult();
            _pending = await _steps.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        }
    }

    [Fact]
    public async Task Denied_etw_cannot_restart_on_the_same_tick_and_late_callbacks_cannot_change_fallback()
    {
        var drive = new Drive();
        using var monitor = drive.Create();
        monitor.Start();
        monitor.Start();
        await drive.Next(0);
        var render = Assert.Single(drive.Render);
        render.Input.PermissionDenied();
        await drive.Next(1500);
        Assert.Single(drive.Render);
        Assert.Equal(1, render.Reader.Disposals);
        var desktop = Assert.Single(drive.Desktop);
        Assert.Equal(LiveFpsSource.None, monitor.Source);
        desktop.Input.Availability(true);
        desktop.Input.Present(1000, 60);
        render.Input.Frame(5);
        var observation = monitor.ReadObservation(true);
        Assert.Equal(LiveFpsSource.DesktopPresent, observation.Source);
        Assert.Equal(60, observation.Rate!.Fps);
        Assert.False(observation.Rate.HasPerFrameMetrics);
        Assert.Null(observation.RecentFrames);
        await drive.Next(31_499);
        Assert.Single(drive.Render);
        await drive.Next(31_500);
        Assert.Equal(2, drive.Render.Count);
        Assert.Equal(1, desktop.Reader.Disposals);
        desktop.Input.Availability(false);
        desktop.Input.MonitorChanged();
        render.Input.PermissionDenied();
        await drive.Next(32_000);
        Assert.Equal(LiveFpsSource.LiveRender, monitor.Source);
        Assert.Null(monitor.UnavailableReasonKey);
        monitor.Stop();
        await monitor.Drained.WaitAsync(Limit);
        Assert.Equal(1, drive.Render[1].Reader.Disposals);
    }

    [Fact]
    public async Task Final_dispose_can_stop_the_owned_render_reader_when_the_foreground_probe_stalls()
    {
        using var release = new ManualResetEventSlim();
        var secondProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new Reader();
        var probes = 0;
        var monitor = new Monitor(new(() =>
        {
            if (++probes == 2)
            {
                secondProbe.TrySetResult();
                release.Wait(Limit);
            }
            return new(100, 1, "Game", "game");
        }, (_, _, _) => reader, _ => throw new InvalidOperationException(), () => 1, _ => Task.CompletedTask),
            TimeSpan.FromMilliseconds(50));
        monitor.Start();
        try
        {
            await secondProbe.Task.WaitAsync(Limit);
            monitor.Stop();
            monitor.Dispose();
            monitor.Dispose();
            Assert.Equal(1, reader.Aborts);
            Assert.Equal(0, reader.Disposals);
        }
        finally { release.Set(); }
        await monitor.Drained.WaitAsync(Limit);
        Assert.Equal(1, reader.Disposals);
    }

    [Fact]
    public async Task Final_dispose_joins_an_earlier_stop_before_the_application_can_exit()
    {
        var drive = new Drive();
        var monitor = drive.Create();
        monitor.Start();
        await drive.Next(0);
        var reader = Assert.Single(drive.Render).Reader;
        using var release = new ManualResetEventSlim();
        var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.OnDispose = () => { draining.TrySetResult(); release.Wait(Limit); };
        monitor.Stop();
        await draining.Task.WaitAsync(Limit);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shutdown = Task.Run(() =>
        {
            entered.TrySetResult();
            monitor.Dispose();
            return monitor.Drained.IsCompletedSuccessfully;
        });
        try
        {
            await entered.Task.WaitAsync(Limit);
            await Task.WhenAny(shutdown, Task.Delay(100));
        }
        finally { release.Set(); }
        Assert.True(await shutdown.WaitAsync(Limit));
        Assert.Equal(1, reader.Disposals);
    }

    [Fact]
    public async Task Restart_waits_for_previous_cleanup_and_does_not_publish_stale_desktop_batches()
    {
        var drive = new Drive { Target = null };
        using var monitor = drive.Create();
        monitor.Start();
        await drive.Next(0);
        var first = Assert.Single(drive.Desktop);
        first.Input.Availability(true);
        var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        first.Reader.OnDispose = () => { draining.TrySetResult(); release.Wait(Limit); };
        try
        {
            monitor.Stop();
            await draining.Task.WaitAsync(Limit);
            monitor.Start();
            first.Input.Availability(true);
            first.Input.Present(1000, 120);
            Assert.Equal(LiveFpsSource.None, monitor.Source);
            Assert.Null(monitor.ReadLive());
            Assert.Single(drive.Desktop);
        }
        finally { release.Set(); }
        await drive.Next(10);
        var next = drive.Desktop[1];
        next.Input.Availability(true);
        first.Input.Present(1000, 200);
        Assert.Null(monitor.ReadLive());
        next.Input.Present(500, 40);
        Assert.Equal(80, monitor.ReadLive()!.Fps);
        first.Input.MonitorChanged();
        Assert.Equal(80, monitor.ReadLive()!.Fps);
        monitor.Dispose();
        await monitor.Drained.WaitAsync(Limit);
        Assert.Equal(1, first.Reader.Disposals);
        Assert.Equal(1, next.Reader.Disposals);
        monitor.Start();
        Assert.Equal(LiveFpsSource.None, monitor.Source);
        Assert.Null(monitor.ReadLive());
    }

    [Fact]
    public async Task Same_pid_new_instance_does_not_inherit_frames_or_an_ambiguous_surface_cooldown()
    {
        var drive = new Drive();
        using var monitor = drive.Create();
        var frames = 0;
        monitor.FrameObserved += _ => throw new IOException("preview was closed");
        monitor.FrameObserved += _ => frames++;
        monitor.Start();
        await drive.Next(0);
        var old = Assert.Single(drive.Render);
        for (var i = 0; i < 40; i++) old.Input.Frame(10);
        Assert.Equal(40, frames);
        var snapshot = monitor.ReadObservation(true);
        Assert.Equal(100, snapshot.Rate!.Fps);
        Assert.Equal("game", snapshot.Evidence().TargetProcess);
        Assert.Equal("Friendly name", snapshot.TargetName);
        old.Input.InvalidStream();
        Assert.Null(monitor.ReadLive());
        await drive.Next(1500);
        Assert.Single(drive.Render);
        Assert.Single(drive.Desktop);
        drive.Target = drive.Target! with { Started = 2 };
        await drive.Next(3000);
        Assert.Equal(2, drive.Render.Count);
        Assert.Null(monitor.ReadLive());
        old.Input.Frame(20);
        Assert.Equal(40, frames);
        for (var i = 0; i < 30; i++) drive.Render[1].Input.Frame(5);
        Assert.Equal(200, monitor.ReadLive()!.Fps);
        Assert.Equal(70, frames);
        monitor.Stop();
        await monitor.Drained.WaitAsync(Limit);
        Assert.Equal(1, drive.Render[1].Reader.Disposals);
    }
}
