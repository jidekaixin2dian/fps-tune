using System.IO;
using System.Text.Json;
using System.Windows;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class ComparisonProofCardTests : IDisposable
{
    public ComparisonProofCardTests() => Str.HeadlessChinese = true;
    public void Dispose() => Str.HeadlessChinese = false;
    private static ProofCardData SampleData(string verdictCode = VerdictCodes.VerdictConfirmed, bool rolledBack = false) => new(
        AppVersion: "0.11.0",
        CapturedAt: new DateTimeOffset(2026, 12, 22, 20, 30, 0, TimeSpan.FromHours(8)),
        GameDisplayName: "无畏契约",
        Scene: "训练场固定路线",
        ItemSummary: "关闭 MPO 叠加",
        IsSingleItem: true,
        HardwareCpu: "Intel Core i7-14700K",
        HardwareGpu: "NVIDIA GeForce RTX 4070 Ti",
        HardwareDriver: "566.36",
        HardwareRam: "32 GB DDR5-6000",
        HardwareDisplay: "2560×1440 @ 240 Hz",
        AvgBefore: 312.5,
        AvgAfter: 334.2,
        P1Before: 205.0,
        P1After: 238.4,
        P99Before: 4.9,
        P99After: 4.2,
        StuttersBefore: 5,
        StuttersAfter: 1,
        AvgDiffPct: 6.9,
        AvgDiffLowerPct: 4.8,
        AvgDiffUpperPct: 9.1,
        P1DiffPct: 16.3,
        P99DiffPct: -14.3,
        SegmentsBefore: 6,
        SegmentsAfter: 6,
        SampleSeconds: 60,
        VerdictCode: verdictCode,
        RolledBack: rolledBack,
        ProgramVerified: ["双侧各采 60 秒帧时间", "单项独立实测（改动 1 项）", "ETW 图形事件零丢失"],
        PlayerConfirmed: ["固定场景：训练场固定路线", "帧生成状态：关闭"],
        UnverifiedBounds: ["95% 区间按 10 秒分段估计，独立性弱于多轮重测", "本图与附带 JSON 均在本机生成，供群友复核不作防伪证明"]);

    [Fact]
    public void Sanitized_json_strips_paths_guids_and_excludes_machine_or_backup_identifiers()
    {
        var guid = "12345678-9abc-def0-1234-56789abcdef0";
        var dirty = SampleData() with
        {
            GameDisplayName = $"MyGame {guid}",
            Scene = @"C:\Users\Alice\Desktop\route.txt //nas/share/backup.json",
            ItemSummary = $@"\\server\share\tweak.reg {{{guid}}}",
        };
        var json = ComparisonProofCard.BuildSanitizedJson(dirty);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var parsedGame = root.GetProperty("game").GetString()!;
        var parsedScene = root.GetProperty("scene").GetString()!;
        var parsedItem = root.GetProperty("itemSummary").GetString()!;

        Assert.DoesNotContain(@"C:\Users\Alice", parsedScene, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("//nas/share", parsedScene, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\\server\share", parsedItem, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(guid, parsedGame, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(guid, parsedItem, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("backupFile", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("machineGuid", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("machineKey", json, StringComparison.OrdinalIgnoreCase);
        Assert.True(root.TryGetProperty("transparency", out var trans));
        Assert.True(trans.TryGetProperty("programVerified", out _));
        Assert.True(trans.TryGetProperty("playerConfirmed", out _));
        Assert.True(trans.TryGetProperty("unverifiedBounds", out _));
    }

    [Fact]
    public void FromComparison_aligns_keep_verdict_and_withholds_unverified_claims_on_issues()
    {
        var before = new CaptureRun("b", DateTimeOffset.Now, 60, "comparison", 6000, 100, 60, 16, 4,
            null, null, "b.csv", "b.json", null, null)
        {
            TargetProcessId = 42, ForegroundInterrupted = false, EventsLost = 0, SampleElapsedMs = 60_000,
        };
        var after = new CaptureRun("a", DateTimeOffset.Now, 60, "comparison", 6000, 100.2, 75, 11, 0,
            null, null, "a.csv", "a.json", null, null)
        {
            TargetProcessId = 42, ForegroundInterrupted = false, EventsLost = 0, SampleElapsedMs = 60_000,
        };
        var stats = new StatisticsResult(VerdictCodes.VerdictNegligible, true, [], 5, 5, 0, 0, 0, 0, 0, 0,
            100, 100.2, 0.2, 0.2, -0.5, 0.9, 25, -31, 0.1, 10, 0.01, 0.01, 0.95);
        var keepStable = new ComparisonResult(true, null, null,
            new GainVerdictResult(GainDecision.Keep, "Str.GainVerdictSteadier", stats, 6, 6)
            {
                FrameEvidence = new(new(6000, 100, 60, 16, 4), new(6000, 100.2, 75, 11, 0), 4, 0, 100, 100.2, 100, 100.2, false)
            },
            before, after, "backup.json", ["sysmain"], false, null);

        var keepCard = ComparisonProofCard.FromComparison(keepStable, @"C:\Games\Valorant\VALORANT-Win64-Shipping.exe");
        Assert.Equal(VerdictCodes.VerdictConfirmed, keepCard.VerdictCode);
        Assert.Equal(5, keepCard.SegmentsBefore);
        Assert.Equal(5, keepCard.SegmentsAfter);
        Assert.Contains(Str.T("Str.ProofCheckSamePid"), keepCard.ProgramVerified);

        var swapIssue = keepStable with
        {
            ReasonCode = "swapchain-changed",
            RollbackError = "locked",
            Verdict = keepStable.Verdict! with { Decision = GainDecision.Insufficient, ReasonKey = "Str.ComparisonSwapChainChanged" },
        };
        var issueCard = ComparisonProofCard.FromComparison(swapIssue, @"C:\Games\Valorant\VALORANT-Win64-Shipping.exe");
        Assert.DoesNotContain(Str.T("Str.ProofCheckSamePid"), issueCard.ProgramVerified);
        Assert.Contains(issueCard.UnverifiedBounds, b => b.Contains(Str.T("Str.ComparisonSwapChainChanged")));
        Assert.Contains(issueCard.UnverifiedBounds, b => b.Contains("locked"));
    }

    [Fact]
    public void FromBenchmarkPair_resolves_resolution_label_and_marks_same_config_retest_honestly()
    {
        var runBefore = new CaptureRun("b", DateTimeOffset.Now.AddMinutes(-2), 60, "bench", 6000, 200, 140, 8, 2,
            null, null, "b.csv", "b.json", null, null)
        {
            TargetProcessId = 10, ForegroundInterrupted = false, EventsLost = 0, SampleElapsedMs = 59_000,
        };
        var runAfter = new CaptureRun("a", DateTimeOffset.Now, 60, "bench", 6000, 220, 155, 7, 1,
            null, null, "a.csv", "a.json", null, null)
        {
            TargetProcessId = 10, ForegroundInterrupted = false, EventsLost = 0, SampleElapsedMs = 62_000,
        };
        var prev = new TuningAdviceResult(runBefore, null, []);
        var curr = new TuningAdviceResult(runAfter, null, []);

        var resCard = ComparisonProofCard.FromBenchmarkPair(prev, curr, new BenchmarkDelta(20, 15, -1, -1, "resolution"), @"C:\Games\cs2.exe");
        Assert.Equal(Str.T("Str.TuneResolutionLabel"), resCard.ItemSummary);
        Assert.True(resCard.IsSingleItem);
        Assert.Equal(VerdictCodes.VerdictConfirmed, resCard.VerdictCode);
        Assert.Equal(59, resCard.SampleSeconds);
        Assert.Equal(62, resCard.SampleSecondsAfter);
        using (var doc = JsonDocument.Parse(ComparisonProofCard.BuildSanitizedJson(resCard)))
        {
            var metrics = doc.RootElement.GetProperty("metrics");
            Assert.Equal(59, metrics.GetProperty("sampleSeconds").GetInt32());
            Assert.Equal(62, metrics.GetProperty("sampleSecondsAfter").GetInt32());
        }

        var retestCard = ComparisonProofCard.FromBenchmarkPair(prev, curr, new BenchmarkDelta(20, 15, -1, -1, null), @"C:\Games\cs2.exe");
        Assert.False(retestCard.IsSingleItem);
        Assert.Equal("same-config-retest", retestCard.VerdictCode);
        Assert.Contains(Str.T("Str.ProofBoundSameConfigRetest"), retestCard.UnverifiedBounds);
    }

    [Fact]
    public void Render_png_and_export_produce_valid_images_in_both_themes()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dir = Directory.CreateTempSubdirectory("ft-proof-card-").FullName;
                try
                {
                    var darkPng = Path.Combine(dir, "proof-dark.png");
                    var lightPng = Path.Combine(dir, "proof-light.png");
                    ComparisonProofCard.Export(SampleData(VerdictCodes.VerdictConfirmed, false), darkPng, includeJson: true, darkTheme: true);
                    ComparisonProofCard.Export(SampleData(VerdictCodes.VerdictHarmful, true), lightPng, includeJson: false, darkTheme: false);

                    var darkBytes = File.ReadAllBytes(darkPng);
                    var lightBytes = File.ReadAllBytes(lightPng);
                    Assert.True(darkBytes.Length > 10_000, $"Dark PNG too small: {darkBytes.Length}");
                    Assert.True(lightBytes.Length > 10_000, $"Light PNG too small: {lightBytes.Length}");
                    // PNG magic signature
                    Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, darkBytes[..8]);
                    Assert.NotEqual(darkBytes, lightBytes);

                    var sidecar = Path.ChangeExtension(darkPng, ".proof.json");
                    Assert.True(File.Exists(sidecar));
                    Assert.False(File.Exists(Path.ChangeExtension(lightPng, ".proof.json")));

                    if (Environment.GetEnvironmentVariable("FPSTUNE_SAVE_PROOF_PREVIEW_DIR") is { Length: > 0 } previewDir)
                    {
                        Directory.CreateDirectory(previewDir);
                        File.Copy(darkPng, Path.Combine(previewDir, "proof-dark.png"), overwrite: true);
                        File.Copy(lightPng, Path.Combine(previewDir, "proof-light.png"), overwrite: true);
                    }
                }
                finally
                {
                    try { Directory.Delete(dir, true); } catch { }
                }
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }
}
