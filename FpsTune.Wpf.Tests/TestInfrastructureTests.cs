using System.Diagnostics;
using Xunit;

namespace FpsTune.Wpf.Tests;

public sealed class TestInfrastructureTests
{
    [Fact]
    public void Worker_compiles_once_for_seven_independent_test_directories()
    {
        var fixture = new WorkerFixtureImage();
        var root = Directory.CreateTempSubdirectory("fixture copies ");
        var builds = 0;
        try
        {
            for (var i = 0; i < 7; i++)
            {
                var directory = root.CreateSubdirectory(i.ToString());
                var file = fixture.Materialize(directory.FullName, (_, output) =>
                {
                    builds++;
                    File.WriteAllBytes(output, [1, 2, 3, 4]);
                });
                Assert.Equal(directory.FullName, Path.GetDirectoryName(file));
                Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(file));
                File.WriteAllBytes(file, [0]); // A corrupt-package test cannot poison another case.
            }
            Assert.Equal(1, builds);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Compiler_failure_is_reported_and_never_cached_as_a_fixture()
    {
        var fixture = new WorkerFixtureImage();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            Assert.Throws<IOException>(() => fixture.Materialize(root.FullName, (_, output) =>
            {
                File.WriteAllBytes(output, [0]);
                throw new IOException("incomplete compile");
            }));
            var path = fixture.Materialize(root.CreateSubdirectory("retry").FullName,
                (_, output) => File.WriteAllBytes(output, [1, 2]));
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Child_deadline_covers_inherited_pipes_after_the_process_exited()
    {
        var never = new TaskCompletionSource<string>();
        Assert.Throws<TimeoutException>(() => TestChildProcess.Drain(Task.FromResult("ok"), never.Task,
            TimeSpan.Zero, "fixture"));
        Assert.Equal("outerror", TestChildProcess.Drain(Task.FromResult("out"), Task.FromResult("error"),
            TimeSpan.FromSeconds(2), "fixture"));
    }

    [Fact]
    public void Timed_out_worker_is_stopped_and_reported()
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh")
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30" }
        };
        var failure = Assert.Throws<TimeoutException>(() =>
            TestChildProcess.Run(start, "slow fixture", TimeSpan.FromMilliseconds(500)));
        Assert.Contains("slow fixture", failure.Message);
    }

    [Fact]
    public void Test_runner_checks_exit_codes_even_if_stdout_looks_successful()
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh")
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "Write-Output passed; exit 7" }
        };
        var failure = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            TestChildProcess.Run(start, "exit fixture", TimeSpan.FromSeconds(20)));
        Assert.Contains("exit 7", failure.Message);
        Assert.Contains("passed", failure.Message);
    }
}
