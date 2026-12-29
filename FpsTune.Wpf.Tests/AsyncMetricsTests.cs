using System.Diagnostics;
using System.Windows.Threading;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

public sealed class AsyncMetricsTests
{
    [Fact]
    public async Task Standalone_async_sample_does_not_create_an_unpumped_worker_dispatcher()
    {
        var pending = Task.Factory.StartNew(async () =>
        {
            if (OperatingSystem.IsWindows()) Assert.Null(Dispatcher.FromThread(Thread.CurrentThread));
            using var sampler = new MetricsSampler(null, 2, Sample);
            var callbacks = 0;
            sampler.Sampled += _ => Interlocked.Increment(ref callbacks);
            var sample = sampler.SampleOnceAsync();
            if (OperatingSystem.IsWindows()) Assert.Null(Dispatcher.FromThread(Thread.CurrentThread));
            await sample.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, callbacks);
            Assert.Single(sampler.Buffer);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        await pending.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_worker_with_no_message_loop_can_receive_a_sample_before_returning_to_its_caller()
    {
        var pending = Task.Factory.StartNew(() =>
        {
            // Accessing a WPF object can create an idle dispatcher on Windows.
            // This worker has no Dispatcher.Run or UI synchronization context.
            SynchronizationContext.SetSynchronizationContext(null);
            var idle = OperatingSystem.IsWindows() ? Dispatcher.CurrentDispatcher : null;
            try
            {
                using var observed = new ManualResetEventSlim();
                using var sampler = new MetricsSampler(null, 2, Sample);
                sampler.Sampled += _ => observed.Set();
                var once = sampler.SampleOnceAsync();
                Assert.True(observed.Wait(TimeSpan.FromSeconds(5)));
                Assert.Single(sampler.Buffer);
                return once;
            }
            finally { idle?.InvokeShutdown(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        await pending.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Standalone_stop_discards_the_pending_read_and_leaves_the_next_call_available()
    {
        var pending = Task.Factory.StartNew(async () =>
        {
            Action? interrupt = null;
            using var sampler = new MetricsSampler(null, 2, () =>
            {
                interrupt?.Invoke();
                return Sample();
            });
            var callbacks = 0;
            sampler.Sampled += _ => Interlocked.Increment(ref callbacks);
            interrupt = sampler.Stop;
            await sampler.SampleOnceAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(sampler.Buffer);
            Assert.Equal(0, callbacks);
            interrupt = null;
            await sampler.SampleOnceAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(sampler.Buffer);
            Assert.Equal(1, callbacks);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        await pending.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public Task Slow_sample_does_not_block_dispatcher_or_dispose_and_never_publishes_after_dispose()
        => OnDispatcher(async () =>
        {
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            using var sampler = new MetricsSampler(TimeSpan.FromSeconds(1), 5, () =>
            {
                Interlocked.Increment(ref reads);
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return Sample();
            });
            var callbacks = 0;
            sampler.Sampled += _ => callbacks++;
            var pending = sampler.SampleOnceAsync();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await Dispatcher.CurrentDispatcher.InvokeAsync(() => Assert.False(pending.IsCompleted));
                await sampler.SampleOnceAsync(); // 慢查询期间不会堆积重复任务。
                Assert.Equal(1, reads);
                var watch = Stopwatch.StartNew();
                sampler.Dispose();
                Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(250));
            }
            finally { release.Set(); }
            await pending;
            Assert.Equal(0, callbacks);
            Assert.Empty(sampler.Buffer);
        });

    [Fact]
    public Task Async_sample_reads_off_thread_and_publishes_on_owning_dispatcher()
        => OnDispatcher(async () =>
        {
            var ui = Environment.CurrentManagedThreadId;
            var reader = ui;
            using var sampler = new MetricsSampler(null, 2, () =>
            {
                reader = Environment.CurrentManagedThreadId;
                return Sample();
            });
            var callbackThread = -1;
            sampler.Sampled += _ => callbackThread = Environment.CurrentManagedThreadId;
            await sampler.SampleOnceAsync();
            Assert.NotEqual(ui, reader);
            Assert.Equal(ui, callbackThread);
            Assert.Single(sampler.Buffer);
        });

    [Fact]
    public Task Async_request_from_worker_uses_the_existing_owner_dispatcher()
        => OnDispatcher(async () =>
        {
            var owner = Environment.CurrentManagedThreadId;
            using var sampler = new MetricsSampler(null, 2, Sample);
            var callback = -1;
            sampler.Sampled += _ => callback = Environment.CurrentManagedThreadId;
            await Task.Run(sampler.SampleOnceAsync).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(owner, callback);
        });

    [Fact]
    public Task Stop_invalidates_pending_sample_but_allows_later_sampling()
        => OnDispatcher(async () =>
        {
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sampler = new MetricsSampler(null, 2, () =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return Sample();
            });
            var pending = sampler.SampleOnceAsync();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                sampler.Stop();
            }
            finally { release.Set(); }
            await pending;
            Assert.Empty(sampler.Buffer);
            await sampler.SampleOnceAsync();
            Assert.Single(sampler.Buffer);
        });

    private static MetricSample Sample() => new(DateTime.Now, 10, 20, 30, 100, 200);

    private static Task OnDispatcher(Func<Task> test)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try { await test(); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
