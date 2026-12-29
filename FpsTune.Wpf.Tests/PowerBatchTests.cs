using FpsTune.Wpf.Core;
using Microsoft.Win32;
using Xunit;

namespace FpsTune.Wpf.Tests;

// Exercise the real per-item callbacks with a captured plan and simulated powercfg.
[Collection("BackupService serial")]
public sealed class PowerBatchTests : IDisposable
{
    private const string Original = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string Other = "a1841308-3541-4fab-bc81-f71556f20b4a";
    private const string Ultimate = "e9a42b02-d5df-448d-aa00-03f14749eb61";
    private readonly string _dir = Directory.CreateTempSubdirectory("power-batch-").FullName;
    private readonly Func<bool>? _overlay = NativePowerOverlay.SupportedOverride;
    private readonly Dictionary<(string Plan, string Setting), int> _values = [];
    private readonly List<string> _indexWrites = [];
    private readonly List<string> _captured = [];
    private readonly string _file;
    private string _active = Original;
    private string? _created;
    private string _fault = "";
    private int _fingerprints;

    public PowerBatchTests()
    {
        BackupService.BackupDirOverride = _dir;
        NativePowerOverlay.SupportedOverride = () => false;
        OptimizationCatalog.Invalidate();
        RegistryHelper.SnapshotOverride = (hive, _, name) =>
        {
            Assert.Equal(RegistryHive.CurrentUser, hive);
            Assert.Equal("EnableTransparency", name);
            return new(true, 0, RegistryValueKind.DWord);
        };
        RegistryHelper.SetOverride = (_, _, _, _, _) => throw new InvalidOperationException("Unexpected registry write.");
        NativePowerSettings.ReadOverride = (plan, _, setting) => _values.GetValueOrDefault((plan, setting), 1);
        NativePowerSettings.FingerprintOverride = plan =>
        {
            Assert.Equal(_created, plan);
            if (++_fingerprints == 2 && _fault == "readback") _active = Other;
            return new string('A', 64);
        };
        NativeSystem.RunOverride = (_, args) =>
        {
            switch (args[0])
            {
                case "-getactivescheme": return new(0, _active, "");
                case "-duplicatescheme": _created = args[2]; break;
                case "-changename":
                    if (_fault == "rename") _active = Other;
                    break;
                case "-setactive":
                    _active = args[1];
                    if (_fault == "timeout")
                        return NativeSystem.ReadReceipt(0, Task.FromResult(""), Task.FromResult(""), TimeSpan.Zero);
                    break;
                case "-setacvalueindex":
                    _indexWrites.Add(args[1]);
                    _values[(args[1], args[3])] = int.Parse(args[4]);
                    break;
                default: throw new InvalidOperationException("Unexpected command.");
            }
            return new(0, "", "");
        };
        _file = BackupService.Capture([], null);
    }

    private IReadOnlyList<OptimizationApplyResult> Apply(params string[] ids) =>
        NativeOptimizationEngine.ApplyAll(ids, null, id =>
        {
            _captured.Add(id);
            if (id == "power-ultimate" && _fault == "capture") throw new IOException("capture failed");
            if (id == "pcie-aspm-off" && _fault == "next") _active = Other;
            return BackupService.AppendCapture(_file, id, null);
        }, result =>
        {
            BackupService.CompleteCapture(_file, result);
            if (result.Id == "power-ultimate" && _fault == "finalize") throw new IOException("finalize failed");
        });

    public void Dispose()
    {
        RegistryHelper.SnapshotOverride = null;
        RegistryHelper.SetOverride = null;
        BackupService.BackupDirOverride = null;
        NativePowerSettings.FingerprintOverride = null;
        NativePowerSettings.ReadOverride = null;
        NativeSystem.RunOverride = null;
        NativePowerOverlay.SupportedOverride = _overlay;
        OptimizationCatalog.Invalidate();
        Directory.Delete(_dir, recursive: true);
    }

    [Theory]
    [InlineData("capture", "power-tuning")]
    [InlineData("timeout", "cpu-max-ac")]
    [InlineData("rename", "pcie-aspm-off")]
    [InlineData("finalize", "wifi-performance-ac")]
    [InlineData("readback", "disk-awake-ac")]
    public void A_failed_switch_blocks_plan_writes_but_allows_independent_items(string fault, string dependent)
    {
        _fault = fault;
        var results = Apply("power-ultimate", "transparency-off", dependent);
        Assert.False(results[0].Ok);
        Assert.True(results[1].Ok && !results[1].Skipped);
        Assert.Empty(_indexWrites);
        Assert.False(results[2].Ok);
        Assert.True(results[2].Skipped);
        Assert.False(results[2].StateUncertain);
        Assert.DoesNotContain(dependent, _captured);
        Assert.DoesNotContain(BackupService.ReadRecords(_file), r => r.Id == dependent);
        Assert.Equal(fault switch { "capture" => Original, "timeout" or "finalize" => _created, _ => Other }, _active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Later_captures_cannot_redirect_a_batch_to_a_different_active_plan(bool create)
    {
        _fault = "next";
        var results = Apply(create ? "power-ultimate" : "cpu-max-ac", "pcie-aspm-off");
        Assert.True(results[0].Ok);
        Assert.Equal(Other, _active);
        Assert.DoesNotContain(Other, _indexWrites);
        Assert.Equal(FailureKind.TargetChanged, results[1].Issue?.Cause);
        Assert.False(results[1].StateUncertain);
        var row = Assert.Single(BackupService.ReadRecords(_file), r => r.Id == "pcie-aspm-off");
        Assert.True(row.Restored);
        Assert.Equal("unchanged", row.MutationState);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_requested_switch_precedes_its_settings_even_when_the_input_is_in_catalog_order(bool alreadyUltimate)
    {
        if (alreadyUltimate) _active = Ultimate;
        var results = Apply("cpu-max-ac", "power-ultimate", "pcie-aspm-off");
        Assert.All(results, r => Assert.True(r.Ok, r.Message));
        Assert.Equal(["power-ultimate", "cpu-max-ac", "pcie-aspm-off"], _captured);
        Assert.Equal(alreadyUltimate, _created is null);
        Assert.Equal(alreadyUltimate ? Ultimate : _created, _active);
        Assert.Equal(new[] { _active, _active }, _indexWrites);
    }

    [Fact]
    public void A_pending_switch_also_protects_the_plan_against_a_second_batch()
    {
        _fault = "timeout";
        Assert.True(Assert.Single(Apply("power-ultimate")).StateUncertain);
        Assert.Throws<InvalidOperationException>(() => BackupService.EnsureNoPendingWrites(["cpu-epp-ac"]));
        Assert.Throws<InvalidOperationException>(() => BackupService.EnsureNoPendingWrites(["power-tuning"]));
        BackupService.EnsureNoPendingWrites(["transparency-off"]);
        Assert.Empty(_indexWrites);
    }
}
