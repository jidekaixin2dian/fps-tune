using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 降级失败记录：项目里有一批「读不到就显示 --」的空 catch，
/// 合理归合理，但出问题时只能靠猜。这里守三件事：
/// 记录本身不能抛（否则记录变成新的故障源）、消息必须脱敏、条数必须有上限。
/// </summary>
[Collection("BackupService serial")]
public class FailureLogTests
{
    private static string NewDir()
        => Path.Combine(Path.GetTempPath(), "fpstune-faillog-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Recorded_entries_come_back_newest_first()
    {
        var dir = NewDir();
        var previous = FailureLog.BaseDirOverride;
        FailureLog.BaseDirOverride = dir;
        FailureLog.ResetForTests();
        try
        {
            FailureLog.Record("test.first", new InvalidOperationException("第一条"));
            FailureLog.Record("test.second", new IOException("第二条"));

            var recent = FailureLog.Recent();
            Assert.Equal(2, recent.Count);
            Assert.Equal("test.second", recent[0].Area);
            Assert.Contains("IOException", recent[0].Message);
        }
        finally
        {
            FailureLog.BaseDirOverride = previous;
            FailureLog.ResetForTests();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Paths_are_scrubbed_before_they_reach_the_log()
    {
        var dir = NewDir();
        var previous = FailureLog.BaseDirOverride;
        FailureLog.BaseDirOverride = dir;
        FailureLog.ResetForTests();
        try
        {
            FailureLog.Record("test.paths", new IOException(@"拒绝访问 C:\Users\Somebody\AppData\Local\FpsTune\x.json"));

            Assert.DoesNotContain(@"C:\Users\Somebody", FailureLog.Recent()[0].Message);
        }
        finally
        {
            FailureLog.BaseDirOverride = previous;
            FailureLog.ResetForTests();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Memory_is_capped()
    {
        var previous = FailureLog.BaseDirOverride;
        FailureLog.BaseDirOverride = NewDir();
        var captured = new List<FailureLog.Entry>();
        FailureLog.SinkOverride = captured.Add;
        try
        {
            for (var i = 0; i < FailureLog.MaxMemoryEntries + 25; i++)
                FailureLog.Record("test.bulk", new Exception("第 " + i + " 条"));

            Assert.Equal(FailureLog.MaxMemoryEntries, FailureLog.Count);
            Assert.Equal(FailureLog.MaxMemoryEntries + 25, captured.Count);
        }
        finally
        {
            FailureLog.BaseDirOverride = previous;
            FailureLog.ResetForTests();
        }
    }

    [Fact]
    public void Disk_round_trips_and_is_scrubbed()
    {
        var dir = NewDir();
        var previous = FailureLog.BaseDirOverride;
        FailureLog.BaseDirOverride = dir;
        FailureLog.ResetForTests();
        try
        {
            FailureLog.Record("disk.one", new InvalidDataException("坏数据"));
            FailureLog.Record("disk.two", new IOException(@"读不到 D:\Games\cfg.ini"));

            var fromDisk = FailureLog.FromDisk();
            Assert.Equal(2, fromDisk.Count);
            Assert.Equal("disk.one", fromDisk[0].Area);
            Assert.Contains("disk.two", FailureLog.DumpForDiagnostics());
            Assert.DoesNotContain(@"D:\Games", FailureLog.DumpForDiagnostics());
        }
        finally
        {
            FailureLog.BaseDirOverride = previous;
            FailureLog.ResetForTests();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Clear_empties_memory_and_file()
    {
        var dir = NewDir();
        var previous = FailureLog.BaseDirOverride;
        FailureLog.BaseDirOverride = dir;
        FailureLog.ResetForTests();
        try
        {
            FailureLog.Record("clear.me", new Exception("x"));
            Assert.True(File.Exists(FailureLog.LogPath));

            FailureLog.Clear();

            Assert.Equal(0, FailureLog.Count);
            Assert.False(File.Exists(FailureLog.LogPath));
        }
        finally
        {
            FailureLog.BaseDirOverride = previous;
            FailureLog.ResetForTests();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Recording_through_an_unwritable_path_does_not_throw()
    {
        var previous = FailureLog.BaseDirOverride;
        // 把一个普通文件当成「目录」用：拼接出来的 LogPath 必然写不进去。
        var asFile = Path.Combine(Path.GetTempPath(), "fpstune-fail-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(asFile, "占用这个路径");
        FailureLog.BaseDirOverride = asFile;
        try
        {
            FailureLog.Record("test.unwritable", new Exception("写不进去"));
            // 不抛即通过；内存里那条仍然在，导出诊断时还会出现。
            Assert.Equal(1, FailureLog.Count);
        }
        finally
        {
            FailureLog.BaseDirOverride = previous;
            FailureLog.ResetForTests();
            try { File.Delete(asFile); } catch { }
        }
    }
}
