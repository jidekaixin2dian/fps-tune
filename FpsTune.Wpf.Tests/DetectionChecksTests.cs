using System.Text;
using FpsTune.Wpf.Core;
using FpsTune.Wpf.Services;
using System.Text.RegularExpressions;
using Xunit;

namespace FpsTune.Wpf.Tests;

public class DetectionChecksTests
{
    private static readonly string[] ExpectedNames =
    [
        "VC++ v14 运行库",
        "内存频率",
        "PCIe 链路",
        "颜色配置",
        "DirectStorage",
        "音频独占模式"
    ];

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

    [Fact]
    public void CSharp_checks_keep_the_expected_name_set()
    {
        var source = File.ReadAllText(
            Path.Combine(RepoRoot(), "FpsTune.Wpf", "Core", "DetectionService.cs"), Encoding.UTF8);
        var buildChecks = source[(source.IndexOf("BuildChecks", StringComparison.Ordinal))..];
        var actual = Regex.Matches(buildChecks, @"new Check\(""([^""]+)""")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(ExpectedNames, actual);
        Assert.Contains("checks = BuildChecks(gamePath)", source);
        Assert.Contains("BottleneckDiagnostics.BuildChecks(gamePath)", buildChecks);
        Assert.Equal("显示器刷新率", OptimizationCatalog.TryChinese("Str.DiagRefreshName"));
    }

    [Fact]
    public void Memory_clock_mismatch_is_per_module_and_does_not_diagnose_a_disabled_profile()
    {
        var check = HardwareInfoService.EvaluateMemoryClocks([(6000, 4800), (4800, 6000)]);
        Assert.Equal("attention", check.Status);
        Assert.Equal(Str.T("Str.DiagMemoryMismatch", 4800, 6000), check.Message);
        var text = OptimizationCatalog.TryChinese("Str.DiagMemoryMismatch")!;
        Assert.Contains("XMP / EXPO", text);
        Assert.Contains("上报偏差", text);
        Assert.DoesNotContain("未开启", text);
    }

    [Fact]
    public void Memory_clock_match_requires_complete_readings()
    {
        Assert.Equal("ok", HardwareInfoService.EvaluateMemoryClocks([(5600, 5600), (5600, 5600)]).Status);
        Assert.Equal("attention", HardwareInfoService.EvaluateMemoryClocks([]).Status);
        Assert.Equal("attention", HardwareInfoService.EvaluateMemoryClocks([(0, 4800)]).Status);
        Assert.Equal("attention", HardwareInfoService.EvaluateMemoryClocks([(4800, 4800), (4800, 0)]).Status);
    }

    [Fact]
    public void Detection_snapshot_keeps_the_cli_check_field_names()
    {
        var scan = new DetectionService.ScanResult(new("cpu", "gpu", 8, "os", false, false),
            null, [], [new("check", "ok", "message")]);

        var check = DetectionService.CreateSnapshot(scan)["checks"]![0]!.AsObject();
        Assert.Equal(new[] { "name", "status", "message" }, check.Select(property => property.Key));
        Assert.Equal("check", check["name"]!.GetValue<string>());
    }

    [Fact]
    public void DetectView_renders_checks_from_a_dynamic_items_control()
    {
        var xaml = File.ReadAllText(
            Path.Combine(RepoRoot(), "FpsTune.Wpf", "Views", "DetectView.xaml"), Encoding.UTF8);
        var code = File.ReadAllText(
            Path.Combine(RepoRoot(), "FpsTune.Wpf", "Views", "DetectView.xaml.cs"), Encoding.UTF8);

        Assert.Contains("x:Name=\"CheckList\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Check1Text", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Check2Text", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Check3Text", xaml, StringComparison.Ordinal);
        Assert.Contains("BuildCheckItems(checks)", code, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectComboBox_popup_is_bounded_to_control_width()
    {
        var appXaml = File.ReadAllText(
            Path.Combine(RepoRoot(), "FpsTune.Wpf", "App.xaml"), Encoding.UTF8);
        var sessionXaml = File.ReadAllText(
            Path.Combine(RepoRoot(), "FpsTune.Wpf", "Views", "SessionView.xaml"), Encoding.UTF8);

        Assert.Contains("x:Key=\"SelectComboBoxStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("MaxWidth=\"{TemplateBinding ActualWidth}\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", sessionXaml, StringComparison.Ordinal);
    }

    /// <summary>
    /// 服务体检项：预读与索引（SysMain/WSearch）和数据使用量（DusmSvc）各一行，
    /// 每行都要给出「运行状态 + 启动类型」两列事实。
    /// </summary>
    [Fact]
    public void Service_checks_cover_prefetch_indexing_and_data_usage()
    {
        var source = File.ReadAllText(
            Path.Combine(RepoRoot(), "FpsTune.Wpf", "Core", "DetectionService.cs"), Encoding.UTF8);
        var buildChecks = source[source.IndexOf("BuildChecks", StringComparison.Ordinal)..];

        Assert.Contains("ServiceCheck(Str.T(\"Str.ServiceCheckPrefetch\"), \"SysMain\", \"WSearch\")", buildChecks, StringComparison.Ordinal);
        Assert.Contains("ServiceCheck(Str.T(\"Str.ServiceCheckDataUsage\"), \"DusmSvc\")", buildChecks, StringComparison.Ordinal);
        Assert.Contains("Str.T(\"Str.ServiceRunningState\")", source, StringComparison.Ordinal);
        Assert.Contains("Str.T(\"Str.ServiceStartType\")", source, StringComparison.Ordinal);
        Assert.Contains("NativeServiceStatus.ReadStartType", source, StringComparison.Ordinal);
    }
}
