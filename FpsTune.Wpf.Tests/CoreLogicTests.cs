using System.Text.Json;
using Microsoft.Win32;
using System.Security.Cryptography;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[CollectionDefinition("BackupService serial", DisableParallelization = true)]
public sealed class BackupServiceSerialCollection { }

/// <summary>
/// 纯逻辑单元测试：不触碰注册表与系统设置，只验证核心决策代码。
/// </summary>
[Collection("BackupService serial")]
public class CoreLogicTests
{
    // ---------- UpdateService.IsNewer ----------

    [Theory]
    [InlineData("1.0.1", "1.0.0", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("1.0.10", "1.0.9", true)]
    [InlineData("0.9", "1.0.0", false)]
    public void IsNewer_compares_versions(string latest, string current, bool expected)
        => Assert.Equal(expected, UpdateService.IsNewer(latest, current));

    [Fact]
    public void IsNewer_returns_false_on_unparseable_input()
    {
        // 归一化后仍无法解析的输入才判定为 false；v 前缀与 -beta 后缀是合法 tag 形态
        Assert.False(UpdateService.IsNewer("", "1.0.0"));
        Assert.False(UpdateService.IsNewer("abc", "1.0.0"));
        Assert.False(UpdateService.IsNewer("1.2", "1.0.0"));
    }

    // 防回归（2026-09-28 审计 L1）：本项目发布全为 pre-release，tag 形如 v0.1.14-beta——
    // 归一化必须剥离 -beta 后缀，否则更新检查对全 prerelease 的仓库恒失效。
    [Theory]
    [InlineData("v0.1.14-beta", "0.1.14")]
    [InlineData("v0.1.13-beta", "0.1.13")]
    [InlineData("0.1.13", "0.1.13")]
    [InlineData("v1.2.3", "1.2.3")]
    public void TryNormalizeVersion_strips_prerelease_suffix(string raw, string expected)
    {
        Assert.True(UpdateService.TryNormalizeVersion(raw, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("0.1.14-beta", "0.1.13", true)]
    [InlineData("0.1.13-beta", "0.1.13", false)]
    [InlineData("0.1.9-beta", "0.1.13", false)]
    [InlineData("v0.1.14-beta", "0.1.13", true)]
    [InlineData("v1.2.3", "1.0.0", true)]
    public void IsNewer_compares_after_stripping_prerelease(string latest, string current, bool expected)
        => Assert.Equal(expected, UpdateService.IsNewer(latest, current));

    [Fact]
    public void UpdateService_reads_only_the_exact_sha256_manifest_entry()
    {
        const string expected = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var manifest = $"{expected}  FpsTune-Setup-1.3.4.exe\n{expected}  FpsTune-Setup-1.3.40.exe";

        Assert.True(UpdateService.TryReadSha256(manifest, "FpsTune-Setup-1.3.4.exe", out var actual));
        Assert.Equal(expected, actual);
        Assert.False(UpdateService.TryReadSha256(manifest, "FpsTune-Setup-1.3.5.exe", out _));
    }

    [Fact]
    public void UpdateService_verifies_downloaded_file_sha256()
    {
        var file = Path.Combine(Path.GetTempPath(), "fpstune-sha256-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(file, "payload");
            var expected = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("payload")));

            Assert.True(UpdateService.VerifySha256(file, expected));
            Assert.False(UpdateService.VerifySha256(file, new string('0', 64)));
        }
        finally
        {
            if (File.Exists(file))
                File.Delete(file);
        }
    }

    [Theory]
    [InlineData("26200", "19045", true)]
    [InlineData("19045", "26200", true)]
    [InlineData("19045", "19045", false)]
    [InlineData("", "", null)]
    public void WindowsVersionHelper_prefers_windows_build_numbers(
        string currentBuild, string currentBuildNumber, bool? expected)
        => Assert.Equal(expected, WindowsVersionHelper.IsWindows11Build(currentBuild, currentBuildNumber));

    // ---------- 按游戏自动应用（纯逻辑） ----------

    [Theory]
    [InlineData("VALORANT-Win64-Shipping.exe", "VALORANT-Win64-Shipping")]
    [InlineData("  cs2  ", "cs2")]
    public void AutoProfileBinding_normalizes_process_name(string input, string expected)
        => Assert.Equal(expected, AutoProfileBinding.NormalizeProcessName(input));

    [Fact]
    public void ProcessEdgeTracker_triggers_once_until_process_exits()
    {
        var tracker = new ProcessEdgeTracker();
        var running = new Dictionary<string, bool?> { ["game"] = true };
        Assert.Single(tracker.Update(running));
        Assert.Empty(tracker.Update(running));
        Assert.Empty(tracker.Update(new Dictionary<string, bool?> { ["game"] = false }));
        Assert.Single(tracker.Update(running));
    }

    // ---------- catalog 完整性 ----------

    [Fact]
    public void ItemCatalog_has_unique_ids_and_a_version()
    {
        var ids = OptimizationCatalog.Items.Select(x => x.Id).ToList();
        Assert.NotEmpty(ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        // 条数不再硬编码：以 catalog/catalog.lock.json 为契约（CatalogLockTests 守指纹与条数）
        Assert.True(OptimizationCatalog.CatalogVersion >= 1,
            "catalog.json 缺少 catalogVersion，或版本号小于 1");
    }

    // ---------- 预设展开（NativeOptimizationEngine.GetPresetIds）----------

    [Fact]
    public void Full_preset_preserves_every_existing_item_and_excludes_manual_preferences()
    {
        string[] manual = ["alt-tab-windows-only", "gamebar-startup-panel-off"];
        Assert.Equal(manual, OptimizationCatalog.Items.Where(i => i.ManualOnly).Select(i => i.Id));
        Assert.Equal(OptimizationCatalog.ItemOrder.Except(manual), NativeOptimizationEngine.GetPresetIds("full"));
    }

    [Fact]
    public void Balanced_preset_is_an_explicit_default_allowlist()
    {
        // 2026-10-31 用户确认的修订：均衡预设只含推荐 4 项（此前断言还停在旧 16 项）。
        var ids = NativeOptimizationEngine.GetPresetIds("balanced");
        Assert.Equal(new[] { "game-mode", "dvr-off", "gpu-pref", "transparency-off" }.OrderBy(x => x).ToArray(), ids.OrderBy(x => x).ToArray());
        Assert.All(ids, id => Assert.True(OptimizationCatalog.Items.Single(x => x.Id == id).Default));
        Assert.DoesNotContain("mouse-accel-off", ids);
        Assert.DoesNotContain("sticky-keys-off", ids);
        Assert.DoesNotContain("usb-power-save-off", ids);
        Assert.DoesNotContain("power-tuning", ids);
    }

    [Fact]
    public void SafeOnly_preset_contains_only_non_admin_items()
    {
        // 保守预设 3 项，全部无需管理员（此前断言还停在含 fso-off 的旧清单）。
        var ids = NativeOptimizationEngine.GetPresetIds("safe-only");
        Assert.Equal(new[] { "game-mode", "gpu-pref", "transparency-off" }, ids.OrderBy(x => x).ToArray());
        Assert.All(ids, id => Assert.False(OptimizationCatalog.Items.Single(x => x.Id == id).Admin));
    }

    [Fact]
    public void Lang_service_defaults_to_chinese_and_normalizes()
    {
        Assert.Equal("zh-CN", FpsTune.Wpf.Services.LangService.ZhCn);
        Assert.Equal("en-US", FpsTune.Wpf.Services.LangService.EnUs);
        // 非法值不落盘；Save 会归一到 zh-CN
        FpsTune.Wpf.Services.LangService.Save("fr-FR");
        Assert.Equal("zh-CN", FpsTune.Wpf.Services.LangService.Current);
        FpsTune.Wpf.Services.LangService.Save("en-US");
        Assert.Equal("en-US", FpsTune.Wpf.Services.LangService.Current);
        FpsTune.Wpf.Services.LangService.Save("zh-CN");
        Assert.Equal("zh-CN", FpsTune.Wpf.Services.LangService.Current);
    }

    [Fact]
    public void Unknown_preset_is_rejected_before_apply()
        => Assert.Throws<InvalidOperationException>(() => NativeOptimizationEngine.GetPresetIds("not-a-preset"));

    /// <summary>预设里的每个 id 都必须真实存在于目录，避免出现“永远失败的选择项”。</summary>
    [Fact]
    public void Every_preset_id_exists_in_catalog()
    {
        foreach (var preset in new[] { "full", "balanced", "safe-only" })
            foreach (var id in NativeOptimizationEngine.GetPresetIds(preset))
                Assert.NotNull(OptimizationCatalog.Items.FirstOrDefault(x => x.Id == id));
    }

    // ---------- BackupService.ConvertValue（JSON -> 注册表值转换）----------

    private static JsonElement JsonOf(string raw)
        => JsonSerializer.Deserialize<JsonElement>(raw);

    [Fact]
    public void ConvertValue_dword_from_json_number()
    {
        var result = BackupService.ConvertValue(JsonOf("8"), RegistryValueKind.DWord);
        Assert.Equal(8, result);
    }

    [Fact]
    public void ConvertValue_dword_wraps_uint32_max()
    {
        // NetworkThrottlingIndex = 0xFFFFFFFF 在 JSON 里是无符号大数，注册表 DWord 需要回绕为 -1。
        var result = BackupService.ConvertValue(JsonOf("4294967295"), RegistryValueKind.DWord);
        Assert.IsType<int>(result);
        Assert.Equal(unchecked((int)4294967295L), (int)result);
    }

    [Fact]
    public void ConvertValue_qword_keeps_long()
    {
        var result = BackupService.ConvertValue(JsonOf("5000000000"), RegistryValueKind.QWord);
        Assert.Equal(5000000000L, result);
    }

    [Fact]
    public void ConvertValue_string_kind_returns_text()
    {
        var result = BackupService.ConvertValue(JsonOf("\"~ HIGH\""), RegistryValueKind.String);
        Assert.Equal("~ HIGH", result);
    }

    [Fact]
    public void ConvertValue_plain_object_passthrough_for_dword()
    {
        var result = BackupService.ConvertValue(1, RegistryValueKind.DWord);
        Assert.Equal(1, Convert.ToInt32(result));
    }

    // ---------- disabledynamictick 状态与备份消费守卫 ----------

    [Theory]
    [InlineData("", "Absent")]
    [InlineData("disabledynamictick    no", "No")]
    [InlineData("disabledynamictick    yes", "Yes")]
    public void DynamicTick_parser_distinguishes_absent_no_and_yes(string output, string expected)
        => Assert.Equal(expected, NativeSystem.ParseDynamicTickState(output).ToString());

    [Fact]
    public async Task RestoreAll_keeps_a_backup_file_when_any_record_fails()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "fpstune-restore-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        BackupService.BackupDirOverride = tmp;
        var displayDir = DisplayQualityService.BackupDirOverride;
        var vibranceDir = DigitalVibranceService.BackupDirOverride;
        var iccDir = IccFilterService.BackupDirOverride;
        DisplayQualityService.BackupDirOverride = Path.Combine(tmp, "drs");
        DigitalVibranceService.BackupDirOverride = Path.Combine(tmp, "vibrance");
        IccFilterService.BackupDirOverride = Path.Combine(tmp, "icc");
        var file = Path.Combine(tmp, "csharp-backup-test.json");
        try
        {
            File.WriteAllText(file, "[{\"Id\":\"bad\",\"Kind\":\"unknown\"}]");

            var result = await NativeOptimizationEngine.RestoreAsync();

            Assert.Equal(1, result.ExitCode);
            Assert.Contains("[失败]", result.Output);
            Assert.True(File.Exists(file), "失败的整份备份不得被消费");
            Assert.False(File.Exists(file + ".restored"));
        }
        finally
        {
            DisplayQualityService.BackupDirOverride = displayDir;
            DigitalVibranceService.BackupDirOverride = vibranceDir;
            IccFilterService.BackupDirOverride = iccDir;
            BackupService.BackupDirOverride = null;
            if (Directory.Exists(tmp))
                Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void BackupRecord_validation_accepts_known_target_and_rejects_tampering()
    {
        var record = new BackupRecord
        {
            Id = "hags",
            Kind = "registry",
            Hive = RegistryHive.LocalMachine.ToString(),
            Path = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers",
            Name = "HwSchMode",
            ValueKind = RegistryValueKind.DWord.ToString()
        };

        BackupService.ValidateRecord(record);

        record.Path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        Assert.Throws<InvalidOperationException>(() => BackupService.ValidateRecord(record));
    }

    [Fact]
    public void BackupRecord_validation_accepts_autostart_run_target_and_rejects_other_run_values()
    {
        var record = new BackupRecord
        {
            Id = "autostart",
            Kind = "registry",
            Hive = RegistryHive.CurrentUser.ToString(),
            Path = @"Software\Microsoft\Windows\CurrentVersion\Run",
            Name = "FpsTune",
            ValueKind = RegistryValueKind.String.ToString()
        };

        BackupService.ValidateRecord(record);

        record.Name = "OtherApp";
        Assert.Throws<InvalidOperationException>(() => BackupService.ValidateRecord(record));
    }

    [Fact]
    public void Backup_file_guards_keep_legacy_PowerShell_documents_out_of_CSharp()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "fpstune-backup-guards-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var powershellFile = Path.Combine(tmp, "backup-legacy.json");
            File.WriteAllText(powershellFile, "{\"schema\":\"v1\",\"tool\":\"delta-optimizer\",\"items\":[]}");

            Assert.False(BackupService.IsCSharpBackupFile(powershellFile));
        }
        finally
        {
            if (Directory.Exists(tmp))
                Directory.Delete(tmp, recursive: true);
        }
    }

    // ---------- LegacyMigrations（旧品牌目录：只检测，不搬数据）----------
    // 历史缺陷：v1.0.2~v1.1.5 曾把迁移的 from/to 写成同一个目录并递归删除，
    // 每次启动都会清空 %LOCALAPPDATA%\FpsTune。现在的实现只做只读探测，
    // 这条测试同时守住"探测绝不移动/删除任何文件"。

    [Fact]
    public void LegacyRoot_detection_is_read_only_and_never_moves_data()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "fpstune-test-" + Guid.NewGuid().ToString("N"));
        var legacy = Path.Combine(baseDir, LegacyMigrations.LegacyRootName);
        Directory.CreateDirectory(Path.Combine(legacy, "backup"));
        File.WriteAllText(Path.Combine(legacy, "settings.json"), "keep-me");
        File.WriteAllText(Path.Combine(legacy, "backup", "b.json"), "{}");
        var original = LegacyMigrations.LocalAppData;
        try
        {
            LegacyMigrations.LocalAppData = () => baseDir;

            Assert.Equal(legacy, LegacyMigrations.DetectLegacyRoot());
            LegacyMigrations.LogIfPresent();

            Assert.True(File.Exists(Path.Combine(legacy, "settings.json")), "检测不得删除旧目录里的数据");
            Assert.True(File.Exists(Path.Combine(legacy, "backup", "b.json")));
            Assert.False(File.Exists(Path.Combine(baseDir, "FpsTune", "settings.json")), "检测不得搬动数据");
        }
        finally
        {
            LegacyMigrations.LocalAppData = original;
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public void LegacyRoot_detection_returns_null_when_absent()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "fpstune-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        var original = LegacyMigrations.LocalAppData;
        try
        {
            LegacyMigrations.LocalAppData = () => baseDir;
            Assert.Null(LegacyMigrations.DetectLegacyRoot());
        }
        finally
        {
            LegacyMigrations.LocalAppData = original;
            Directory.Delete(baseDir, recursive: true);
        }
    }

