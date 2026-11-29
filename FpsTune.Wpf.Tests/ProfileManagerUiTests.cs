using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FpsTune.Wpf.Services;
using FpsTune.Wpf.Views;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>
/// 「我的方案」窗新增的系统设置段：保存卡上要有开关（默认勾上），
/// 列表行要说清这条方案存了哪几段，深浅两套主题都要真的画出来。
/// </summary>
[Collection("DLSS feedback UI")]
[Trait("Speed", "Slow")]
public sealed class ProfileManagerUiTests
{
    private static bool Child => Environment.GetEnvironmentVariable("FPSTUNE_DLSS_UI_TEST_CHILD") == "1";
    private static string Output => Path.Combine(DlssFeedbackTests.RepoRoot(), "work", "verify-profile-system", "ui");

    [Fact]
    public void Save_card_offers_system_settings_and_rows_name_their_sections()
    {
        if (!Child) { DlssFeedbackTests.RunIsolated(testType: typeof(ProfileManagerUiTests)); return; }
        ReadabilityAndFramesUiTests.RunUi((app, _) =>
        {
            var root = Path.Combine(Path.GetTempPath(), "fpstune-profile-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var previousRoot = UserDataPaths.RootOverride;
            try
            {
                UserDataPaths.RootOverride = root;
                // 预置一条带系统段的方案：整机方案 = 1 个优化项 + 声音 + 电源 + 显卡。
                var seed = new OptProfile("整机方案", ["game-mode"],
                    new ProfileExtras(
                        new ProfileAudio([0, 0, 0, 0, 0, 0, 0, 0, 0, 0], -3, true, null),
                        "381b4222-f694-41f0-9685-ff5bb260df2e",
                        null,
                        new ProfileNvidiaState("game.exe", "Off", "PreferMaximumPerformance", 240, null),
                        null,
                        null,
                        new ProfileIcc("FpsTune-Vivid-v4.icc"),
                        new ProfileVibrance(65)));
                File.WriteAllText(Path.Combine(root, "profiles.json"),
                    JsonSerializer.Serialize(new[] { seed }), Encoding.UTF8);

                var window = new ProfileManagerWindow(() => ["game-mode"])
                {
                    Left = -4000,
                    Top = -4000,
                    ShowInTaskbar = false
                };
                window.Show();
                try
                {
                    DlssFeedbackTests.PumpUntil(() =>
                        ((ItemsControl)window.FindName("ProfileList")).Items.Count > 0);
                    window.UpdateLayout();

                    var include = (CheckBox)window.FindName("IncludeSystemCheck");
                    // 默认就要勾上：用户说的是「直接全部保存」，不该先让他多点一次。
                    Assert.True(include.IsChecked == true);
                    Assert.DoesNotContain("!Str.", include.Content?.ToString() ?? "");

                    var rows = ((ItemsControl)window.FindName("ProfileList")).ItemsSource
                        .Cast<ProfileRow>().ToList();
                    var row = Assert.Single(rows);
                    Assert.Contains("1", row.CountText);
                    // 行内要点出各段名字，不能只报优化项条数（这里存了声音、电源、显卡、ICC、数字振动五段）。
                    Assert.Contains("·", row.CountText);
                    Assert.Equal(5, row.CountText.Split("·")[1].Split("、").Length);

                    foreach (var theme in new[] { "light", "dark" })
                    {
                        ThemeManager.SetMode(theme);
                        window.UpdateLayout();
                        Render(window, "profile-system-" + theme);
                    }
                }
                finally
                {
                    window.Close();
                }
            }
            finally
            {
                UserDataPaths.RootOverride = previousRoot;
                try { Directory.Delete(root, true); } catch (IOException) { }
            }
        });
    }

    private static void Render(Window window, string name)
    {
        var element = (FrameworkElement)window.Content;
        element.UpdateLayout();
        for (var i = 0; i < 2; i++)
            element.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.SystemIdle);
        var dpi = VisualTreeHelper.GetDpi(element);
        var width = (int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY);
        var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        Directory.CreateDirectory(Output);
        File.WriteAllBytes(Path.Combine(Output, name + ".png"), buffer.ToArray());
    }
}
