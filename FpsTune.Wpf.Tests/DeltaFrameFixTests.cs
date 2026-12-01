using System.Diagnostics;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class DeltaFrameFixTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fpstune-delta-").FullName;
    private string DxCache => Path.Combine(_root, "DxCache");

    public DeltaFrameFixTests()
    {
        Directory.CreateDirectory(DxCache);
        File.WriteAllText(Path.Combine(DxCache, "shared"), "keep");
        DeltaFrameFixService.DxCacheDirOverride = DxCache;
        DeltaFrameFixService.GameRunningOverride = () => false;
    }

    public void Dispose()
    {
        DeltaFrameFixService.DxCacheDirOverride = null;
        DeltaFrameFixService.GameRunningOverride = null;
    }

    [Fact]
    public void Invalid_target_does_not_use_another_installation_or_change_the_shared_cache()
    {
        var target = Path.Combine(_root, "OtherGame.exe");
        File.WriteAllText(target, "other");
        var knownGame = MakeStandardGame("KnownGame");
        var ambiguous = Path.Combine(_root, DeltaFrameFixService.GameExecutable);
        File.WriteAllText(ambiguous, "not an install");
        var backup = DxCache + ".bak-20240101-120000";
        Directory.CreateDirectory(backup);
        var oldGame = AppState.GamePath;
        AppState.GamePath = knownGame;
        try
        {
            foreach (var path in new[] { target, ambiguous, null })
            {
                Assert.False(DeltaFrameFixService.Scan(path).GameFound);
                Assert.False(Assert.Single(DeltaFrameFixService.FixLegacy(path)).Succeeded);
                Assert.False(DeltaFrameFixService.RestoreDxCache(path).Succeeded);
                Assert.False(Assert.Single(DeltaFrameFixService.RestoreLegacy(path)).Succeeded);
            }
            Assert.Equal("keep", File.ReadAllText(Path.Combine(DxCache, "shared")));
            Assert.True(Directory.Exists(backup));
            Assert.True(Directory.Exists(Path.Combine(_root, "KnownGame", "Saved", "PSOCache")));
        }
        finally { AppState.GamePath = oldGame; }
    }

    [Fact]
    public void Standard_layout_without_game_data_does_not_change_the_global_cache()
    {
        var exe = MakeStandardGame("NewGame", withSaved: false);
        Assert.True(DeltaFrameFixService.Scan(exe).GameFound);
        Assert.False(Assert.Single(DeltaFrameFixService.FixLegacy(exe)).Succeeded);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(DxCache, "shared")));
    }

    [Fact]
    public void Rejects_linked_global_cache_before_moving_saved_but_allows_pso_repair()
    {
        var exe = MakeStandardGame("Game");
        var realDx = DxCache + "-actual";
        Directory.Move(DxCache, realDx);
        CreateJunction(DxCache, realDx);
        try
        {
            var scan = DeltaFrameFixService.Scan(exe);
            Assert.True(scan.GameFound);
            Assert.NotNull(scan.DxError);
            Assert.False(Assert.Single(DeltaFrameFixService.FixLegacy(exe)).Succeeded);
            Assert.True(Directory.Exists(scan.SavedDir));
            Assert.True(DeltaFrameFixService.FixPsoCache(exe).Succeeded);
            Assert.Equal("keep", File.ReadAllText(Path.Combine(realDx, "shared")));
        }
        finally { Directory.Delete(DxCache); }
    }

    [Fact]
    public void Never_moves_saved_pso_or_global_cache_if_game_is_running()
    {
        var exe = MakeStandardGame("Game");
        var saved = Path.Combine(_root, "Game", "Saved");
        var backup = Path.Combine(saved, "PSOCache.bak-20240101-120000");
        Directory.CreateDirectory(backup);
        DeltaFrameFixService.GameRunningOverride = () => true;

        Assert.True(DeltaFrameFixService.Scan(exe).GameRunning);
        Assert.False(DeltaFrameFixService.FixPsoCache(exe).Succeeded);
        Assert.False(Assert.Single(DeltaFrameFixService.FixLegacy(exe)).Succeeded);
        Assert.False(DeltaFrameFixService.RestorePsoCache(exe).Succeeded);
        Assert.False(Assert.Single(DeltaFrameFixService.RestoreLegacy(exe)).Succeeded);
        Assert.True(Directory.Exists(Path.Combine(saved, "PSOCache")));
        Assert.True(Directory.Exists(backup));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(DxCache, "shared")));
    }

    [Fact]
    public void Stops_if_the_game_starts_before_the_directory_move()
    {
        var exe = MakeStandardGame("Game");
        var count = 0;
        DeltaFrameFixService.GameRunningOverride = () => ++count == 2;

        Assert.False(DeltaFrameFixService.FixPsoCache(exe).Succeeded);
        Assert.Equal(2, count);
        Assert.True(Directory.Exists(Path.Combine(_root, "Game", "Saved", "PSOCache")));
    }

    [Fact]
    public void Flat_layout_with_a_previous_version_backup_can_recover_after_saved_was_renamed()
    {
        var exe = Path.Combine(_root, DeltaFrameFixService.GameExecutable);
        File.WriteAllText(exe, "fixture");
        var savedBackup = Path.Combine(_root, "Saved.bak-20240101-120000");
        Directory.CreateDirectory(savedBackup);
        File.WriteAllText(Path.Combine(savedBackup, "setting"), "original");
        Assert.True(DeltaFrameFixService.Scan(exe).GameFound);
        Assert.Equal(savedBackup, DeltaFrameFixService.Scan(exe).SavedBackup);
        Assert.True(DeltaFrameFixService.RestoreSaved(exe).Succeeded);
        Assert.Equal("original", File.ReadAllText(Path.Combine(_root, "Saved", "setting")));
    }

    [Fact]
    public void Rejects_linked_saved_and_linked_restore_backups()
    {
        var exe = MakeStandardGame("Game");
        var outside = Path.Combine(_root, "DifferentData");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "data"), "untouched");
        var saved = Path.Combine(_root, "Game", "Saved");
        var savedBackup = saved + ".bak-20240101-120000";
        Directory.Move(saved, savedBackup);
        CreateJunction(saved, outside);
        try
        {
            Assert.False(DeltaFrameFixService.Scan(exe).GameFound);
            Assert.False(Assert.Single(DeltaFrameFixService.FixLegacy(exe)).Succeeded);
            Assert.False(DeltaFrameFixService.RestoreSaved(exe).Succeeded);
            Assert.True(Directory.Exists(savedBackup));
            Assert.True(Directory.Exists(DxCache));
            Assert.Equal("untouched", File.ReadAllText(Path.Combine(outside, "data")));
        }
        finally { Directory.Delete(saved); }

        var linkedBackup = saved + ".bak-20240102-120000";
        CreateJunction(linkedBackup, outside);
        try
        {
            Assert.Equal(savedBackup, DeltaFrameFixService.Scan(exe).SavedBackup);
            Assert.True(DeltaFrameFixService.RestoreSaved(exe).Succeeded);
            Assert.True(Directory.Exists(Path.Combine(saved, "PSOCache")));
            Assert.Equal("untouched", File.ReadAllText(Path.Combine(outside, "data")));
        }
        finally { Directory.Delete(linkedBackup); }
    }

    private string MakeStandardGame(string name, bool withSaved = true)
    {
        var game = Path.Combine(_root, name);
        var binary = Path.Combine(game, "Binaries", "Win64");
        Directory.CreateDirectory(binary);
        if (withSaved) Directory.CreateDirectory(Path.Combine(game, "Saved", "PSOCache"));
        var exe = Path.Combine(binary, DeltaFrameFixService.GameExecutable);
        File.WriteAllText(exe, "fixture");
        return exe;
    }

    private static void CreateJunction(string path, string target)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/j", path, target })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info);
        Assert.NotNull(process);
        Assert.True(process.WaitForExit(5000));
        Assert.Equal(0, process.ExitCode);
    }
}
