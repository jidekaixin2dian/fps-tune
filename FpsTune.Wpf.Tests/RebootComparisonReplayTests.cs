using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using Microsoft.Win32;
using Xunit;

namespace FpsTune.Wpf.Tests;

// Local, deterministic PresentMon-shaped traces. The real durable backup and comparison
// logic run against fake registry and power settings. No real system settings are changed.
[Collection("BackupService serial")]
public sealed class RebootComparisonReplayTests : IDisposable
{
    private readonly string _root = Path.Combine(DlssFeedbackTests.RepoRoot(), "work", "reboot-tests", Guid.NewGuid().ToString("N"));
    private readonly ComparisonSetup _setup = new("route", "medium", ComparisonFrameGeneration.Off);
    private readonly ComparisonRequest _request;
    private Guid _boot = Guid.NewGuid();
    private RebootConditions _environment;
    private int _samples;
    private int _current = 1;
    private int _writes;
    private bool _anchored;
    private Func<CaptureRun, CaptureRun> _modify = run => run;

    public RebootComparisonReplayTests()
    {
        UserDataPaths.RootOverride = _root;
        Directory.CreateDirectory(_root);
        _request = new(["hags"], Path.Combine(_root, "FixtureGame.exe"));
        _environment = new(GameTuning.Key(_request.GamePath!), 2048, 1, new string('A', 64), "fixture", "display",
            new("1.0", "2.0", "3.0"));
        AdminHelper.IsAdministratorOverride = () => true;
        RebootComparison.BootOverride = () => _boot;
        RebootConditions.ReadOverride = _ => _environment;
        RebootConditions.MachineOverride = () => _environment.Machine;
        RegistryHelper.SnapshotOverride = (_, _, _) => new(true, _current, RegistryValueKind.DWord);
        RegistryHelper.SetOverride = (_, _, name, value, _) =>
        {
            if (++_writes == 1)
            {
                var job = RebootComparison.Load();
                _anchored = job.Step == RebootStep.Applying && name == "HwSchMode" &&
                    BackupService.ComparisonRecords(job) is [{ MutationState: "pending" }];
            }
            _current = (int)value;
        };
        RegistryHelper.DeleteOverride = (_, _, _) => throw new InvalidOperationException("Unexpected deletion");
        ComparisonPlanner.CaptureOverride = (request, _) => Task.FromResult(_modify(Replay(request, ++_samples)));
    }

