using System.Text.Json;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Microsoft.Win32;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// P1：A/B 实验的自动还原必须锚定"本步骤自己写下的那份快照"。
/// 拿不到锚定文件时必须明确失败，绝不能回退去动更早的备份——
/// 那等于把别的步骤/别的日期的原值当成自己的原值写回系统。
/// </summary>
[Collection("BackupService serial")]
public sealed class BackupAnchorTests : IDisposable
{
    private readonly Func<RegistryHive, string, string, RegistryHelper.Snapshot>? _read = RegistryHelper.SnapshotOverride;
    private readonly Action<RegistryHive, string, string, object, RegistryValueKind>? _set = RegistryHelper.SetOverride;
    private readonly Action<RegistryHive, string, string>? _delete = RegistryHelper.DeleteOverride;

    public BackupAnchorTests()
    {
        // Capture real backup documents without reading the runner's accessibility preferences.
        RegistryHelper.SnapshotOverride = (hive, path, name) => (hive, path, name) switch
        {
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency")
                => new(true, 1, RegistryValueKind.DWord),
            (RegistryHive.CurrentUser, @"Control Panel\Accessibility\StickyKeys", "Flags")
                => new(true, "510", RegistryValueKind.String),
            (RegistryHive.CurrentUser, @"Control Panel\Accessibility\ToggleKeys", "Flags")
                => new(false, null, RegistryValueKind.None),
            _ => throw new InvalidOperationException($"Unexpected registry read: {hive}\\{path}\\{name}")
        };
        RegistryHelper.SetOverride = (_, _, _, _, _) => throw new InvalidOperationException("Unexpected registry write");
        RegistryHelper.DeleteOverride = (_, _, _) => throw new InvalidOperationException("Unexpected registry delete");
    }

    public void Dispose()
    {
        RegistryHelper.SnapshotOverride = _read;
        RegistryHelper.SetOverride = _set;
        RegistryHelper.DeleteOverride = _delete;
    }

    [Fact]
    public void Anchored_restore_only_consumes_the_given_backup_file()
    {
        var dir = NewDir();
        BackupService.BackupDirOverride = dir;
        var restored = new List<string>();
        BackupService.RestoreRecordOverride = record => restored.Add(record.Id);
        try
        {
            var older = BackupService.Capture(new[] { "transparency-off" }, null);
            var newer = BackupService.Capture(new[] { "transparency-off" }, null);

            Assert.Empty(BackupService.RestoreOperationBackup(newer, []).Restored);
            Assert.Empty(restored);
            var result = BackupService.RestoreOperationBackup(newer, ["transparency-off"]);

            Assert.Empty(result.Failures);
            Assert.Single(result.Restored);
            Assert.Single(restored);
            Assert.True(File.Exists(newer + ".restored"), "本步骤的快照应被消费");
            Assert.True(File.Exists(older), "更早的备份绝不能被本步骤动到");

            // 二次锚定同一份快照：文件已被消费，必须明确报错，而不是转去动更早的备份。
            var again = BackupService.RestoreSystemBackups(new[] { "transparency-off" }, newer);
            Assert.Empty(again.Restored);
            Assert.Single(restored);
            Assert.Contains(again.Failures, x => x.Contains("不存在", StringComparison.Ordinal));
            Assert.True(File.Exists(older), "失败的锚定不得降级成「还原全部」");
        }
        finally
        {
            Reset(dir);
        }
    }

