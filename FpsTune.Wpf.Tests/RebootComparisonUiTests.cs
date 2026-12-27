using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("DLSS feedback UI")]
[Trait("Speed", "Slow")]
public sealed class RebootComparisonUiTests
{
    [Fact]
    public void Restart_pending_card_result_and_proof_render_in_both_themes()
    {
        if (Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") != "1")
        {
            DlssFeedbackTests.RunIsolated(testType: typeof(RebootComparisonUiTests));
            return;
        }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            var output = Path.Combine(DlssFeedbackTests.RepoRoot(), "work", "astra-p2-v2", "screens");
            Directory.CreateDirectory(output);
            var setup = new ComparisonSetup("训练场固定路线", "1080p · 中画质", ComparisonFrameGeneration.Off);
            var before = new CaptureRun("capture-example", DateTimeOffset.Now.AddMinutes(-6), 60, "comparison",
                6000, 100, 80, 12.5, 1, null, null, "", "", null, null)
            {
                TargetProcessId = 333, SampleElapsedMs = 60_000, ForegroundInterrupted = false, Conditions = new(setup, null)
            };
            var after = before with { Id = "capture-second", StartedAt = before.StartedAt.AddMinutes(6),
                Frames = 6600, AvgFps = 110, P1Low = 90, P99Ms = 11.1 };
            var boot = Guid.NewGuid();
            var job = new RebootComparison(1, RebootStep.AwaitingRestart, "hags", boot,
                "v2-backup-20261222-103000-000-00000001.json", Guid.NewGuid().ToString("N"), null,
                new("example", 1, 1, "example", "example", "display", new("1", "2", "3")), before, "fixture")
                { GameName = "FixtureGame", BackupDigest = new string('A', 64), TargetDigest = new string('B', 64) };
            job = job.SealEvidence();
            var verdict = new GainVerdictResult(GainDecision.Keep, "Str.GainVerdictKeep",
                new(VerdictCodes.VerdictConfirmed, true, [], 6, 6, 0, 0, 0, 0, 0, 0,
                    100, 110, 10, 10, 9.8, 10.2, 12.5, -11.2, 0, 10, 0.02, 0.02, 0.95), 6, 6)
            {
                FrameEvidence = new(new(6000, 100, 80, 12.5, 1), new(6600, 110, 90, 11.1, 1),
                    1, 1, null, null, null, null, false)
            };
            var result = new ComparisonResult(true, null, null, verdict, before, after, job.BackupName, ["hags"], false, null)
                { AcrossReboot = true };
            var proof = ComparisonProofCard.FromComparison(result, "FixtureGame.exe", setup, null,
                new("2.0.0", "CPU", "GPU", "1.0", "32 GB", "1920 × 1080 · 144 Hz", "FixtureGame"));
            Assert.Contains(Str.T("Str.RebootComparisonTitle"), proof.ProgramVerified);
            Assert.DoesNotContain(Str.T("Str.ProofCheckSamePid"), proof.ProgramVerified);
            Assert.Contains(Str.T("Str.RebootBoundary"), proof.UnverifiedBounds);
            Assert.DoesNotContain(job.BackupName, ComparisonProofCard.BuildSanitizedJson(proof));

            RebootComparison.BootOverride = () => boot;
            job.Publish();
            var window = new MainWindow { Width = 1180, Height = 720 };
            app.MainWindow = window;
            DlssFeedbackTests.PrepareBackgroundWindow(window);
            window.Show();
            try
            {
                window.NavigateTo("opt");
                window.UpdateLayout();
                var page = (OptimizeView)((ContentControl)window.FindName("PageHost")).Content;
                var card = (ComparisonCard)page.FindName("ComparisonPanel");
                var root = (FrameworkElement)window.FindName("ChromeRoot");
                var resume = (Button)card.FindName("ResumePendingButton");
                var rollback = (Button)card.FindName("RestorePendingButton");
                var scroll = (ScrollViewer)page.FindName("ComparisonScroll");
                DlssFeedbackTests.PumpUntil(() => rollback.IsVisible);
                Assert.False(resume.IsVisible);
                foreach (var mode in new[] { "dark", "light" })
                {
                    SettingsService.Current.ThemeMode = mode;
                    ThemeManager.SetMode(mode);
                    var expected = (Color)ColorConverter.ConvertFromString(mode == "dark" ? "#0E131D" : "#F7F9FC")!;
                    DlssFeedbackTests.PumpUntil(() => ((SolidColorBrush)app.FindResource("AppBackdropBrush")).Color == expected);
                    foreach (var (width, height) in new[] { (1180, 720), (1360, 860) })
                    {
                        window.Width = width;
                        window.Height = height;
                        window.UpdateLayout();
                        card.ShowPending(job, boot);
                        Capture("waiting");
                        Assert.True(rollback.IsVisible && rollback.IsEnabled && !resume.IsVisible);
                        card.ShowPending(job, Guid.NewGuid());
                        Capture("resume");
                        Assert.True(rollback.IsVisible && resume.IsVisible && resume.IsEnabled);
                        Assert.True(rollback.TranslatePoint(new Point(0, rollback.ActualHeight), scroll).Y <= scroll.ActualHeight);
                        card.ShowStage(ComparisonStage.After);
                        card.PresentSetup(ComparisonStage.After, setup);
                        Capture("setup");
                        var confirm = (Button)card.FindName("ConfirmSetupButton");
                        Assert.True(confirm.IsVisible && confirm.IsEnabled);
                        Assert.True(confirm.TranslatePoint(new Point(0, confirm.ActualHeight), scroll).Y <= scroll.ActualHeight + 1);
                        card.ShowVerdict(result);
                        Capture("result");
                        Assert.Equal(Str.T("Str.RebootImproved"), ((TextBlock)card.FindName("VerdictText")).Text);
                        Assert.True(((Button)card.FindName("RollbackButton")).IsVisible);
                        var export = (Button)card.FindName("ExportProofButton");
                        Assert.True(export.IsVisible && export.IsEnabled);
                        Assert.True(export.TranslatePoint(new Point(0, 0), scroll).Y >= 0);
                        Assert.True(export.TranslatePoint(new Point(0, export.ActualHeight), scroll).Y <= scroll.ActualHeight + 1);
                        scroll.ScrollToTop();
                        window.UpdateLayout();

                        void Capture(string stage)
                        {
                            window.UpdateLayout();
                            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                            var visual = new DrawingVisual();
                            using (var dc = visual.RenderOpen())
                                dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, width, height));
                            bitmap.Render(visual);
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(bitmap));
                            using var file = File.Create(Path.Combine(output, $"reboot-{stage}-{width}x{height}-{mode}.png"));
                            encoder.Save(file);
                        }
                    }
                    File.WriteAllBytes(Path.Combine(output, $"reboot-proof-{mode}.png"),
                        ComparisonProofCard.RenderPng(proof, mode == "dark"));
                }
                card.ShowPending(job with { Step = RebootStep.RecoverOnly }, Guid.NewGuid());
                window.UpdateLayout();
                Assert.False(resume.IsVisible);
                Assert.True(rollback.IsVisible);
            }
            finally
            {
                RebootComparison.BootOverride = null;
                window.Close();
            }
        });
    }
}
