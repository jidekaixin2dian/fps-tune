using System.Diagnostics;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>One deadline for an owned test process and both redirected pipes.</summary>
internal static class TestChildProcess
{
    internal static void Run(ProcessStartInfo start, string operation, TimeSpan timeout)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        var elapsed = Stopwatch.StartNew();
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{operation} did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        var remaining = timeout - elapsed.Elapsed;
        if (remaining <= TimeSpan.Zero || !process.WaitForExit(remaining))
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            Assert.True(process.WaitForExit(5000), $"{operation} could not be stopped after its deadline.");
            throw new TimeoutException($"{operation} did not finish within {timeout.TotalSeconds}s.");
        }
        var text = Drain(output, errors, timeout - elapsed.Elapsed, operation);
        Assert.True(process.ExitCode == 0, $"{operation} failed (exit {process.ExitCode}).{Environment.NewLine}{text}");
    }

    internal static string Drain(Task<string> output, Task<string> errors, TimeSpan remaining, string operation)
    {
        if (remaining <= TimeSpan.Zero || !Task.WaitAll([output, errors], remaining))
            throw new TimeoutException($"{operation} timed out draining redirected output.");
        return output.GetAwaiter().GetResult() + errors.GetAwaiter().GetResult();
    }
}
