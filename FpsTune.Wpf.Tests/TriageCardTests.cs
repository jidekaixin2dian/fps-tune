using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class TriageCardTests : IDisposable
{
    public TriageCardTests() => Str.HeadlessChinese = true;
    public void Dispose() => Str.HeadlessChinese = false;
    [Fact]
    public void Triage_card_excludes_paths_usernames_and_machine_identifiers_and_stays_compact()
    {
        var userName = Environment.UserName;
        var input = new TriageCardInput(
            AppVersion: "0.10.0",
            Os: "Windows 11 24H2",
            Cpu: "Intel Core Ultra 9 275HX",
            Gpu: "NVIDIA GeForce RTX 5070 Ti Laptop",
            DriverVersion: "32.0.15.8108",
            RamSummary: "16 GB DDR5-5600（单条）",
            DisplaySummary: "2560×1600 @ 60 Hz（同分辨率最高支持 240 Hz）",
            IsLaptop: true,
            IsAdmin: false,
            GameDisplayName: "三角洲行动",
            OptimizedCount: 12,
            TotalCount: 53,
            Checks:
            [
                new TriageCheckLine("主屏刷新率", "attention", $@"当前 60 Hz 低于同分辨率支持上限，位于 C:\Users\{userName}\AppData\Local\FpsTune"),
                new TriageCheckLine("虚拟化安全", "ok", "已关闭"),
            ],
            LatestSample: new TriageSampleLine(
                "三角洲行动", 182.4, 118.2, 8.9, 2,
                [@"后台占用偏高 \\server\share\secret.exe"],
                null));

        var card = TriageCardBuilder.Build(input);

        Assert.Contains("0.10.0", card);
        Assert.Contains("三角洲行动", card);
        Assert.Contains("240 Hz", card);
        Assert.Contains("182.4 FPS", card);
        Assert.DoesNotContain($@"C:\Users\{userName}", card, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\\server\share", card, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MachineGuid", card, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(card.Split('\n').Length, 10, 36);
    }

    [Fact]
    public void Clean_replaces_drive_unc_forward_unc_and_guids()
    {
        var guid = "12345678-9abc-def0-1234-56789abcdef0";
        Assert.DoesNotContain(@"D:\Games\Secret", TriageCardBuilder.Clean(@"位于 D:\Games\Secret\DeltaForce.exe 异常"));
        Assert.DoesNotContain(@"\\nas\box", TriageCardBuilder.Clean(@"挂载 \\nas\box\share 失败"));
        var spaced = TriageCardBuilder.Clean("路径 //nas/Game Backups/private/backup.json 泄漏");
        Assert.DoesNotContain("//nas/Game", spaced);
        Assert.DoesNotContain("Backups/private", spaced);
        Assert.DoesNotContain("backup.json", spaced);
        Assert.DoesNotContain(guid, TriageCardBuilder.Clean($"MachineGuid={{{guid}}}"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Triage_card_reports_true_attention_count_when_truncated_and_handles_display_only_samples()
    {
        var checks = Enumerable.Range(1, 10)
            .Select(i => new TriageCheckLine($"项{i}", "attention", $"告警{i}"))
            .ToArray();
        var input = new TriageCardInput(
            "0.11.0", "Windows 11", "CPU", "GPU", "566.36", "32 GB", "2560x1440 @ 240 Hz",
            false, false, "CS2", 0, 10, checks,
            new TriageSampleLine("CS2", 0, 0, 0, 0, [], null, DisplayOnlyFps: 180.5));

        var card = TriageCardBuilder.Build(input);

        Assert.Contains(Str.T("Str.TriageChecksTitle", 10, 0), card);
        Assert.Contains(Str.T("Str.TriageChecksMore", 2), card);
        Assert.Contains("180.5 FPS", card);
        Assert.DoesNotContain("平均 0.0 FPS", card);
    }
}