    [Fact]
    public void Comparison_retry_credits_an_already_persisted_restore_without_writing_it_again()
    {
        var dir = NewDir();
        BackupService.BackupDirOverride = dir;
        var restored = new List<string>();
        BackupService.RestoreRecordOverride = record => restored.Add(record.Id);
        try
        {
            string[] ids = ["transparency-off", "sticky-keys-off"];
            var file = BackupService.Capture(ids, null);
            var records = BackupService.ReadRecords(file);
            Assert.Equal(3, records.Count);
            Assert.Equal(1, Assert.IsType<JsonElement>(records[0].OldValue).GetInt32());
            Assert.Equal("510", Assert.IsType<JsonElement>(records[1].OldValue).GetString());
            Assert.False(records[2].Existed);
            Assert.Null(records[2].OldValue);
            var first = BackupService.RestoreOperationBackup(file, [ids[0]]);
            Assert.Empty(first.Failures);
            Assert.Contains(ids[0], restored);
            Assert.True(File.Exists(file));
            restored.Clear();

            var retry = BackupService.RestoreOperationBackup(file, ids);
            var receipt = ComparisonPlanner.VerifyRollback(file, ids, retry);
            Assert.True(receipt.Ok, receipt.Error);
            Assert.Equal(2, receipt.RestoredCount);
            Assert.Contains(ids[1], restored);
            Assert.DoesNotContain(ids[0], restored);
            Assert.True(File.Exists(file + ".restored"));
        }
        finally
        {
            Reset(dir);
        }
    }

    [Fact]
    public void Empty_backup_is_archived_as_stale_instead_of_failing_forever()
    {
        var dir = NewDir();
        BackupService.BackupDirOverride = dir;
        try
        {
            // 空 JSON 数组与解析不了的垃圾内容：都永远产生不了还原，必须归档而非永久报失败
            var empty = Path.Combine(dir, "csharp-backup-20260101-000000-000-00000001.json");
            var corrupt = Path.Combine(dir, "csharp-backup-20260101-000000-000-00000002.json");
            File.WriteAllText(empty, "[]");
            File.WriteAllText(corrupt, "{ this is not a backup list");

            var result = BackupService.RestoreSystemBackups();

            Assert.Empty(result.Failures);
            Assert.Equal(2, result.ArchivedStale.Count);
            Assert.True(File.Exists(empty + ".stale"), "空备份应改名 .stale 归档");
            Assert.True(File.Exists(corrupt + ".stale"), "无法解析的备份应改名 .stale 归档");
            Assert.False(File.Exists(empty));

            // 归档后下次还原不再见到它们：不报失败也不重复归档
            var next = BackupService.RestoreSystemBackups();
            Assert.Empty(next.Failures);
            Assert.Empty(next.ArchivedStale);
        }
        finally
        {
            Reset(dir);
        }
    }

