using FpsTune.Wpf.Services;
using Microsoft.Win32;
using FpsTune.Wpf.Core;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class ProductNotificationTests
{
    [Fact]
    public void Community_opt_out_survives_recreated_settings_and_a_new_preference_store()
    {
        var key = @"Software\FpsTune\TestPreferences\" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), "fpstune-community-" + Guid.NewGuid().ToString("N"));
        var oldRoot = UserDataPaths.RootOverride;
        var oldRead = RegistryHelper.SnapshotOverride;
        var oldWrite = RegistryHelper.SetOverride;
        var store = new Dictionary<(RegistryHive, string, string), RegistryHelper.Snapshot>();
        RegistryHelper.SnapshotOverride = (hive, path, name) => store.GetValueOrDefault((hive, path, name))
            ?? new(false, null, RegistryValueKind.None);
        RegistryHelper.SetOverride = (hive, path, name, value, kind) => store[(hive, path, name)] = new(true, value, kind);
        try
        {
            Directory.CreateDirectory(root); UserDataPaths.RootOverride = root;
            var original = new CommunityPreferences(key);
            Assert.False(original.IsSuppressed);
            File.WriteAllText(Path.Combine(root, "settings.json"), "{}");
            original.Suppress();
            File.Delete(Path.Combine(root, "settings.json"));
            Directory.Delete(root); Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "settings.json"), "{}");
            var afterReinstall = new CommunityPreferences(key);
            Assert.True(afterReinstall.IsSuppressed);
            Assert.True(new CommunityPreferences(key).IsSuppressed);
            var entry = Assert.Single(store);
            Assert.Equal((RegistryHive.CurrentUser, key, "CommunityReminderDismissed"), entry.Key);
            Assert.Equal(RegistryValueKind.DWord, entry.Value.Kind);
            Assert.Equal(1, entry.Value.Value);
        }
        finally
        {
            UserDataPaths.RootOverride = oldRoot;
            RegistryHelper.SnapshotOverride = oldRead;
            RegistryHelper.SetOverride = oldWrite;
            File.Delete(Path.Combine(root, "settings.json"));
            if (Directory.Exists(root)) Directory.Delete(root);
        }
    }

    [Theory]
    [InlineData("https://example.com/jidekaixin2dian/fps-tune/releases/tag/v0.3.0-beta")]
    [InlineData("http://github.com/jidekaixin2dian/fps-tune/releases/tag/v0.3.0-beta")]
    [InlineData("https://github.com/jidekaixin2dian/fps-tune/releases/download/v0.3.0-beta/setup.exe")]
    [InlineData("https://github.com/jidekaixin2dian/fps-tune/releases/tag/v0.3.0-beta?redirect=other")]
    [InlineData("https://github.com/jidekaixin2dian/fps-tune/releases/tag/v0.3.0-beta#other")]
    [InlineData("https://github.com/jidekaixin2dian/fps-tune/releases/tag/v0.2.8-beta")]
    [InlineData("https://github.com/jidekaixin2dian/fps-tune/releases/tag/v0.3.0")]
    [InlineData("https://github.com/jidekaixin2dian/fps-tune/releases/tag/v0.3.0-beta%2Fother")]
    public void Download_action_rejects_unrelated_or_non_page_links(string url)
        => Assert.ThrowsAny<ArgumentException>(() => ProductLinks.ReleasePage(Info(url)));

    [Fact]
    public void Download_action_keeps_the_exact_official_release_page_and_readable_notes()
    {
        var info = Info();
        Assert.Equal(info.Url, ProductLinks.ReleasePage(info));
        var notes = ReleaseNotesText.Format("## Main changes\n- **Saved preferences**\n- [Display controls](https://example.com)\n<script>plain text</script>");
        Assert.Contains("Main changes", notes); Assert.Contains("Saved preferences", notes);
        Assert.Contains("Display controls", notes); Assert.DoesNotContain("https://", notes);
        Assert.DoesNotContain("<script>", notes); Assert.DoesNotContain("**", notes);
        // 更新浮窗的「本版要点」：取前三条列表项、去掉 Markdown 与链接语法，超长截断。
        var highlight = ReleaseNotesText.Highlight("# 0.4.0\n- **最大的一次更新**，建议所有用户更新\n- 新增游戏配置与对比\n- 修复分界手柄拖不动\n- 第四条不该出现");
        Assert.Equal(3, highlight.Split('\n').Length);
        Assert.Contains("最大的一次更新", highlight);
        Assert.DoesNotContain("**", highlight);
        Assert.DoesNotContain("第四条", highlight);
        Assert.Equal("", ReleaseNotesText.Highlight("没有列表项的一段说明"));
        Assert.Equal("", ReleaseNotesText.Highlight(null));
        Assert.True(ReleaseNotesText.Format(new string('x', 20000)).Length <= 12000);
        Assert.False(string.IsNullOrWhiteSpace(ReleaseNotesText.Format(null)));
    }

    internal static UpdateInfo Info(string url = "https://github.com/jidekaixin2dian/fps-tune/releases/tag/v0.3.0-beta")
        => new("0.3.0", url, "## 本次更新\n- QQ 反馈与更新提醒分别展示\n- 不再提醒在普通重装后保留\n- 快捷搜索与优化方案确认", ReleaseTag: "v0.3.0-beta");
}
