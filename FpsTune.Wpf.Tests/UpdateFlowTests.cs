using System.Text.Json;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

public class UpdateFlowTests
{
    [Theory]
    [InlineData("0.2.4", "0.2.4-beta", true)]
    [InlineData("0.2.4-beta.10", "0.2.4-beta.2", true)]
    [InlineData("0.2.4-beta.2", "0.2.4-beta.10", false)]
    [InlineData("0.2.4-beta", "0.2.4", false)]
    [InlineData("v0.2.4-beta+aaa", "0.2.4-beta+bbb", false)]
    public void Compares_release_progression_without_false_promotions(string latest, string current, bool expected)
        => Assert.Equal(expected, UpdateService.IsNewer(latest, current));

    [Fact]
    public void Picks_highest_complete_release_not_first_created_release()
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new[]
        {
            Release("0.2.3"), Release("0.2.5", draft: true), Release("0.2.4-beta.2"),
            Release("0.2.6", complete: false), Release("0.2.4-beta.10")
        }));
        Assert.Equal("v0.2.4-beta.10", UpdateService.SelectRelease(doc.RootElement)?.ReleaseTag);
    }

    [Fact]
    public void Explicit_prerelease_flag_excludes_even_a_complete_newer_release()
    {
        var beta = JsonSerializer.SerializeToNode(Release("2.0.0-beta.1", directoryInstall: true))!;
        beta["prerelease"] = true;
        var stable = JsonSerializer.SerializeToNode(Release("0.9.4", directoryInstall: true))!;
        stable["prerelease"] = false;
        Assert.Equal("v0.9.4", UpdateService.SelectRelease(JsonSerializer.SerializeToElement(new[] { beta, stable }))?.ReleaseTag);
        beta["prerelease"] = false;
        Assert.Equal("v2.0.0-beta.1", UpdateService.SelectRelease(JsonSerializer.SerializeToElement(new[] { beta }))?.ReleaseTag);
    }

    [Theory]
    [InlineData("2.0.0")]
    [InlineData("3.1.2")]
    public void Future_releases_must_include_lite(string version)
    {
        Assert.Null(UpdateService.SelectRelease(JsonSerializer.SerializeToElement(new[] { Release(version) })));
        Assert.Throws<InvalidDataException>(() => UpdateRecovery.ValidateInfo(UpdateRecoveryTests.Info(version)));
    }

    [Fact]
    public void Frozen_net8_line_is_not_an_update_for_the_current_product()
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new[] { Release("1.6.2"), Release("0.2.4-beta") }));
        Assert.Equal("v0.2.4-beta", UpdateService.SelectRelease(doc.RootElement)?.ReleaseTag);
    }

    [Theory]
    [InlineData("0.8.0", "0.9.0", false)]
    [InlineData("0.8.0", "0.9.0", true)]
    [InlineData("0.9.0", "1.0.0", false)]
    [InlineData("0.9.0", "1.0.0", true)]
    [InlineData("0.8.0", "2.0.0", false)]
    [InlineData("0.8.0", "2.0.0", true)]
    [InlineData("0.9.4", "2.0.0", false)]
    [InlineData("0.9.4", "2.0.0", true)]
    [InlineData("1.6.2", "2.0.0", false)]
    [InlineData("1.6.2", "2.0.0", true)]
    public void Maintained_directory_release_selects_the_full_setup_with_both_flavors_in_any_order(string current, string next, bool reverse)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new[]
        {
            Release("1.6.2"), Release(next, directoryInstall: true, reverse: reverse), Release(current, directoryInstall: current == "0.9.0")
        }));
        var info = Assert.IsType<UpdateInfo>(UpdateService.SelectRelease(doc.RootElement));
        Assert.Equal("v" + next, info.ReleaseTag);
        Assert.True(UpdateService.IsNewer(info.ReleaseTag!, current));
        Assert.EndsWith($"/FpsTune-Setup-{next}.exe", info.InstallerUrl);
        Assert.EndsWith($"/FpsTune-Setup-Lite-{next}.exe", info.LiteInstallerUrl);
        Assert.EndsWith($"/SHA256SUMS-v{next}.txt", info.ChecksumUrl);
        UpdateRecovery.ValidateInfo(info);
    }

    [Fact]
    public void Lite_only_or_mislabeled_asset_does_not_replace_the_full_setup()
    {
        var release = Release("1.0.0", directoryInstall: true, fullSetup: false);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new[] { release, Release("0.8.0") }));
        Assert.Equal("v0.8.0", UpdateService.SelectRelease(doc.RootElement)?.ReleaseTag);
    }

    [Fact]
    public void Checksum_lookup_uses_the_exact_offline_filename_in_a_dual_setup_manifest()
    {
        var liteHash = new string('a', 64);
        var fullHash = new string('b', 64);
        var manifest = $"{liteHash}  FpsTune-Setup-Lite-1.0.0.exe\n{fullHash}  FpsTune-Setup-1.0.0.exe";
        Assert.Equal(fullHash, UpdateRecovery.ReadPackageHash(manifest, "1.0.0", directoryInstaller: true));
        Assert.Throws<InvalidDataException>(() => UpdateRecovery.ReadPackageHash(manifest.Split('\n')[1], "1.0.0", directoryInstaller: true));
    }

    [Theory]
    [InlineData("0.2.4-")]
    [InlineData("0.2.4-beta..1")]
    [InlineData("0.2.4-beta.01")]
    [InlineData("0.2.4-beta/1")]
    [InlineData("0.2.4+hash+hash")]
    public void Rejects_malformed_semantic_versions(string value)
        => Assert.False(UpdateService.TryNormalizeVersion(value, out _));

    [Fact]
    public void Numeric_prerelease_comparison_does_not_overflow()
        => Assert.True(UpdateService.IsNewer("0.2.4-beta.1000000000000000000000", "0.2.4-beta.999999999999999999999"));

    [Theory]
    [InlineData("http://github.com/jidekaixin2dian/fps-tune/releases/download/v1/a", false)]
    [InlineData("https://github.com.evil.test/jidekaixin2dian/fps-tune/releases/a", false)]
    [InlineData("https://github.com/other/project/releases/a", false)]
    [InlineData("https://github.com/jidekaixin2dian/fps-tune/releases/download/v1/a", true)]
    public void Restricts_update_source(string url, bool expected)
        => Assert.Equal(expected, UpdateService.IsOfficialUrl(url));

    [Fact]
    public void Old_settings_default_to_startup_checks_without_losing_values()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("{\"LowSpecMode\":true}")!;
        Assert.True(settings.CheckUpdatesOnStartup);
        Assert.True(settings.LowSpecMode);
    }

    private static object Release(string version, bool draft = false, bool complete = true,
        bool directoryInstall = false, bool reverse = false, bool fullSetup = true)
    {
        var number = version.Split('-')[0];
        var tag = "v" + version;
        var installer = UpdateService.InstallerAssetName(number);
        var lite = UpdateService.LiteInstallerAssetName(number);
        var names = new List<(string Name, string File)>();
        if (complete)
        {
            if (directoryInstall) names.Add((lite, lite));
            names.Add((installer, fullSetup ? installer : lite));
            names.Add((UpdateService.ChecksumAssetName(number), UpdateService.ChecksumAssetName(number)));
            if (directoryInstall) names.Add(($"FpsTune-Portable-{number}.zip", $"FpsTune-Portable-{number}.zip"));
        }
        if (reverse) names.Reverse();
        return new
        {
            tag_name = tag, draft, html_url = UpdateService.ReleaseUrlPrefix + "tag/" + tag,
            assets = names.Select(asset => new { name = asset.Name, browser_download_url = UpdateService.ReleaseAssetUrl(tag, asset.File) })
        };
    }
}
