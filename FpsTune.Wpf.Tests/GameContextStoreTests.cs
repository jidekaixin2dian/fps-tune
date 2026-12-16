using FpsTune.Wpf.Core;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>0.2.0 M2：多游戏档案与逐游戏检测快照（迁移、隔离、CLI 契约文件不受触碰）。</summary>
[Collection("BackupService serial")]
public sealed class GameContextStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "fpstune-gamectx-tests-" + Guid.NewGuid().ToString("N"));

    public GameContextStoreTests()
    {
        Directory.CreateDirectory(_dir);
        StateStore.BaseDirOverride = _dir;
    }

    public void Dispose()
    {
        StateStore.BaseDirOverride = null;
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Switcher_uses_friendly_defaults_and_preserves_user_names()
    {
        const string path = @"C:\Games\DeltaForceClient-Win64-Shipping.exe";
        Assert.Equal(GamePathService.LabelFor(path), new GameSwitcherItem("DeltaForceClient-Win64-Shipping", "id", path).DisplayLabel);
        Assert.Equal(GamePathService.LabelFor(path), new GameSwitcherItem("DeltaForceClient-Win64-Shipping.exe", "id", path).DisplayLabel);
        Assert.Equal("My custom game", new GameSwitcherItem("My custom game", "id", path).DisplayLabel);
        Assert.Equal("Add game", new GameSwitcherItem("Add game", null, null).DisplayLabel);
    }

    [Fact]
    public void Migrates_legacy_game_path_txt_once()
    {
        File.WriteAllText(Path.Combine(_dir, "game-path.txt"), @"C:\Games\Delta.exe", Encoding.UTF8);

        var games = StateStore.LoadGames();

        var profile = Assert.Single(games);
        Assert.Equal(@"C:\Games\Delta.exe", profile.ExePath);
        Assert.Equal("Delta", profile.Name);
        // 幂等：再次读取不重建（改写 game-path.txt 不影响已迁移档案）
        File.WriteAllText(Path.Combine(_dir, "game-path.txt"), @"C:\Games\Other.exe", Encoding.UTF8);
        Assert.Equal(profile.Id, Assert.Single(StateStore.LoadGames()).Id);
    }

    [Fact]
    public void AddGame_dedupes_by_path_case_insensitive()
    {
        var a = StateStore.AddGame(@"C:\Games\CS2.exe");
        var b = StateStore.AddGame(@"c:\games\cs2.EXE");
        Assert.Equal(a.Id, b.Id);

        StateStore.AddGame(@"C:\Games\Valorant.exe");
        Assert.Equal(2, StateStore.LoadGames().Count);
    }

    [Fact]
    public void Read_only_discovered_target_is_visible_without_creating_a_saved_profile()
    {
        var previous = AppState.GamePath;
        var executable = Path.Combine(_dir, "discovered.exe");
        File.WriteAllText(executable, "not executed");
        try
        {
            AppState.GamePath = executable;
            var items = GameContextService.BuildSwitcherItems();
            Assert.Equal(executable, GameContextService.SelectedItem(items)?.ExePath);
            Assert.Empty(StateStore.LoadGames());
            Assert.Equal(2, items.Count); // Current discovery plus the explicit add entry.
        }
        finally { AppState.GamePath = previous; }
    }

    [Fact]
    public void Startup_restores_saved_selection_and_its_detection_snapshot()
    {
        // 契约变更（2026-11-01）：重启后不再只恢复路径，而是一并载入该游戏自己的检测快照——
        // 否则「优化」页会一直空着，用户必须回检测页手动点「加载到优化页」。
        var profile = StateStore.AddGame(@"C:\Games\Saved.exe");
        StateStore.SaveGamePath(profile.ExePath);
        StateStore.SaveDetectForGame(profile.Id, CurrentSnapshot(profile.ExePath));
        StateStore.SaveDetectMetaForGame(profile.Id, StateStore.CurrentDetectMeta(DateTime.Now, 100));
        var previousPath = AppState.GamePath;
        var previousDetection = AppState.DetectJson;
        var previousItems = AppState.Items;
        try
        {
            AppState.GamePath = null;
            AppState.DetectJson = null;
            AppState.Items = [];

            GameContextService.RestoreSavedSelection();

            Assert.Equal(profile.ExePath, AppState.GamePath);
            Assert.Equal(profile.Id, GameContextService.SelectedItem(GameContextService.BuildSwitcherItems())?.ProfileId);
            Assert.NotNull(AppState.DetectJson);
            Assert.Contains(AppState.Items, item => item.Id == "game-mode");
        }
        finally
        {
            AppState.GamePath = previousPath;
            AppState.DetectJson = previousDetection;
            AppState.Items = previousItems;
        }
    }

    [Fact]
    public void Startup_does_not_invent_detection_when_the_game_has_no_snapshot()
    {
        var profile = StateStore.AddGame(@"C:\Games\NoSnapshot.exe");
        StateStore.SaveGamePath(profile.ExePath);
        var previousPath = AppState.GamePath;
        var previousDetection = AppState.DetectJson;
        var previousItems = AppState.Items;
        try
        {
            AppState.GamePath = null;
            AppState.DetectJson = CurrentSnapshot(@"C:\Games\Another.exe");
            AppState.Items = DetectionData.ParseItems(AppState.DetectJson.AsObject());
            Assert.NotEmpty(AppState.Items);

            GameContextService.RestoreSavedSelection();

            Assert.Equal(profile.ExePath, AppState.GamePath);
            Assert.Null(AppState.DetectJson);
            Assert.Empty(AppState.Items);
        }
        finally
        {
            AppState.GamePath = previousPath;
            AppState.DetectJson = previousDetection;
            AppState.Items = previousItems;
        }
    }

    internal static JsonObject CurrentSnapshot(string path)
    {
        var root = Snapshot(OptimizationCatalog.Items.Select(def => def.Id).ToArray());
        root["gamePath"] = path;
        return root;
    }

    [Fact]
    public void Global_and_game_snapshots_require_matching_paths_and_current_rows_and_keep_old_files()
    {
        const string a = @"C:\A\game.exe";
        const string b = @"C:\B\game.exe";
        var meta = StateStore.CurrentDetectMeta(DateTime.Now, 14);
        StateStore.SaveDetect(CurrentSnapshot(a));
        StateStore.SaveDetectMeta(meta);
        Assert.NotNull(StateStore.LoadCurrentDetection(a.ToLowerInvariant()));
        Assert.Null(StateStore.LoadCurrentDetection(null));
        Assert.Null(StateStore.LoadCurrentDetection(b));
        var game = StateStore.AddGame(b);
        StateStore.SaveDetectForGame(game.Id, CurrentSnapshot(b));
        Assert.Null(StateStore.LoadCurrentDetection(b));
        StateStore.SaveDetectMetaForGame(game.Id, new StateStore.DetectMeta(DateTime.Now, 1));
        Assert.Null(StateStore.LoadCurrentDetection(b));
        StateStore.SaveDetectMetaForGame(game.Id, meta);
        Assert.NotNull(StateStore.LoadCurrentDetection(b));

        var old = CurrentSnapshot(b);
        var rows = old["items"]!.AsArray();
        rows[0]!["id"] = rows[1]!["id"]!.GetValue<string>();
        StateStore.SaveDetectForGame(game.Id, old);
        Assert.Null(StateStore.LoadCurrentDetection(b));
        rows.RemoveAt(0);
        rows.RemoveAt(0);
        StateStore.SaveDetectForGame(game.Id, old);
        Assert.Null(StateStore.LoadCurrentDetection(b));
        Assert.Equal(rows.Count, StateStore.LoadDetectForGame(game.Id)!["items"]!.AsArray().Count);

        StateStore.SaveDetectForGame(game.Id, CurrentSnapshot(a));
        Assert.Null(StateStore.LoadCurrentDetection(b));
        Assert.Equal(a, StateStore.LoadDetectForGame(game.Id)!["gamePath"]!.GetValue<string>());
    }

    [Fact]
    public void Switching_and_startup_discard_stale_items_and_preserve_the_selected_game()
    {
        var a = StateStore.AddGame(@"C:\A\game.exe");
        var b = StateStore.AddGame(@"C:\B\game.exe");
        var previous = (AppState.GamePath, AppState.DetectJson, AppState.Items, GameContextService.IsBusyProvider);
        try
        {
            GameContextService.IsBusyProvider = () => false;
            var meta = StateStore.CurrentDetectMeta(DateTime.Now, 45);
            StateStore.SaveGamePath(a.ExePath);
            StateStore.SaveDetectForGame(a.Id, CurrentSnapshot(a.ExePath));
            StateStore.SaveDetectMetaForGame(a.Id, meta);
            StateStore.SaveDetectForGame(b.Id, CurrentSnapshot(b.ExePath));
            StateStore.SaveDetectMetaForGame(b.Id, meta with { CatalogFingerprint = "old" });
            GameContextService.RestoreSavedSelection();
            Assert.Equal(OptimizationCatalog.Items.Count, AppState.Items.Count);
            Assert.True(GameContextService.SwitchTo(b.ExePath, detectIfMissing: true));
            Assert.Equal(b.ExePath, AppState.GamePath);
            Assert.Null(AppState.DetectJson);
            Assert.Empty(AppState.Items);
            Assert.True(GameContextService.NeedsDetection);
            GameContextService.RestoreSavedSelection();
            Assert.Equal(b.ExePath, AppState.GamePath);
            Assert.Null(AppState.DetectJson);
            Assert.Empty(AppState.Items);
        }
        finally
        {
            GameContextService.ClearNeedsDetection();
            (AppState.GamePath, AppState.DetectJson, AppState.Items, GameContextService.IsBusyProvider) = previous;
        }
    }

    /// <summary>与真实检测快照同构的最小 JSON（字段够 DetectionData.ParseItems 解析）。</summary>
    internal static JsonObject Snapshot(params string[] itemIds)
    {
        var items = new JsonArray();
        foreach (var id in itemIds)
        {
            items.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = id,
                ["desc"] = "",
                ["sideEffect"] = "",
                ["admin"] = false,
                ["default"] = false,
                ["reboot"] = false,
                ["optimized"] = false,
            });
        }
        return new JsonObject
        {
            ["tool"] = "fps-tune",
            ["version"] = "0.4.0",
            ["mode"] = "detect",
            ["admin"] = false,
            ["items"] = items,
        };
    }

    [Fact]
    public void Selecting_auto_detected_game_persists_path_without_replacing_context()
    {
        var profile = StateStore.AddGame(@"C:\Games\Detected.exe");
        var previousPath = AppState.GamePath;
        var previousBusy = GameContextService.IsBusyProvider;
        var previousDetection = AppState.DetectJson;
        try
        {
            StateStore.SaveGamePath(null);
            AppState.GamePath = profile.ExePath;
            GameContextService.IsBusyProvider = null;
            var detection = new JsonObject { ["sentinel"] = true };
            AppState.DetectJson = detection;

            Assert.True(GameContextService.SwitchTo(profile.ExePath));

            Assert.Equal(profile.ExePath, StateStore.LoadGamePath());
            Assert.Same(detection, AppState.DetectJson);
        }
        finally
        {
            AppState.GamePath = previousPath;
            AppState.DetectJson = previousDetection;
            GameContextService.IsBusyProvider = previousBusy;
        }
    }

    [Fact]
    public void PerGame_snapshots_are_isolated_and_leave_last_detect_untouched()
    {
        var g1 = StateStore.AddGame(@"C:\Games\A.exe");
        var g2 = StateStore.AddGame(@"C:\Games\B.exe");

        var rootA = new JsonObject { ["gamePath"] = @"C:\Games\A.exe", ["items"] = new JsonArray() };
        var rootB = new JsonObject { ["gamePath"] = @"C:\Games\B.exe", ["items"] = new JsonArray() };
        StateStore.SaveDetectForGame(g1.Id, rootA);
        StateStore.SaveDetectForGame(g2.Id, rootB);

        File.WriteAllText(Path.Combine(_dir, "last-detect.json"), "{\"sentinel\":true}");

        Assert.Equal(@"C:\Games\A.exe", StateStore.LoadDetectForGame(g1.Id)!["gamePath"]!.GetValue<string>());
        Assert.Equal(@"C:\Games\B.exe", StateStore.LoadDetectForGame(g2.Id)!["gamePath"]!.GetValue<string>());
        Assert.Null(StateStore.LoadDetectForGame("g-nope"));
        // 红线：CLI 契约文件 last-detect.json 不被逐游戏快照触碰
        Assert.Contains("sentinel", File.ReadAllText(Path.Combine(_dir, "last-detect.json")));
    }

    [Fact]
    public void DetectMetaForGame_never_borrows_global_meta()
    {
        var g = StateStore.AddGame(@"C:\Games\A.exe");
        var at = new DateTime(2026, 9, 30, 12, 0, 0);
        StateStore.SaveDetectMeta(at, 4321); // 全局 meta（P3-4 文件）

        Assert.Null(StateStore.LoadDetectMetaForGame(g.Id));

        StateStore.SaveDetectMetaForGame(g.Id, new StateStore.DetectMeta(at.AddMinutes(1), 111));
        Assert.Equal(111, StateStore.LoadDetectMetaForGame(g.Id)!.ElapsedMs);
        // 全局 meta 未被逐游戏写入污染
        Assert.Equal(4321, StateStore.LoadDetectMeta()!.ElapsedMs);
    }
}
