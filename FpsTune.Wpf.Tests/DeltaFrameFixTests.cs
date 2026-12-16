using System.Diagnostics;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

[Collection("BackupService serial")]
public sealed class DeltaFrameFixTests : IDisposable
{
    private readonly string _root = Path.Combine(DlssFeedbackTests.RepoRoot(), "work", "delta-cache-tests", Guid.NewGuid().ToString("N"));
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
                Assert.Null(DeltaFrameFixService.Scan(path).CachePlan);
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
    public void Rejects_linked_global_cache_and_leaves_game_data_untouched()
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
            Assert.Null(scan.CachePlan);
            Assert.False(DeltaFrameFixService.FixPsoCache(exe).Succeeded);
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
        var plan = Assert.IsType<SharedCachePlan>(DeltaFrameFixService.Scan(exe).CachePlan);
        var count = 0;
        DeltaFrameFixService.GameRunningOverride = () => ++count == 2;

        Assert.False(DeltaFrameFixService.ChangeSharedCache(exe, plan, false).Succeeded);
        Assert.Equal(2, count);
        Assert.True(Directory.Exists(Path.Combine(_root, "Game", "Saved", "PSOCache")));
    }

    [Fact]
    public void Flat_layout_with_previous_backup_is_read_only()
    {
        var exe = Path.Combine(_root, DeltaFrameFixService.GameExecutable);
        File.WriteAllText(exe, "fixture");
        var savedBackup = Path.Combine(_root, "Saved.bak-20240101-120000");
        Directory.CreateDirectory(savedBackup);
        File.WriteAllText(Path.Combine(savedBackup, "setting"), "original");
        Assert.True(DeltaFrameFixService.Scan(exe).GameFound);
        Assert.Equal(savedBackup, DeltaFrameFixService.Scan(exe).SavedBackup);
        Assert.False(DeltaFrameFixService.RestoreSaved(exe).Succeeded);
        Assert.False(Directory.Exists(Path.Combine(_root, "Saved")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(savedBackup, "setting")));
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
            Assert.False(DeltaFrameFixService.RestoreSaved(exe).Succeeded);
            Assert.True(Directory.Exists(Path.Combine(savedBackup, "PSOCache")));
            Assert.Equal("untouched", File.ReadAllText(Path.Combine(outside, "data")));
        }
        finally { Directory.Delete(linkedBackup); }
    }

    [Fact]
    public void Modern_install_discovers_previous_backups_and_prefers_the_game_root()
    {
        var exe = MakeStandardGame("Game");
        var saved = Path.Combine(_root, "Game", "Saved");
        var pso = Path.Combine(saved, "PSOCache");
        var rootBackup = pso + ".bak-20240101-120000";
        Directory.CreateDirectory(rootBackup);
        File.WriteAllText(Path.Combine(rootBackup, "source"), "root");
        var previousSaved = Path.Combine(Path.GetDirectoryName(exe)!, "Saved");
        var previousPso = Path.Combine(previousSaved, "PSOCache");
        var previousPsoBackup = previousPso + ".bak-20240102-120000";
        Directory.CreateDirectory(previousPsoBackup);
        File.WriteAllText(Path.Combine(previousPsoBackup, "source"), "previous");

        var scan = DeltaFrameFixService.Scan(exe);
        Assert.Equal(rootBackup, scan.PsoBackup);
        Assert.Equal(previousPsoBackup, scan.PreviousPsoBackup);
        Assert.True(Directory.Exists(previousPsoBackup));
        Assert.False(DeltaFrameFixService.RestorePsoCache(exe).Succeeded);
        Assert.Equal("root", File.ReadAllText(Path.Combine(rootBackup, "source")));
        Assert.Equal("previous", File.ReadAllText(Path.Combine(previousPsoBackup, "source")));
        Assert.Empty(Directory.GetFiles(pso));
    }

    [Fact]
    public void Previous_saved_backup_stays_beside_the_exe()
    {
        var exe = MakeStandardGame("Game");
        var saved = Path.Combine(_root, "Game", "Saved");
        File.WriteAllText(Path.Combine(saved, "setting"), "game root");
        var previous = Path.Combine(Path.GetDirectoryName(exe)!, "Saved");
        var backup = previous + ".bak-20240101-120000";
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "setting"), "old settings");

        var scan = DeltaFrameFixService.Scan(exe);
        Assert.Equal(backup, scan.PreviousSavedBackup);
        Assert.Equal(previous, scan.SavedRestore?.Directory);
        Assert.False(DeltaFrameFixService.RestoreSaved(exe).Succeeded);
        Assert.False(Directory.Exists(previous));
        Assert.Equal("old settings", File.ReadAllText(Path.Combine(backup, "setting")));
        Assert.Equal("game root", File.ReadAllText(Path.Combine(saved, "setting")));
    }

    [Fact]
    public void Untrusted_previous_directory_does_not_block_the_root_backup()
    {
        var exe = MakeStandardGame("Game");
        var pso = Path.Combine(_root, "Game", "Saved", "PSOCache");
        var rootBackup = pso + ".bak-20240101-120000";
        Directory.Move(pso, rootBackup);
        var realSaved = Path.Combine(_root, "OtherData");
        Directory.CreateDirectory(Path.Combine(realSaved, "PSOCache.bak-20240101-120000"));
        var oldSaved = Path.Combine(Path.GetDirectoryName(exe)!, "Saved");
        CreateJunction(oldSaved, realSaved);
        try
        {
            var scan = DeltaFrameFixService.Scan(exe);
            Assert.True(scan.GameFound);
            Assert.Equal(rootBackup, scan.PsoBackup);
            Assert.Null(scan.PreviousPsoBackup);
            Assert.False(DeltaFrameFixService.RestorePsoCache(exe).Succeeded);
            Assert.True(Directory.Exists(rootBackup));
            Assert.True(Directory.Exists(Path.Combine(realSaved, "PSOCache.bak-20240101-120000")));
        }
        finally { Directory.Delete(oldSaved); }
    }

    [Fact]
    public void Confirmed_restore_requires_the_same_backup_and_preserves_the_rebuilt_directory()
    {
        var exe = MakeStandardGame("Game");
        var pso = DxCache;
        var backup = pso + ".bak-20240101-120000";
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "shader"), "backup");
        File.WriteAllText(Path.Combine(pso, "shader"), "rebuilt");

        Assert.False(DeltaFrameFixService.RestorePsoCache(exe).Succeeded);
        var confirmed = Assert.IsType<SharedCachePlan>(DeltaFrameFixService.Scan(exe).CachePlan);
        var newer = pso + ".bak-20240102-120000";
        Directory.CreateDirectory(newer);
        Assert.False(DeltaFrameFixService.ChangeSharedCache(exe, confirmed, true).Succeeded);
        Assert.Equal("rebuilt", File.ReadAllText(Path.Combine(pso, "shader")));
        Directory.Delete(newer);

        var step = DeltaFrameFixService.ChangeSharedCache(exe, confirmed, true);
        Assert.True(step.Succeeded, step.Detail);
        Assert.Equal("backup", File.ReadAllText(Path.Combine(pso, "shader")));
        var kept = Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(pso)!, "DxCache.preserved-*"));
        Assert.Equal("rebuilt", File.ReadAllText(Path.Combine(kept, "shader")));
        Assert.Equal(kept, step.CurrentContentPath);
        Assert.Null(DeltaFrameFixService.Scan(exe).DxBackup);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_failed_second_move_attempts_rollback_and_reports_where_the_live_data_is(bool canRollBack)
    {
        var exe = MakeStandardGame("Game");
        var pso = DxCache;
        var backup = pso + ".bak-20240101-120000";
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "shader"), "backup");
        File.WriteAllText(Path.Combine(pso, "shader"), "rebuilt");
        var confirmed = Assert.IsType<SharedCachePlan>(DeltaFrameFixService.Scan(exe).CachePlan);
        var probes = 0;
        DeltaFrameFixService.GameRunningOverride = () => ++probes == 3 || (!canRollBack && probes > 3);

        var result = DeltaFrameFixService.ChangeSharedCache(exe, confirmed, true);
        Assert.False(result.Succeeded);
        Assert.Equal(4, probes);
        Assert.Equal("backup", File.ReadAllText(Path.Combine(backup, "shader")));
        var kept = Directory.GetDirectories(Path.GetDirectoryName(pso)!, "DxCache.preserved-*");
        string live;
        if (canRollBack)
        {
            Assert.Empty(kept);
            live = pso;
        }
        else
        {
            Assert.False(Directory.Exists(pso));
            live = Assert.Single(kept);
        }
        Assert.Equal(live, result.CurrentContentPath);
        Assert.Equal("rebuilt", File.ReadAllText(Path.Combine(live, "shader")));
    }

    [Fact]
    public void Occupied_or_changed_shared_cache_refuses_mutation()
    {
        var exe = MakeStandardGame("Game");
        var plan = Assert.IsType<SharedCachePlan>(DeltaFrameFixService.Scan(exe).CachePlan);
        var file = Path.Combine(DxCache, "shared");
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(DeltaFrameFixService.ChangeSharedCache(exe, plan, false).Succeeded);
        File.AppendAllText(file, "changed");
        Assert.False(DeltaFrameFixService.ChangeSharedCache(exe, plan, false).Succeeded);
        Assert.Equal("keepchanged", File.ReadAllText(file));
        Assert.False(DeltaFrameFixService.ChangeSharedCache(MakeStandardGame("Other"), plan, false).Succeeded);
    }

    [Fact]
    public void Nested_junction_and_parent_junction_cannot_redirect_cache_operations()
    {
        var exe = MakeStandardGame("Game");
        var nested = Path.Combine(DxCache, "outside");
        var destination = Path.Combine(_root, "Game", "Saved");
        CreateJunction(nested, destination);
        try { Assert.Null(DeltaFrameFixService.Scan(exe).CachePlan); }
        finally { Directory.Delete(nested); }
        var parent = Path.Combine(_root, "parent");
        CreateJunction(parent, destination);
        DeltaFrameFixService.DxCacheDirOverride = Path.Combine(parent, "PSOCache");
        try { Assert.Null(DeltaFrameFixService.Scan(exe).CachePlan); }
        finally { Directory.Delete(parent); }
        Assert.True(Directory.Exists(Path.Combine(destination, "PSOCache")));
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