    private CaptureRun Replay(CaptureRequest request, int sample)
    {
        if (request.DurationSec != 60 || !request.TrackFrameTypes || !request.RequireForeground || request.Conditions is null)
            throw new InvalidOperationException("Missing evidence gate");
        string id = "capture-fixture" + sample;
        var csv = RebootComparison.SamplePath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(csv)!);
        var pid = 4100 + sample;
        var interval = sample == 1 ? 10 : 8;
        var count = 60_000 / interval;
        using (var output = File.CreateText(csv))
        {
            output.WriteLine("ProcessID,SwapChainAddress,TimeInMs,FrameTime,FrameType,DisplayedTime");
            for (int i = 1; i <= count; i++)
            {
                var jitter = ((i * interval - 1) / 10_000 - 2) * .006;
                output.WriteLine(FormattableString.Invariant(
                    $"{pid},0x{sample:x},{i * interval},{interval + jitter:0.000},Application,{interval}"));
            }
        }
        return new(id, DateTimeOffset.UnixEpoch.AddMinutes(sample), 60, "comparison", count,
            1000d / interval, 1000d / interval, interval, 0, null, null, csv, "", null, null)
        {
            ForegroundInterrupted = false, TargetProcessId = pid, SampleElapsedMs = 60_000,
            Conditions = request.Conditions, GameKey = _environment.GameKey
        };
    }

    private Task<ComparisonResult> Run(string? resume = null, bool reviewed = true,
        Func<ComparisonSetup?>? setup = null, ComparisonRequest? request = null) =>
        ComparisonPlanner.RunAsync(request ?? _request, CancellationToken.None, null, null,
            (_, _) => Task.FromResult(setup is null ? _setup : setup()),
            resume is null ? () => Task.FromResult(reviewed) : null, resume);

    private async Task<RebootComparison> Apply()
    {
        var first = await Run();
        Assert.True(first.Ok, first.Error);
        Assert.True(first.WaitingForRestart && _anchored);
        Assert.Equal(2, _current);
        Assert.Equal(1, _samples);
        Assert.Equal(1, _writes);
        Assert.DoesNotContain(_root, File.ReadAllText(RebootComparison.Marker));
        var job = RebootComparison.Load();
        Assert.Equal(RebootStep.AwaitingRestart, job.Step);
        Assert.Equal("Str.RebootWaiting", job.ResumeBlock(_boot));
        _boot = Guid.NewGuid();
        Assert.Null(job.ResumeBlock(_boot));
        return job;
    }

    [Fact]
    public async Task Restart_compares_two_independently_identified_windows_and_preserves_the_original_rollback()
    {
        var older = BackupService.Capture(["hags"], null);
        var job = await Apply();
        var result = await Run(job.OperationId);
        Assert.True(result.Ok, result.Error);
        Assert.True(result.AcrossReboot && !result.WaitingForRestart);
        Assert.NotEqual(result.Before!.TargetProcessId, result.After!.TargetProcessId);
        Assert.Equal(GainDecision.Keep, result.Verdict!.Decision);
        Assert.Equal(2, _samples);
        Assert.False(RebootComparison.Pending);
        var entry = Assert.Single(GainArchiveService.LoadReadOnly().Entries);
        Assert.True(entry.AcrossReboot);
        Assert.Equal(job.Environment.Versions, entry.Environment);
        Assert.NotNull(GainBadges.For("hags", [entry], "FixtureGame", _environment.Hardware, _environment.Machine, entry.GameKey));
        Assert.True(ComparisonPlanner.Rollback(result.BackupFile, result.AppliedIds).Ok);
        Assert.True(File.Exists(older));
        Assert.True(Assert.Single(GainArchiveService.LoadReadOnly().Entries).RolledBack);
        Assert.Equal(1, _current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Anchored_rollback_and_receipts_survive_unrelated_machine_probe_failure(bool useSpare)
    {
        var job = await Apply();
        if (useSpare) File.Delete(RebootComparison.Marker);
        var previous = NativePowerOverlay.SupportedOverride;
        var probes = 0;
        try
        {
            NativePowerOverlay.SupportedOverride = () => { probes++; throw new IOException("power probe failed"); };
            OptimizationCatalog.Invalidate();
            Assert.Equal(job.OperationId, RebootComparison.Load().OperationId);
            Assert.False(ComparisonPlanner.RollbackPending(Guid.NewGuid().ToString("N")).Ok);
            Assert.True(RebootComparison.Pending);
            Assert.Equal(2, _current);
            var restored = ComparisonPlanner.RollbackPending(job.OperationId);
            Assert.True(restored.Ok, restored.Error);
            Assert.False(RebootComparison.Pending);
            Assert.Equal(1, _current);
            Assert.Equal(2, _writes);
            Assert.Equal(1, _samples);
            var result = new OptimizationApplyResult(job.ItemId, "", true, true, false, "");
            var receipt = new NativeOptimizationEngine.ApplyReceipt(job.OperationId, job.BackupName, [result]);
            Assert.True(result.NeedsRestart);
            Assert.Equal([job.ItemId], receipt.RebootIds);
            Assert.Equal(0, probes);
            Assert.Throws<IOException>(() => OptimizationCatalog.Items);
        }
        finally
        {
            NativePowerOverlay.SupportedOverride = previous;
            OptimizationCatalog.Invalidate();
        }
    }

    [Theory]
    [InlineData("no-reboot")]
    [InlineData("no-boot-id")]
    [InlineData("interrupted")]
    [InlineData("scene")]
    [InlineData("quality")]
    [InlineData("generation")]
    [InlineData("cancel")]
    [InlineData("target")]
    [InlineData("exe-change")]
    [InlineData("driver")]
    [InlineData("system")]
    [InlineData("display")]
    [InlineData("power-source")]
    [InlineData("power-plan")]
    [InlineData("missing-frames")]
    [InlineData("corrupt-frames")]
    [InlineData("wrong-game")]
    [InlineData("foreground")]
    [InlineData("lost")]
    [InlineData("capture-fault")]
    [InlineData("short")]
    [InlineData("archive-fault")]
    public async Task Interrupted_or_incomparable_run_cannot_leave_an_orphan_or_emit_a_positive_badge(string fault)
    {
        var job = await Apply();
        Func<ComparisonSetup?>? confirm = null;
        switch (fault)
        {
            case "no-reboot": _boot = job.BootId; break;
            case "no-boot-id": _boot = Guid.Empty; break;
            case "interrupted": (job with { Step = RebootStep.RecoverOnly }).Publish(); break;
            case "scene": confirm = () => _setup with { Scene = "different" }; break;
            case "quality": confirm = () => _setup with { Quality = "low" }; break;
            case "generation": confirm = () => _setup with { FrameGeneration = ComparisonFrameGeneration.On }; break;
            case "cancel": confirm = () => null; break;
            case "target": _environment = _environment with { GameKey = new string('B', 64) }; break;
            case "exe-change": _environment = _environment with { LastWriteUtc = 2 }; break;
            case "driver": _environment = _environment with { Versions = new("1.1", "2.0", "3.0") }; break;
            case "system": _environment = _environment with { Versions = new("1.0", "2.0", "3.1") }; break;
            case "display": _environment = _environment with { Displays = "other" }; break;
            case "power-source": _environment = _environment with { OnAcPower = true }; break;
            case "power-plan": _environment = _environment with { PowerScheme = "other" }; break;
            case "missing-frames": File.Delete(RebootComparison.SamplePath(job.Before.Id)); break;
            case "corrupt-frames": File.AppendAllText(RebootComparison.SamplePath(job.Before.Id), "tamper"); break;
            case "wrong-game": _modify = r => r with { GameKey = "other" }; break;
            case "foreground": _modify = r => r with { ForegroundInterrupted = true }; break;
            case "lost": _modify = r => r with { EventsLost = 1 }; break;
            case "capture-fault": _modify = _ => throw new IOException("sample fault"); break;
            case "short": _modify = r => r with { SampleElapsedMs = 10_000 }; break;
            case "archive-fault": ComparisonPlanner.ArchiveEntryOverride = _ => throw new IOException("archive fault"); break;
        }
        var result = await Run(job.OperationId, setup: confirm);
        Assert.False(result.Ok);
        Assert.True(result.RolledBack, result.Error);
        Assert.Equal(1, _current);
        Assert.Equal(2, _writes);
        Assert.False(RebootComparison.Pending);
        Assert.Empty(GainArchiveService.LoadReadOnly().Entries);
    }

    [Fact]
    public async Task Unusable_baseline_refused_review_and_mixed_selections_never_write()
    {
        var targets = OptimizationCatalog.Items.Where(i => i.Reboot).ToList();
        Assert.Equal(20, targets.Count);
        foreach (var item in targets)
        {
            var result = await Run(reviewed: false, request: _request with { Items = [item.Id] });
            Assert.Equal("review-cancelled", result.ReasonCode);
        }
        Assert.Equal("invalid-request", (await Run(request: _request with { Items = ["hags", "mpo-off"] })).ReasonCode);
        Assert.Equal("invalid-request", (await Run(request: _request with { SampleSeconds = 10 })).ReasonCode);
        _modify = r => r with { ForegroundInterrupted = true };
        Assert.Equal("foreground-changed", (await Run()).ReasonCode);
        _boot = Guid.Empty;
        Assert.Equal("boot-unverified", (await Run()).ReasonCode);
        Assert.Equal(0, _writes);
        Assert.False(RebootComparison.Pending);
    }

    [Fact]
    public async Task Changed_target_is_never_forced_and_a_failed_rollback_preserves_its_only_receipt()
    {
        var job = await Apply();
        Assert.Equal("pending", (await Run()).ReasonCode);
        Assert.False(ComparisonPlanner.RollbackPending(Guid.NewGuid().ToString("N")).Ok);
        _current = 99;
        Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(RebootStep.RecoverOnly, RebootComparison.Load().Step);
        Assert.Equal(1, _writes);
        Assert.Equal(99, _current);
        _current = 2;
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.False(RebootComparison.Pending);
        Assert.Equal(1, _current);
    }

    [Fact]
    public async Task A_crash_during_write_can_only_recover_a_matching_local_pending_target()
    {
        var job = await Apply();
        var file = BackupService.ComparisonFile(job.BackupName);
        var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        var row = data["Records"]![0]!;
        row["MutationState"] = "pending";
        row["PostExisted"] = null;
        row["PostValue"] = null;
        File.WriteAllText(file, data.ToJsonString());
        (job with { Step = RebootStep.Applying, BackupDigest = null }).Publish();
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(1, _current);
        Assert.False(RebootComparison.Pending);
    }

    [Fact]
    public async Task A_marker_that_cannot_be_flushed_prevents_every_system_write()
    {
        Directory.CreateDirectory(RebootComparison.Marker);
        var result = await Run();
        Assert.False(result.Ok);
        Assert.Equal(0, _writes);
        Assert.Equal(1, _current);
    }

    [Fact]
    public async Task A_fault_reported_after_the_write_rolls_back_the_same_operation()
    {
        var write = RegistryHelper.SetOverride!;
        RegistryHelper.SetOverride = (hive, key, name, value, kind) =>
        {
            write(hive, key, name, value, kind);
            if (_writes == 1) throw new IOException("readback interrupted");
        };
        var result = await Run();
        Assert.False(result.Ok);
        Assert.True(result.RolledBack, result.Error);
        Assert.Equal(1, _current);
        Assert.Equal(2, _writes);
        Assert.False(RebootComparison.Pending);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("missing")]
    [InlineData("changed-original")]
    [InlineData("foreign-machine")]
    public async Task Invalid_backup_never_consumes_the_marker_or_uses_another_snapshot(string damage)
    {
        var older = BackupService.Capture(["hags"], null);
        var job = await Apply();
        var file = BackupService.ComparisonFile(job.BackupName);
        var original = File.ReadAllText(file);
        var data = System.Text.Json.Nodes.JsonNode.Parse(original)!;
        if (damage == "missing") File.Delete(file);
        else if (damage == "foreign-machine") RebootConditions.MachineOverride = () => "different";
        else
        {
            if (damage == "truncated") data["Records"] = new System.Text.Json.Nodes.JsonArray();
            else data["Records"]![0]!["OldValue"] = 4;
            File.WriteAllText(file, data.ToJsonString());
        }
        Assert.False((await Run(job.OperationId)).Ok);
        Assert.Equal(job.OperationId, RebootComparison.Load().OperationId);
        Assert.Equal(1, _writes);
        Assert.True(File.Exists(older));
        RebootConditions.MachineOverride = () => _environment.Machine;
        File.WriteAllText(file, original);
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(1, _current);
    }

    [Fact]
    public async Task Recovery_only_receipt_still_requires_the_post_write_digest()
    {
        var job = await Apply();
        var damaged = job with { BackupDigest = null };
        Assert.Equal("Str.RebootMarkerInvalid", damaged.ResumeBlock(_boot));
        foreach (var step in new[] { RebootStep.AwaitingRestart, RebootStep.RecoverOnly })
        {
            (damaged with { Step = step }).Publish();
            Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
            Assert.Equal(job.OperationId, RebootComparison.Load().OperationId);
            Assert.Equal(1, _writes);
        }
        job.Publish();
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(1, _current);
    }

    [Fact]
    public async Task Crash_after_persisting_restored_progress_does_not_repeat_the_write()
    {
        var job = await Apply();
        var file = BackupService.ComparisonFile(job.BackupName);
        // Crash after the ordinary restore committed its audit file, before deleting the marker.
        var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        data["Records"]![0]!["Restored"] = true;
        _current = 1;
        _writes++;
        File.WriteAllText(file, data.ToJsonString());
        File.Move(file, file + ".restored");
        var receipt = ComparisonPlanner.RollbackPending(job.OperationId);
        Assert.True(receipt.Ok, receipt.Error);
        Assert.Equal(2, _writes);
        Assert.False(RebootComparison.Pending);
    }

    [Fact]
    public async Task Administrator_loss_and_conflicting_owners_never_overwrite_a_pending_operation()
    {
        var job = await Apply();
        AdminHelper.IsAdministratorOverride = () => false;
        Assert.Equal("needs-admin", (await Run(job.OperationId)).ReasonCode);
        Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        AdminHelper.IsAdministratorOverride = () => true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeOptimizationEngine.ApplyItemsWithReceiptAsync(["hags"], null));
        Assert.Equal(job.OperationId, RebootComparison.Load().OperationId);
        Assert.Equal(1, _writes);
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
    }

    [Fact]
    public async Task Forged_or_future_marker_cannot_redirect_a_restore_or_remove_valid_state()
    {
        var job = await Apply();
        foreach (var invalid in new[] { job with { BackupName = @"..\other.json" }, job with { Schema = 2 } })
        {
            invalid.Publish();
            Assert.Throws<InvalidDataException>(() => RebootComparison.Load());
        }
        (job with { BackupName = Path.GetFileName(BackupService.Capture(["hags"], null)) }).Publish();
        Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.True(RebootComparison.Pending);
        Assert.Equal(1, _writes);
        job.Publish();
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(1, _current);
    }

    [Theory]
    [InlineData("original")]
    [InlineData("empty")]
    [InlineData("false-progress")]
    [InlineData("foreign-post")]
    public async Task Interrupted_apply_requires_the_exact_preimage_and_planned_target(string fault)
    {
        var job = await Apply();
        var file = BackupService.ComparisonFile(job.BackupName);
        var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        var row = data["Records"]![0]!;
        if (fault == "original") row["OldValue"] = 77;
        if (fault == "empty") data["Records"] = new System.Text.Json.Nodes.JsonArray();
        if (fault == "false-progress") row["Restored"] = true;
        if (fault == "foreign-post") row["PostValue"] = _current = 99;
        File.WriteAllText(file, data.ToJsonString());
        (job with { Step = RebootStep.Applying, BackupDigest = null }).Publish();
        var result = ComparisonPlanner.RollbackPending(job.OperationId);
        Assert.False(result.Ok);
        Assert.Equal(job.OperationId, RebootComparison.Load().OperationId);
        Assert.Equal(fault == "foreign-post" ? 99 : 2, _current);
        Assert.Equal(1, _writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Progress_alone_cannot_confirm_that_the_original_was_restored(bool archived)
    {
        var job = await Apply();
        var file = BackupService.ComparisonFile(job.BackupName);
        var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        data["Records"]![0]!["Restored"] = true;
        File.WriteAllText(file, data.ToJsonString());
        if (archived) File.Move(file, file + ".restored");
        Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(job.OperationId, RebootComparison.Load().OperationId);
        Assert.Equal(1, _writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Crash_after_restore_reconciles_the_matching_journal_without_another_write(bool persisted)
    {
        var job = await Apply();
        var file = BackupService.ComparisonFile(job.BackupName);
        var journal = Path.Combine(Path.GetDirectoryName(file)!, ".restore-inflight.json");
        BackupService.RestoreProgressWriteOverride = (path, json) =>
        {
            if (persisted) File.WriteAllText(path, json);
            throw new IOException("progress interrupted");
        };
        try { Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok); }
        finally { BackupService.RestoreProgressWriteOverride = null; }
        Assert.True(File.Exists(journal));
        Assert.Equal(1, _current);
        Assert.Equal(2, _writes);
        var recovered = ComparisonPlanner.RollbackPending(job.OperationId);
        Assert.True(recovered.Ok, recovered.Error);
        Assert.False(RebootComparison.Pending);
        Assert.False(File.Exists(journal));
        Assert.True(File.Exists(file + ".restored"));
        Assert.Equal(2, _writes);
    }

    [Fact]
    public async Task Already_original_state_is_verified_without_a_redundant_write()
    {
        var job = await Apply();
        _current = 1;
        var result = ComparisonPlanner.RollbackPending(job.OperationId);
        Assert.True(result.Ok, result.Error);
        Assert.False(RebootComparison.Pending);
        Assert.Equal(1, _writes);
    }

    [Theory]
    [InlineData("boot")]
    [InlineData("scene")]
    [InlineData("environment")]
    public async Task Damaged_locked_conditions_prevent_resume_but_do_not_break_the_rollback(string changed)
    {
        var job = await Apply();
        var setup = _setup;
        if (changed == "boot")
        {
            _boot = job.BootId;
            job = job with { BootId = Guid.NewGuid() };
        }
        if (changed == "scene")
        {
            setup = _setup with { Scene = "other" };
            job = job with { Before = job.Before with { Conditions = new(setup, null) } };
        }
        if (changed == "environment")
        {
            _environment = _environment with { Hardware = "other" };
            job = job with { Environment = _environment };
        }
        job.Publish();
        var result = await Run(job.OperationId, setup: () => setup);
        Assert.False(result.Ok);
        Assert.True(result.RolledBack, result.Error);
        Assert.Equal(1, _samples);
        Assert.Equal(1, _current);
        Assert.False(RebootComparison.Pending);
        Assert.Empty(GainArchiveService.LoadReadOnly().Entries);
    }

    [Fact]
    public async Task Other_recovery_paths_cannot_consume_a_pending_comparison_or_restore_older_values()
    {
        _current = 0;
        var older = BackupService.Capture(["hags"], null);
        _current = 1;
        var job = await Apply();
        Assert.NotEmpty(BackupService.RestoreSystemBackups(["hags"]).Failures);
        Assert.NotEmpty(BackupService.RestoreOperationBackup(older, ["hags"]).Failures);
        Assert.Equal(1, _writes);
        Assert.Equal(2, _current);
        Assert.True(File.Exists(older));
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(1, _current);
    }

    [Fact]
    public async Task Another_owner_is_a_retryable_result_and_cannot_replace_the_receipt()
    {
        var job = await Apply();
        using (RebootComparison.Lock())
        {
            Assert.False((await Run(job.OperationId)).Ok);
            Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
            Assert.Equal(1, _writes);
            Assert.Equal(job.OperationId, RebootComparison.Load().OperationId);
        }
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
    }

    [Theory]
    [InlineData("keyboard-latency")]
    [InlineData("mouse-latency")]
    public async Task A_queue_changed_after_backup_is_not_overwritten(string itemId)
    {
        int stored = 5;
        RegistryHelper.SnapshotOverride = (_, _, _) => new(true, stored, RegistryValueKind.DWord);
        RegistryHelper.SetOverride = (_, _, _, _, _) => _writes++;
        var result = await NativeOptimizationEngine.ApplyItemsWithReceiptAsync([itemId], null,
            captured: _ => stored = 6);
        Assert.False(Assert.Single(result.Results).Ok);
        Assert.Equal(0, _writes);
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("reused")]
    public void Reassigned_adapter_slot_or_removed_interface_cannot_be_recreated_on_restore(string damage)
    {
        var nic = damage == "reused";
        var file = BackupService.Capture([], null);
        var path = nic
            ? @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0001"
            : @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{11111111-2222-3333-4444-555555555555}";
        var row = new BackupRecord
        {
            Id = nic ? "nic-power-save-off" : "net-nagle-off", Hive = "LocalMachine", Path = path,
            Name = nic ? "PnPCapabilities" : "TcpAckFrequency", OldValue = 0, Existed = true,
            DeviceFingerprint = nic ? new string('F', 64) : null,
            SecondaryExisted = nic ? null : true, SecondaryValue = nic ? null : 0,
            SecondaryPath = nic ? null : path, SecondaryName = nic ? null : "TCPNoDelay",
            SecondaryHive = nic ? null : "LocalMachine", MutationState = "applied",
            PostExisted = true, PostValue = nic ? 24 : 1, SecondaryPostExisted = nic ? null : true,
            SecondaryPostValue = nic ? null : 1
        };
        var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        data["Records"] = System.Text.Json.JsonSerializer.SerializeToNode(new[] { row });
        File.WriteAllText(file, data.ToJsonString());
        RegistryHelper.KeyExistsOverride = (_, _) => nic;
        RegistryHelper.SnapshotOverride = (_, _, name) => name == "NetCfgInstanceId"
            ? new(true, "{77777777-2222-3333-4444-555555555555}", RegistryValueKind.String)
            : new(true, nic ? 24 : 1, RegistryValueKind.DWord);
        RegistryHelper.SetOverride = (_, _, _, _, _) => _writes++;
        var result = BackupService.RestoreOperationBackup(file, [row.Id]);
        Assert.NotEmpty(result.Failures);
        Assert.Equal(0, _writes);
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_backed_up_interfaces_can_change_and_a_changed_secondary_blocks_the_whole_batch(bool drift)
    {
        const string root = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\";
        var interfaces = Enumerable.Range(1, 3).Select(i => root + $"{{11111111-2222-3333-4444-{i:D12}}}").ToArray();
        var rows = interfaces.Take(2).Select(path => new BackupRecord
        {
            Id = "net-nagle-off", Hive = "LocalMachine", Path = path, Name = "TcpAckFrequency",
            SecondaryExisted = true, SecondaryValue = 0, SecondaryPath = path, SecondaryName = "TCPNoDelay",
            SecondaryHive = "LocalMachine", MutationState = "pending"
        }).ToArray();
        var values = interfaces.ToDictionary(path => (path, "TCPNoDelay"), _ => 0);
        if (drift) values[(interfaces[1], "TCPNoDelay")] = 9;
        RegistryHelper.KeyExistsOverride = (_, path) => interfaces.Contains(path);
        RegistryHelper.SnapshotOverride = (_, path, name) => values.TryGetValue((path, name), out var value)
            ? new(true, value, RegistryValueKind.DWord) : new(false, null, RegistryValueKind.None);
        RegistryHelper.SetOverride = (_, path, name, value, _) => { ++_writes; values[(path, name)] = (int)value; };
        var result = Assert.Single(NativeOptimizationEngine.ApplyAll(["net-nagle-off"], null, _ => rows));
        Assert.Equal(!drift, result.Ok);
        Assert.Equal(drift ? 0 : 4, _writes);
        Assert.Equal(0, values[(interfaces[2], "TCPNoDelay")]);
        Assert.False(values.ContainsKey((interfaces[2], "TcpAckFrequency")));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("truncated")]
    [InlineData("empty")]
    public async Task Loss_of_the_resume_document_still_allows_only_the_original_rollback(string damage)
    {
        var job = await Apply();
        if (damage == "missing") File.Delete(RebootComparison.Marker);
        else File.WriteAllText(RebootComparison.Marker, damage == "empty" ? "" : "{\"Step\":2,");
        Assert.True(RebootComparison.Pending);
        var recovered = RebootComparison.Load();
        Assert.Equal(job.OperationId, recovered.OperationId);
        Assert.NotNull(recovered.ResumeBlock(_boot));
        Assert.False(ComparisonPlanner.RollbackPending(Guid.NewGuid().ToString("N")).Ok);
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(1, _samples);
        Assert.Equal(2, _writes);
        Assert.Equal(1, _current);
        Assert.False(RebootComparison.Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Broken_rollback_copy_cannot_strand_a_verified_primary(bool interrupted)
    {
        var job = await Apply();
        if (interrupted) (job with { Step = RebootStep.RecoverOnly }).Publish();
        File.WriteAllText(Path.Combine(_root, "reboot-rollback.json"), "{");
        Assert.False(ComparisonPlanner.RollbackPending(Guid.NewGuid().ToString("N")).Ok);
        var result = ComparisonPlanner.RollbackPending(job.OperationId);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, _current);
        Assert.Equal(2, _writes);
        Assert.False(RebootComparison.Pending);
    }

    [Fact]
    public async Task A_parseable_foreign_rollback_copy_blocks_sampling_and_rollback()
    {
        var job = await Apply();
        var other = job with { OperationId = Guid.NewGuid().ToString("N") };
        other.SaveRollback();
        Assert.False((await Run(job.OperationId)).Ok);
        Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(1, _samples);
        Assert.Equal(1, _writes);
        Assert.Equal(job, RebootComparison.Load());
        job.SaveRollback();
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
    }

    [Fact]
    public async Task The_last_sample_cannot_retire_another_operations_marker()
    {
        var job = await Apply();
        var replacement = job with { OperationId = Guid.NewGuid().ToString("N") };
        _modify = run => { replacement.Publish(); return run; };
        var result = await Run(job.OperationId);
        Assert.False(result.Ok);
        Assert.Equal(replacement.OperationId, RebootComparison.Load().OperationId);
        Assert.Equal(1, _writes);
        Assert.Empty(GainArchiveService.LoadReadOnly().Entries);
        job.Publish();
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(1, _current);
    }

    [Fact]
    public async Task General_review_cannot_consume_a_comparison_restore_journal_or_change_its_seal()
    {
        var job = await Apply();
        var file = BackupService.ComparisonFile(job.BackupName);
        var journal = Path.Combine(Path.GetDirectoryName(file)!, ".restore-inflight.json");
        BackupService.RestoreProgressWriteOverride = (_, _) => throw new IOException("interrupted after restore");
        try { Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok); }
        finally { BackupService.RestoreProgressWriteOverride = null; }
        var marker = File.ReadAllBytes(journal);
        var backup = File.ReadAllBytes(file);
        Assert.Throws<InvalidOperationException>(() => BackupService.ReviewInterrupted());
        Assert.Equal(backup, File.ReadAllBytes(file));
        Assert.Equal(marker, File.ReadAllBytes(journal));
        Assert.Equal(2, _writes);
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(2, _writes);
        Assert.False(RebootComparison.Pending);
    }

    [Fact]
    public async Task Reboot_queued_before_a_failed_restore_cannot_reuse_a_later_unrelated_journal()
    {
        var job = await Apply();
        var file = BackupService.ComparisonFile(job.BackupName);
        var journal = Path.Combine(Path.GetDirectoryName(file)!, ".restore-inflight.json");
        BackupService.RestoreProgressWriteOverride = (_, _) => throw new IOException("restore interruption");
        try { Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok); }
        finally { BackupService.RestoreProgressWriteOverride = null; }
        var original = File.ReadAllText(journal);
        var originalBackup = File.ReadAllText(file);
        var json = System.Text.Json.Nodes.JsonNode.Parse(original)!;
        json["RecordFingerprint"] = new string('B', 64);
        File.WriteAllText(journal, json.ToJsonString());
        Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(originalBackup, File.ReadAllText(file));
        Assert.True(RebootComparison.Pending);
        Assert.Equal(2, _writes);
        File.WriteAllText(journal, original);
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(2, _writes);
    }

    [Fact]
    public async Task Explicit_retry_can_complete_a_restore_interrupted_before_the_first_native_write()
    {
        var job = await Apply();
        var file = BackupService.ComparisonFile(job.BackupName);
        var journal = Path.Combine(Path.GetDirectoryName(file)!, ".restore-inflight.json");
        BackupService.RestoreRecordOverride = _ => throw new IOException("before restore write");
        try { Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok); }
        finally { BackupService.RestoreRecordOverride = null; }
        Assert.True(File.Exists(journal));
        Assert.Equal(2, _current);
        _current = 23;
        Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(1, _writes);
        Assert.True(File.Exists(journal));
        _current = 2;
        var retry = ComparisonPlanner.RollbackPending(job.OperationId);
        Assert.True(retry.Ok, retry.Error);
        Assert.Equal(1, _current);
        Assert.Equal(2, _writes);
        Assert.False(File.Exists(journal));
        Assert.False(RebootComparison.Pending);
    }

    [Fact]
    public async Task Zero_write_conflict_releases_the_comparison_without_reverting_an_external_change()
    {
        var reads = 0;
        RegistryHelper.SnapshotOverride = (_, _, name) =>
        {
            if (name == "HwSchMode" && ++reads == 2) _current = 2;
            return new(true, _current, RegistryValueKind.DWord);
        };
        var result = await Run();
        Assert.Equal("apply-failed", result.ReasonCode);
        Assert.Empty(result.AppliedIds);
        Assert.False(result.RolledBack);
        Assert.Equal(0, _writes);
        Assert.Equal(2, _current);
        Assert.False(RebootComparison.Pending);
        Assert.Equal("review-cancelled", (await Run(reviewed: false)).ReasonCode);
    }

    private sealed class PowerFixture
    {
        internal const string Plan = "381b4222-f694-41f0-9685-ff5bb260df2e";
        internal const string Other = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
        internal string Active = Plan;
        internal int Aspm = 2, Usb = 1, Boost = 1;
        internal readonly List<string> Writes = [];
        internal Action? AfterFirstRead, AfterFirstWrite;
        internal Action<string>? AfterRead;
        internal bool UsbUnsupported;

        internal PowerFixture()
        {
            NativePowerSettings.ReadOverride = (plan, _, key) =>
            {
                Assert.Equal(Plan, plan);
                var value = key[..4] switch { "ee12" => Aspm, "48e6" => Usb, "be33" => Boost, _ => throw new InvalidDataException() };
                var callback = AfterFirstRead;
                AfterFirstRead = null;
                callback?.Invoke();
                AfterRead?.Invoke(key[..4]);
                return value;
            };
            NativeSystem.RunOverride = (exe, args) =>
            {
                Assert.Equal("powercfg.exe", exe);
                if (args[0] == "-getactivescheme") return new(0, Active, "");
                Assert.Equal(Plan, args[1]);
                if (args[0] == "-setactive") { Writes.Add("activate"); Active = args[1]; }
                else
                {
                    Assert.Equal("-setacvalueindex", args[0]);
                    var key = args[3][..4];
                    if (UsbUnsupported && key == "48e6") return new(1, "", "not supported");
                    Writes.Add(key + "=" + args[4]);
                    var value = int.Parse(args[4]);
                    switch (key)
                    {
                        case "ee12": Aspm = value; break;
                        case "48e6": Usb = value; break;
                        case "be33": Boost = value; break;
                        default: throw new InvalidDataException();
                    }
                    if (Writes.Count == 1) AfterFirstWrite?.Invoke();
                }
                return new(0, "", "");
            };
        }
    }

    [Theory]
    [InlineData("pcie-aspm-off")]
    [InlineData("power-tuning")]
    public async Task Power_replay_skips_already_effective_settings(string id)
    {
        var power = new PowerFixture { Aspm = 0, Usb = 0, Boost = 2 };
        var result = await Run(request: _request with { Items = [id] });
        Assert.Equal("no-changes", result.ReasonCode);
        Assert.Empty(power.Writes);
        Assert.Empty(result.AppliedIds);
        Assert.False(result.RolledBack);
        Assert.False(result.WaitingForRestart);
        Assert.False(RebootComparison.Pending);
    }

    [Theory]
    [InlineData("pcie-aspm-off", true)]
    [InlineData("pcie-aspm-off", false)]
    [InlineData("power-tuning", true)]
    [InlineData("power-tuning", false)]
    public async Task Power_replay_rechecks_plan_and_snapshot_before_writing(string id, bool switchPlan)
    {
        var power = new PowerFixture();
        power.AfterFirstRead = () =>
        {
            if (switchPlan) power.Active = PowerFixture.Other;
            else if (id == "pcie-aspm-off") power.Aspm = 1;
            else power.Usb = 0;
        };
        var result = await Run(request: _request with { Items = [id] });
        Assert.Empty(power.Writes);
        Assert.Equal("apply-failed", result.ReasonCode);
        Assert.False(RebootComparison.Pending);
    }

    [Theory]
    [InlineData("pcie-aspm-off")]
    [InlineData("power-tuning")]
    public async Task Power_replay_never_reactivates_a_plan_switched_after_the_first_write(string id)
    {
        var power = new PowerFixture();
        power.AfterFirstWrite = () => power.Active = PowerFixture.Other;
        var result = await Run(request: _request with { Items = [id] });
        Assert.Equal("apply-failed", result.ReasonCode);
        Assert.True(result.RolledBack, result.Error);
        Assert.Equal(PowerFixture.Other, power.Active);
        Assert.DoesNotContain("activate", power.Writes);
        Assert.DoesNotContain("be33=2", power.Writes);
        Assert.Equal((2, 1, 1), (power.Aspm, power.Usb, power.Boost));
        Assert.False(RebootComparison.Pending);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Power_replay_does_not_claim_external_boost_after_a_partial_write(int external)
    {
        var power = new PowerFixture();
        power.AfterFirstWrite = () => power.Boost = external;
        var result = await Run(request: _request with { Items = ["power-tuning"] });
        Assert.False(result.Ok);
        Assert.Equal(["48e6=0"], power.Writes);
        Assert.Equal(external, power.Boost);
        var job = RebootComparison.Load();
        Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(["48e6=0"], power.Writes);
        power.Boost = 1;
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(1, power.Usb);
        Assert.False(RebootComparison.Pending);
    }

    [Fact]
    public async Task Power_replay_does_not_claim_boost_changed_between_verification_and_dispatch()
    {
        var power = new PowerFixture();
        power.AfterRead = key =>
        {
            if (key != "be33" || power.Writes.Count != 1) return;
            power.AfterRead = null;
            power.Boost = 2;
        };
        var result = await Run(request: _request with { Items = ["power-tuning"] });
        Assert.False(result.Ok);
        Assert.Equal(["48e6=0"], power.Writes);
        Assert.Equal(2, power.Boost);
        var job = RebootComparison.Load();
        var file = BackupService.ComparisonFile(job.BackupName);
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        var row = json["Records"]![0]!;
        Assert.Equal(1, row["PostBoostValue"]!.GetValue<int>());
        // Simulate interruption before finalizing the partial operation.
        row["MutationState"] = "pending";
        File.WriteAllText(file, json.ToJsonString());
        var pending = File.ReadAllBytes(file);
        Assert.Throws<InvalidOperationException>(() => BackupService.ReviewInterrupted());
        Assert.Equal(pending, File.ReadAllBytes(file));
        Assert.False(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(["48e6=0"], power.Writes);
        power.Boost = 1;
        Assert.True(ComparisonPlanner.RollbackPending(job.OperationId).Ok);
        Assert.Equal(["48e6=0", "48e6=1", "activate"], power.Writes);
    }

    [Fact]
    public async Task An_aspm_conflict_after_journaling_cannot_lock_other_restores_before_the_first_command()
    {
        var power = new PowerFixture();
        var receipt = await NativeOptimizationEngine.ApplyItemsWithReceiptAsync(["pcie-aspm-off"], null);
        Assert.True(Assert.Single(receipt.Results).Changed);
        var journal = Path.Combine(Path.GetDirectoryName(receipt.BackupFile)!, ".restore-inflight.json");
        var read = NativePowerSettings.ReadOverride!;
        NativePowerSettings.ReadOverride = (plan, group, key) =>
        {
            if (File.Exists(journal)) power.Aspm = 1;
            return read(plan, group, key);
        };
        power.Writes.Clear();
        Assert.NotEmpty(BackupService.RestoreOperationBackup(receipt.BackupFile, ["pcie-aspm-off"]).Failures);
        Assert.Empty(power.Writes);
        Assert.Equal(1, power.Aspm);
        Assert.False(File.Exists(journal));
        Assert.False(Assert.Single(BackupService.ReadRecords(receipt.BackupFile)).Restored);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_boost_conflict_keeps_the_journal_only_if_usb_was_already_written(bool wroteUsb)
    {
        var power = new PowerFixture { Usb = wroteUsb ? 1 : 0 };
        var receipt = await NativeOptimizationEngine.ApplyItemsWithReceiptAsync(["power-tuning"], null);
        Assert.True(Assert.Single(receipt.Results).Changed);
        var journal = Path.Combine(Path.GetDirectoryName(receipt.BackupFile)!, ".restore-inflight.json");
        var read = NativePowerSettings.ReadOverride!;
        NativePowerSettings.ReadOverride = (plan, group, key) =>
        {
            if (File.Exists(journal) && key.StartsWith("be33", StringComparison.Ordinal)) power.Boost = 3;
            return read(plan, group, key);
        };
        power.Writes.Clear();
        Assert.NotEmpty(BackupService.RestoreOperationBackup(receipt.BackupFile, ["power-tuning"]).Failures);
        if (wroteUsb) Assert.Equal(["48e6=1"], power.Writes);
        else Assert.Empty(power.Writes);
        Assert.Equal(3, power.Boost);
        Assert.Equal(wroteUsb, File.Exists(journal));
        Assert.False(Assert.Single(BackupService.ReadRecords(receipt.BackupFile)).Restored);
    }

    [Fact]
    public void General_review_never_acquires_ownership_of_an_unattempted_power_field()
    {
        var power = new PowerFixture();
        var file = BackupService.Capture([], null);
        var row = Assert.Single(BackupService.AppendCapture(file, "power-tuning", null));
        row.SavePowerIntent!(0, 0);
        power.Usb = 0;
        power.Boost = 2; // external after the USB write, no Boost command was dispatched
        var original = File.ReadAllBytes(file);
        Assert.Throws<BackupCompatibilityException>(() => BackupService.ReviewInterrupted());
        Assert.Equal(original, File.ReadAllBytes(file));
        Assert.Empty(power.Writes);
        power.Boost = 1;
        var review = BackupService.ReviewInterrupted();
        Assert.Equal(1, BackupService.ConfirmInterruptedReview(review));
        power.Boost = 2;
        Assert.NotEmpty(BackupService.RestoreOperationBackup(file, ["power-tuning"]).Failures);
        Assert.Empty(power.Writes);
        power.Boost = 1;
        Assert.Empty(BackupService.RestoreOperationBackup(file, ["power-tuning"]).Failures);
        Assert.Equal(["48e6=1", "activate"], power.Writes);
    }

    [Fact]
    public async Task Power_replay_skips_only_the_unsupported_setting_in_an_ordinary_apply()
    {
        var power = new PowerFixture { UsbUnsupported = true };
        var receipt = await NativeOptimizationEngine.ApplyItemsWithReceiptAsync(["power-tuning"], null);
        Assert.True(Assert.Single(receipt.Results) is { Ok: true, Changed: true, Skipped: false });
        Assert.Equal(["be33=2", "activate"], power.Writes);
        var row = Assert.Single(BackupService.ReadRecords(receipt.BackupFile));
        Assert.Equal(1, row.PostUsbValue);
        Assert.Equal(2, row.PostBoostValue);
        Assert.Empty(BackupService.RestoreOperationBackup(receipt.BackupFile, ["power-tuning"]).Failures);
        Assert.Equal(["be33=2", "activate", "be33=1", "activate"], power.Writes);
    }

    [Fact]
    public async Task Power_replay_writes_only_the_changed_field_and_can_restore_it()
    {
        var power = new PowerFixture { Usb = 0 };
        var result = await Run(request: _request with { Items = ["power-tuning"] });
        Assert.True(result.WaitingForRestart, result.Error);
        Assert.Equal(["be33=2", "activate"], power.Writes);
        Assert.True(ComparisonPlanner.RollbackPending(RebootComparison.Load().OperationId).Ok);
        Assert.Equal(["be33=2", "activate", "be33=1", "activate"], power.Writes);
        Assert.False(RebootComparison.Pending);
    }

    public void Dispose()
    {
        UserDataPaths.RootOverride = null;
        AdminHelper.IsAdministratorOverride = null;
        RebootComparison.BootOverride = null;
        RebootConditions.ReadOverride = null;
        RebootConditions.MachineOverride = null;
        RegistryHelper.SnapshotOverride = null;
        RegistryHelper.KeyExistsOverride = null;
        RegistryHelper.SetOverride = null;
        RegistryHelper.DeleteOverride = null;
        NativeSystem.RunOverride = null;
        NativePowerSettings.ReadOverride = null;
        ComparisonPlanner.CaptureOverride = null;
        ComparisonPlanner.ArchiveEntryOverride = null;
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