    // ---------- RestoreAll 定向还原过滤（A/B 实验语义） ----------

    private static List<BackupRecord> Records(params string[] ids)
        => ids.Select(id => new BackupRecord { Id = id, Kind = "registry" }).ToList();

    [Fact]
    public void RestoreFilter_without_selection_returns_everything()
    {
        var records = Records("hags", "dvr-off", "game-mode");
        var (targets, hasUnselected) = BackupService.FilterRecords(records, null);

        Assert.Equal(new[] { "hags", "dvr-off", "game-mode" }, targets.Select(r => r.Id));
        Assert.False(hasUnselected);
    }

    [Fact]
    public void RestoreFilter_with_partial_selection_marks_file_as_not_consumable()
    {
        var records = Records("hags", "dvr-off", "game-mode");
        var (targets, hasUnselected) = BackupService.FilterRecords(
            records, new HashSet<string> { "hags" });

        Assert.Equal(new[] { "hags" }, targets.Select(r => r.Id));
        Assert.True(hasUnselected, "文件里还有未选中的记录时不得消费该备份文件");
    }

    [Fact]
    public void RestoreFilter_with_full_selection_is_consumable()
    {
        var records = Records("hags", "dvr-off");
        var (targets, hasUnselected) = BackupService.FilterRecords(
            records, new HashSet<string> { "hags", "dvr-off" });

        Assert.Equal(2, targets.Count);
        Assert.False(hasUnselected);
    }