    [Fact]
    public void Anchored_restore_rejects_paths_outside_the_backup_directory()
    {
        var dir = NewDir();
        var outside = NewDir();
        var foreign = Path.Combine(outside, "csharp-backup-20260101-000000-000-00000000.json");
        File.WriteAllText(foreign, "[]");

        BackupService.BackupDirOverride = dir;
        var calls = 0;
        BackupService.RestoreRecordOverride = _ => calls++;
        try
        {
            var outsideResult = BackupService.RestoreSystemBackups(null, foreign);
            Assert.Empty(outsideResult.Restored);
            Assert.Contains(outsideResult.Failures, x => x.Contains("不合法", StringComparison.Ordinal));

            var relativeResult = BackupService.RestoreSystemBackups(null, "csharp-backup-20260101-000000-000-00000000.json");
            Assert.Empty(relativeResult.Restored);
            Assert.Contains(relativeResult.Failures, x => x.Contains("不合法", StringComparison.Ordinal));

            Assert.Equal(0, calls);
        }
        finally
        {
            Reset(dir);
            if (Directory.Exists(outside))
                Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void Cli_restore_with_backup_file_restores_only_that_snapshot()
    {
        var dir = NewDir();
        BackupService.BackupDirOverride = dir;
        var restored = new List<string>();
        BackupService.RestoreRecordOverride = record => restored.Add(record.Id);
        try
        {
            var older = BackupService.Capture(new[] { "transparency-off" }, null);
            var newer = BackupService.Capture(new[] { "transparency-off" }, null);

            var writer = new StringWriter();
            var exitCode = CliHost.Run(
                new[] { "-Restore", "-Items", "transparency-off", "-BackupFile", newer, "-Json" }, writer);

            Assert.Equal(0, exitCode);
            var payload = JsonDocument.Parse(writer.ToString());
            Assert.Equal(1, payload.RootElement.GetProperty("restored").GetArrayLength());
            Assert.Single(restored);
            Assert.True(File.Exists(newer + ".restored"));
            Assert.True(File.Exists(older));
        }
        finally
        {
            Reset(dir);
        }
    }

    [Fact]
    public void Cli_restore_with_unknown_backup_file_fails_instead_of_falling_back()
    {
        var dir = NewDir();
        BackupService.BackupDirOverride = dir;
        var calls = 0;
        BackupService.RestoreRecordOverride = _ => calls++;
        try
        {
            BackupService.Capture(new[] { "transparency-off" }, null);

            var writer = new StringWriter();
            var exitCode = CliHost.Run(
                new[] { "-Restore", "-Items", "transparency-off", "-BackupFile", Path.Combine(dir, "csharp-backup-19990101-000000-000-00000000.json"), "-Json" },
                writer);

            Assert.Equal(1, exitCode);
            // -Json 输出对非 ASCII 会做 \uXXXX 转义，必须按消费者的方式解析后再断言，
            // 不能直接比对中文字面量（CLI 的调用方也是先 ConvertFrom-Json）。
            using var payload = JsonDocument.Parse(writer.ToString());
            var failures = payload.RootElement.GetProperty("failures")
                .EnumerateArray()
                .Select(x => x.GetString() ?? string.Empty)
                .ToList();
            Assert.Contains(failures, x => x.Contains("不存在", StringComparison.Ordinal));
            Assert.Equal(0, calls);
        }
        finally
        {
            Reset(dir);
        }
    }

    [Fact]
    public void Cli_inline_backup_path_with_spaces_remains_bound_to_its_own_receipt_on_retry()
    {
        var root = NewDir();
        var dir = Path.Combine(root, "backup with spaces");
        Directory.CreateDirectory(dir);
        BackupService.BackupDirOverride = dir;
        var restored = new List<string>();
        BackupService.RestoreRecordOverride = record => restored.Add(record.Id);
        try
        {
            var older = BackupService.Capture(["transparency-off"], null);
            var original = File.ReadAllBytes(older);
            var newer = BackupService.Capture(["transparency-off"], null);
            string[] args = ["-Restore", "-Items", "transparency-off", "-BackupFile=" + newer, "-Json"];
            using var first = new StringWriter();
            Assert.Equal(0, CliHost.Run(args, first));
            using var receipt = JsonDocument.Parse(first.ToString());
            Assert.Equal(newer, receipt.RootElement.GetProperty("backupFile").GetString());
            Assert.Equal("transparency-off", Assert.Single(receipt.RootElement.GetProperty("restored")
                .EnumerateArray()).GetProperty("id").GetString());
            Assert.True(File.Exists(newer + ".restored"));
            using var retry = new StringWriter();
            Assert.Equal(1, CliHost.Run(args, retry));
            using var failure = JsonDocument.Parse(retry.ToString());
            Assert.Empty(failure.RootElement.GetProperty("restored").EnumerateArray());
            Assert.NotEmpty(failure.RootElement.GetProperty("failures").EnumerateArray());
            Assert.Equal("transparency-off", Assert.Single(restored));
            Assert.Equal(original, File.ReadAllBytes(older));
        }
        finally
        {
            Reset(root);
        }
    }

    [Fact]
    public void Cli_rejects_backup_file_for_other_verbs()
    {
        var writer = new StringWriter();
        var exitCode = CliHost.Run(new[] { "-Detect", "-BackupFile", "x.json", "-Json" }, writer);

        Assert.Equal(1, exitCode);
        Assert.Contains("参数错误", writer.ToString(), StringComparison.Ordinal);
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fpstune-anchor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Reset(string dir)
    {
        BackupService.RestoreRecordOverride = null;
        BackupService.BackupDirOverride = null;
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }
}
