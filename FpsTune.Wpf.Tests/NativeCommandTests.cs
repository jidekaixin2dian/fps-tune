using FpsTune.Wpf.Core;
using Xunit;

namespace FpsTune.Wpf.Tests;

public sealed class NativeCommandTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_inherited_pipe_cannot_turn_an_incomplete_receipt_into_success(bool keepOutput)
    {
        var open = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = Task.FromResult("partial");
        var read = Task.Factory.StartNew(() => NativeSystem.ReadReceipt(0, keepOutput ? open.Task : done,
            keepOutput ? done : open.Task, TimeSpan.FromMilliseconds(20)), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            var result = await read.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(result.Success);
            Assert.True(result.Started);
            Assert.Equal(FailureKind.Timeout, result.Failure);
            Assert.Empty(result.Output);
            Assert.DoesNotContain("partial", result.Error);
            var issue = OperationIssue.From(new NativeExecutionException(result), "apply", mayHaveWritten: true);
            Assert.Equal(FailureKind.Timeout, issue.Cause);
            Assert.Equal(WriteState.Uncertain, issue.Write);
        }
        finally { open.TrySetResult("closed"); }
    }

    [Fact]
    public void A_process_that_already_exhausted_the_budget_gets_no_second_deadline()
    {
        var result = NativeSystem.ReadReceipt(0, Task.FromResult("partial"), Task.FromResult(""), TimeSpan.Zero);
        Assert.True(result.Started);
        Assert.False(result.Success);
        Assert.Equal(FailureKind.Timeout, result.Failure);
        Assert.Empty(result.Output);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void Completed_receipts_keep_both_streams_and_the_exact_exit_code(int code)
    {
        var result = NativeSystem.ReadReceipt(code, Task.FromResult("output"), Task.FromResult("diagnostic"),
            TimeSpan.FromSeconds(3));
        Assert.Equal(code == 0, result.Success);
        Assert.True(result.Started);
        Assert.Null(result.Failure);
        Assert.Equal(code, result.ExitCode);
        Assert.Equal("output", result.Output);
        Assert.Equal("diagnostic", result.Error);
    }
}