    [Fact]
    public void RestoreFilter_with_no_match_returns_empty()
    {
        var records = Records("hags", "dvr-off");
        var (targets, hasUnselected) = BackupService.FilterRecords(
            records, new HashSet<string> { "net-nagle-off" });

        Assert.Empty(targets);
        Assert.True(hasUnselected);
    }

    [Fact]
    public void RestoreFilter_keeps_duplicate_ids_in_selection()
    {
        // net-nagle-off 等一项会展开多条记录（每个网络接口一条）。
        var records = Records("net-nagle-off", "net-nagle-off", "hags");
        var (targets, hasUnselected) = BackupService.FilterRecords(
            records, new HashSet<string> { "net-nagle-off" });

        Assert.Equal(2, targets.Count);
        Assert.True(hasUnselected);
    }

    [Fact]
    public void RestoreFilter_skips_records_already_marked_restored()
    {
        var records = Records("hags", "dvr-off");
        records[0].Restored = true;

        var (targets, hasUnselected) = BackupService.FilterRecords(
            records, new HashSet<string> { "hags", "dvr-off" });

        Assert.Equal(new[] { "dvr-off" }, targets.Select(r => r.Id));
        Assert.False(hasUnselected);
    }

    [Fact]
    public void RestoreAll_persists_partial_progress_and_does_not_restore_it_twice()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fpstune-partial-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        BackupService.BackupDirOverride = dir;
        BackupService.RestoreRecordOverride = _ => { };
        RegistryHelper.SnapshotOverride = (hive, path, name) =>
            name.StartsWith("Mouse", StringComparison.Ordinal)
                ? new(true, "1", RegistryValueKind.String)
                : new(false, null, RegistryValueKind.None);
        try
        {
            var file = BackupService.Capture(new[] { "mouse-accel-off", "dvr-off" }, null);

            var first = BackupService.RestoreSystemBackups(new[] { "mouse-accel-off" });
            var second = BackupService.RestoreSystemBackups(new[] { "mouse-accel-off" });
            var records = BackupService.ReadRecords(file);

            Assert.NotEmpty(first.Restored);
            Assert.Empty(first.Failures);
            Assert.Empty(second.Restored);
            Assert.All(records.Where(r => r.Id == "mouse-accel-off"), r => Assert.True(r.Restored));
            Assert.All(records.Where(r => r.Id == "dvr-off"), r => Assert.False(r.Restored));
        }
        finally
        {
            RegistryHelper.SnapshotOverride = null;
            BackupService.RestoreRecordOverride = null;
            BackupService.BackupDirOverride = null;
            Directory.Delete(dir, recursive: true);
        }
    }

    // Restore validation reconstructs the allow-listed target, so the snapshot must
    // cover both the original capture and all retries, including the mutex worker.
    private sealed class DesktopRegistryScope : IDisposable
    {
        private readonly Func<RegistryHive, string, string, RegistryHelper.Snapshot>? _previous = RegistryHelper.SnapshotOverride;
        internal DesktopRegistryScope() => RegistryHelper.SnapshotOverride = (hive, path, name) =>
        {
            Assert.Equal(RegistryHive.CurrentUser, hive);
            var value = (path, name) switch
            {
                (@"Control Panel\Mouse", "MouseSpeed") => "1",
                (@"Control Panel\Mouse", "MouseThreshold1") => "6",
                (@"Control Panel\Mouse", "MouseThreshold2") => "10",
                (@"Control Panel\Desktop", "MenuShowDelay") => "400",
                _ => throw new InvalidOperationException("Unexpected registry read in restore fixture.")
            };
            return new(true, value, RegistryValueKind.String);
        };
        public void Dispose() => RegistryHelper.SnapshotOverride = _previous;
    }

    [Fact]
    public void RestoreAll_keeps_inflight_journal_and_never_repeats_uncertain_write()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fpstune-inflight-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        BackupService.BackupDirOverride = dir;
        var restoreCalls = 0;
        BackupService.RestoreRecordOverride = _ => restoreCalls++;
        BackupService.RestoreProgressWriteOverride = (_, _) =>
            throw new IOException("simulated progress persistence failure");
        try
        {
            using var registry = new DesktopRegistryScope();
            var file = BackupService.Capture(new[] { "mouse-accel-off" }, null);

            var first = BackupService.RestoreSystemBackups(new[] { "mouse-accel-off" });
            Assert.Equal(1, restoreCalls);
            Assert.Single(first.Restored);
            Assert.Contains(first.Failures, x => x.Contains("状态无法确定", StringComparison.Ordinal));
            Assert.True(File.Exists(Path.Combine(dir, ".restore-inflight.json")));

            BackupService.RestoreProgressWriteOverride = null;
            var second = BackupService.RestoreSystemBackups(new[] { "mouse-accel-off" });

            Assert.Equal(1, restoreCalls);
            Assert.Empty(second.Restored);
            Assert.Contains(second.Failures, x => x.Contains("需人工核实", StringComparison.Ordinal));
            Assert.True(File.Exists(file), "未决还原不得消费备份文件");
        }
        finally
        {
            BackupService.RestoreProgressWriteOverride = null;
            BackupService.RestoreRecordOverride = null;
            BackupService.BackupDirOverride = null;
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RestoreAll_stops_before_other_backup_when_inflight_record_is_uncertain()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fpstune-inflight-multi-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        BackupService.BackupDirOverride = dir;
        var calls = new List<string>();
        BackupService.RestoreRecordOverride = record => calls.Add(record.Id);
        BackupService.RestoreProgressWriteOverride = (_, _) =>
            throw new IOException("simulated progress persistence failure");
        try
        {
            using var registry = new DesktopRegistryScope();
            var fileB = BackupService.Capture(new[] { "menu-delay-off" }, null);
            var fileA = BackupService.Capture(new[] { "mouse-accel-off" }, null);
            var now = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(fileB, now);
            File.SetLastWriteTimeUtc(fileA, now.AddMinutes(1));

            var first = BackupService.RestoreSystemBackups();

            Assert.Single(first.Restored);
            Assert.Equal(new[] { "mouse-accel-off" }, calls);
            Assert.Contains(first.Failures, x => x.Contains("状态无法确定", StringComparison.Ordinal));
            Assert.True(File.Exists(Path.Combine(dir, ".restore-inflight.json")));
            Assert.All(BackupService.ReadRecords(fileB),
                record => Assert.False(record.Restored));

            // 即便进度写入故障已恢复，未决 A marker 也必须在任何 B 记录前阻断整个批次。
            BackupService.RestoreProgressWriteOverride = null;
            var second = BackupService.RestoreSystemBackups();

            Assert.Equal(new[] { "mouse-accel-off" }, calls);
            Assert.Empty(second.Restored);
            Assert.Contains(second.Failures, x => x.Contains("需人工核实", StringComparison.Ordinal));
            Assert.True(File.Exists(fileA), "未决 A 备份不得消费");
            Assert.True(File.Exists(fileB), "被阻断的 B 备份不得消费");
            Assert.False(File.Exists(fileA + ".restored"));
            Assert.False(File.Exists(fileB + ".restored"));
        }
        finally
        {
            BackupService.RestoreProgressWriteOverride = null;
            BackupService.RestoreRecordOverride = null;
            BackupService.RestoreMutexWaitTimeoutOverride = null;
            BackupService.BackupDirOverride = null;
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RestoreAll_clears_matching_persisted_marker_without_replaying_record()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fpstune-persisted-marker-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        BackupService.BackupDirOverride = dir;
        var restoreCalls = 0;
        BackupService.RestoreRecordOverride = _ => restoreCalls++;
        BackupService.RestoreProgressWriteOverride = (path, json) =>
        {
            // 模拟系统写入后进度已经落盘，但进程在清理 journal 前失败。
            File.WriteAllText(path, json);
            throw new IOException("simulated failure after progress persistence");
        };
        try
        {
            using var registry = new DesktopRegistryScope();
            var file = BackupService.Capture(new[] { "menu-delay-off" }, null);

            var first = BackupService.RestoreSystemBackups();
            Assert.Equal(1, restoreCalls);
            Assert.Single(first.Restored);
            Assert.True(File.Exists(Path.Combine(dir, ".restore-inflight.json")));

            BackupService.RestoreProgressWriteOverride = null;
            var second = BackupService.RestoreSystemBackups();

            Assert.Equal(1, restoreCalls);
            Assert.Empty(second.Restored);
            Assert.Empty(second.Failures);
            Assert.False(File.Exists(Path.Combine(dir, ".restore-inflight.json")));
            Assert.False(File.Exists(file));
            Assert.True(File.Exists(file + ".restored"));
        }
        finally
        {
            BackupService.RestoreProgressWriteOverride = null;
            BackupService.RestoreRecordOverride = null;
            BackupService.RestoreMutexWaitTimeoutOverride = null;
            BackupService.BackupDirOverride = null;
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreAll_serializes_concurrent_calls_with_named_mutex()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fpstune-restore-mutex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        BackupService.BackupDirOverride = dir;
        BackupService.RestoreMutexWaitTimeoutOverride = TimeSpan.FromSeconds(5);
        var entered = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var active = 0;
        var maxActive = 0;
        BackupService.RestoreRecordOverride = _ =>
        {
            var current = Interlocked.Increment(ref active);
            Interlocked.Increment(ref calls);
            while (true)
            {
                var observed = Volatile.Read(ref maxActive);
                if (current <= observed || Interlocked.CompareExchange(ref maxActive, current, observed) == observed)
                    break;
            }
            entered.TrySetResult(null);
            release.Task.GetAwaiter().GetResult();
            Interlocked.Decrement(ref active);
        };
        try
        {
            using var registry = new DesktopRegistryScope();
            BackupService.Capture(new[] { "mouse-accel-off" }, null);
            var first = Task.Factory.StartNew(() => BackupService.RestoreSystemBackups(new[] { "mouse-accel-off" }),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var competing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = Task.Factory.StartNew(() =>
            {
                competing.SetResult();
                return BackupService.RestoreSystemBackups(new[] { "mouse-accel-off" });
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await competing.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(150);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Equal(1, Volatile.Read(ref maxActive));
            Assert.False(second.IsCompleted, "第二次还原必须在命名互斥上等待");

            release.TrySetResult(null);
            await Task.WhenAll(first, second);
            // mouse-accel-off 展开为三条注册表记录；三次均来自第一次调用，第二次没有重放。
            Assert.Equal(3, Volatile.Read(ref calls));
            Assert.Equal(1, Volatile.Read(ref maxActive));
        }
        finally
        {
            release.TrySetResult(null);
            BackupService.RestoreRecordOverride = null;
            BackupService.RestoreMutexWaitTimeoutOverride = null;
            BackupService.BackupDirOverride = null;
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RestoreAll_times_out_without_entering_restore()
    {
        BackupService.RestoreMutexWaitTimeoutOverride = TimeSpan.FromMilliseconds(100);
        using var acquired = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var held = new Mutex(initiallyOwned: false, name: BackupService.RestoreMutexName);
            Assert.True(held.WaitOne(TimeSpan.FromSeconds(2)));
            acquired.Set();
            release.Wait();
            held.ReleaseMutex();
        });
        holder.Start();
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(2)));
        try
        {
            var result = BackupService.RestoreSystemBackups();

            Assert.Empty(result.Restored);
            Assert.Contains(result.Failures, x => x.Contains("超时", StringComparison.Ordinal));
        }
        finally
        {
            release.Set();
            Assert.True(holder.Join(TimeSpan.FromSeconds(2)));
            BackupService.RestoreMutexWaitTimeoutOverride = null;
        }
    }

    [Fact]
    public void Catalog_default_flag_is_exposed_by_item_definition()
        => Assert.False(OptimizationCatalog.Items.Single(x => x.Id == "mouse-accel-off").Default);

    // ---------- CLI 参数边界 ----------

    private static (int ExitCode, string Output) RunCli(params string[] args)
    {
        using var output = new StringWriter();
        var exitCode = CliHost.Run(args, output);
        return (exitCode, output.ToString());
    }

    [Fact]
    public void Cli_restore_rejects_empty_items_instead_of_restoring_everything()
    {
        foreach (var args in new[] { new[] { "-Restore", "-Items=" }, ["-Restore", "-Items", ",,"], ["-Restore", "-Items", ""] })
        {
            var result = RunCli(args);
            Assert.Equal(1, result.ExitCode);
            Assert.Contains("-Items 不能为空", result.Output);
        }
    }

    [Fact]
    public void Cli_restore_rejects_apply_only_options()
    {
        var result = RunCli("-Restore", "-Preset", "balanced");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("-Restore 只接受", result.Output);
    }

    [Fact]
    public void Cli_value_options_reject_a_following_flag()
    {
        var game = RunCli("-Detect", "-Game", "-Json");
        var preset = RunCli("-Apply", "-Preset", "-Json");

        Assert.Equal(1, game.ExitCode);
        Assert.Contains("-Game 缺少值", game.Output);
        Assert.Equal(1, preset.ExitCode);
        Assert.Contains("-Preset 缺少值", preset.Output);
    }

    [Fact]
    public void Cli_game_option_requires_fully_qualified_exe_path()
    {
        // 文案走 Str.T（测试环境回退 !键名!），这里只断言拒绝行为，不断言文案本身。
        var relative = RunCli("-Detect", "-Game=game.exe");
        var nonExe = RunCli("-Detect", @"-Game=C:\Games\launcher.txt");

        Assert.Equal(1, relative.ExitCode);
        Assert.Equal(1, nonExe.ExitCode);
    }

    // ---------- AtomicFile ----------

    [Fact]
    public void AtomicFile_removes_its_temporary_file_after_a_move_failure()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fpstune-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var targetDirectory = Path.Combine(dir, "destination");
        Directory.CreateDirectory(targetDirectory);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => AtomicFile.WriteAllText(targetDirectory, "data", System.Text.Encoding.UTF8));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- power-tuning 电源 GUID 回归守卫 ----------
    // v1.3.x 把 PERFBOOSTMODE 的设置 GUID 当子组用，且带了一对查无出处的
    // "空闲降频" GUID：应用报成功但从未生效，还原必然失败。此处锁定正确配对。

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 10; i++)
        {
            if (File.Exists(Path.Combine(dir, "catalog", "catalog.json")))
                return dir;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar))!;
        }
        throw new InvalidOperationException("未定位到仓库根");
    }

    private static string CoreSource(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot(), "FpsTune.Wpf", "Core" }.Concat(parts).ToArray()));

    /// <summary>BackupService 拆分为 partial 后的全部源文件，供"不得出现伪造 GUID"这类全量文本扫描。</summary>
    private static IEnumerable<string> BackupServiceSourceFiles() => new[]
    {
        "BackupService.cs", "BackupService.Capture.cs", "BackupService.Restore.cs",
        "BackupService.Journal.cs", "BackupService.Validation.cs"
    };

    [Fact]
    public void PowerTuning_uses_the_documented_subgroup_and_setting_pair()
    {
        const string subProcessor = "54533251-82be-4824-96c1-47b60b740d00";
        const string perfBoostMode = "be337238-0d82-4146-a960-4f3749d470c7";

        // 备份侧的 GUID 在拆分后分居 Capture（写快照）与 Restore（还原）两块
        foreach (var file in new[]
                 {
                     "NativeOptimizationEngine.cs", "DetectionService.cs",
                     "BackupService.Capture.cs", "BackupService.Restore.cs"
                 })
        {
            var src = CoreSource(file);
            Assert.Contains(subProcessor, src);
            Assert.Contains(perfBoostMode, src);
        }
    }

    [Fact]
    public void PowerTuning_no_longer_references_fabricated_guids()
    {
        foreach (var file in BackupServiceSourceFiles())
        {
            var src = CoreSource(file);
            Assert.DoesNotContain("bd3b718a", src);
            Assert.DoesNotContain("4f2f7c6f", src);
        }
    }

    [Fact]
    public void PowerTuning_only_skips_explicitly_unsupported_settings()
    {
        Assert.True(NativeOptimizationEngine.IsPowerSettingUnsupported(
            new NativeResult(1, "", "The power setting does not exist.")));
        Assert.False(NativeOptimizationEngine.IsPowerSettingUnsupported(
            new NativeResult(5, "", "Access is denied.")));
        Assert.False(NativeOptimizationEngine.IsPowerSettingUnsupported(
            new NativeResult(-1, "", "系统找不到指定的文件。")));
    }
}


