using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FpsTune.Wpf.Services;

public sealed class AppSettings
{
    public string WeChat { get; set; } = "";
    public string QQ { get; set; } = "";
    public string Douyin { get; set; } = "";
    public string Email { get; set; } = "";
    public string WeChatLink { get; set; } = "";
    public string QQLink { get; set; } = "";
    public string DouyinLink { get; set; } = "";
    public string ThemeMode { get; set; } = "dark";
    // 首页"继续使用"：最近访问页面键（不含 home），最多 6 个。
    public List<string> RecentPages { get; set; } = [];
    // 滤镜列表上次选的分类键（all/soft/deexpose/bright/color/game/face），下次打开沿用。
    public string FilterCategory { get; set; } = "all";
    public CornerPreferences Corners { get; set; } = new();
    public bool CheckUpdatesOnStartup { get; set; } = true;
    public bool WallpaperEnabled { get; set; }
    public double WallpaperOpacity { get; set; } = 0.18;
    public GamePreparationOptions Preparation { get; set; } = new();
    public EqualizerSettings? EqualizerDraft { get; set; }
    /// <summary>「游戏听声」三个旋钮的上次取值；只用于回填滑块，曲线本身仍以 <see cref="EqualizerDraft"/> 为准。</summary>
    public GameAudioTuning? GameAudioTuningDraft { get; set; }
    /// <summary>最近一次套到桌面的滤镜方案 id；「我的方案」保存时按它抓滤镜段，删掉方案后自然失效。</summary>
    public string? FilterSchemeId { get; set; }
    public MemoryAutoCleanupOptions MemoryAutoCleanup { get; set; } = new();
    public List<string> MemoryBackgroundApps { get; set; } = [];
    public bool AutoRecordEnabled { get; set; }
    public List<string> AutoRecordGames { get; set; } = [];
    public HudAppearance HudAppearance { get; set; } = new();

    // 托盘常驻（v1.2 起）：关闭去向（X / Alt+F4）与全局热键、完成通知沿用各自设置；
    // 最小化自 0.4.0 起回归常规语义（任务栏），是否随最小化进托盘改为显式 opt-in。
    public bool MinimizeToTray { get; set; }

    public string CloseAction { get; set; } = CloseBehavior.Ask;
    public bool HotkeyEnabled { get; set; } = true;
    public bool NotifyOnComplete { get; set; } = true;

    // 更新完成后「这个版本改了什么」的弹窗只弹一次：记下已经看过的版本。
    public string WhatsNewSeenVersion { get; set; } = "";
    // 兼容旧配置。任意版本看完或跳过新手教程后，只从「更多」手动重播。
    public string TourSeenVersion { get; set; } = "";
    public List<string> DismissedPageTips { get; set; } = [];

    // 低配模式: 减弱动效与阴影、拉长采样间隔
    public bool LowSpecMode { get; set; }

    // 按游戏自动应用：同一用户会话内核对可执行文件完整路径，不读取进程内存。
    public bool AutoProfileEnabled { get; set; }
    public List<AutoProfileBinding> AutoProfileBindings { get; set; } = new();

    // 游戏运行时保持 0.5 ms 计时器分辨率（opt-in，默认关闭）。
    public bool GameTimerBoostEnabled { get; set; }

    // 游戏自动化（opt-in，默认关闭）：启动边沿触发，不做持续监控写操作。
    public bool AutoPreparationEnabled { get; set; }
    public bool AutoRefreshBoostEnabled { get; set; }
    // 游戏时后台应用让路：按用户在维护页挑选的后台应用清单，隔离到效率核并降优先级。
    public bool AutoAffinityIsolateEnabled { get; set; }
    public bool AutoEcoQosEnabled { get; set; }
    // 独立程序滤镜守护（opt-in，默认关闭）：前台进程命中规则时切滤镜 ICC。
    public bool FilterWatcherEnabled { get; set; }
    // 关闭后保持：关掉主窗口不退出，留在托盘里继续跟随（默认关）。
    public bool FilterWatcherKeepAfterExit { get; set; }
    // 进游戏时提示：自动套上滤镜时弹一次托盘气泡（默认关）。
    public bool FilterApplyNotify { get; set; }
    // 切出游戏就恢复（默认开＝一直沿用的前台跟随）；关掉后改成跟进程走，切到桌面也保持，进程退出才还原。
    public bool FilterRestoreOnFocusLoss { get; set; } = true;
    // 没收录到的游戏也自动应用：按下面的范围当场判断，用「全自动模板」套上。
    public bool FilterAutoFallbackEnabled { get; set; }
    // 全自动范围：fullscreen（全屏游戏）/ gamedir（仅游戏目录）/ any（所有前台程序）。
    public string FilterAutoScope { get; set; } = "fullscreen";

    // 全屏自动切换画面方案（opt-in，默认关闭）：游戏进全屏时套用选定方案，退出全屏还原。
    // 与上面的进程规则守护互斥：两个都开时只生效全屏方案。
    public bool FullscreenPresetEnabled { get; set; }
    // gamma = 游戏内生效（默认，走显示器 LUT）；icc = 仅色彩管理应用感知。
    public string FullscreenPresetChannel { get; set; } = "gamma";
    // 方案名取 IccFilterPreset 的枚举名（Vivid / ShadowBoost / …）；空 = 未选。
    public string FullscreenPresetName { get; set; } = "";
    // 只对 catalog/games.json 里登记的可执行文件生效，避免看视频/全屏浏览器被误切。
    public bool FullscreenPresetOnlyForGames { get; set; } = true;
    // 外置准星（opt-in，默认关闭）：覆盖窗 + AW 战术据枪（按住右键隐藏）。
    public bool CrosshairEnabled { get; set; }
    public string CrosshairStyle { get; set; } = "cross";
    public string CrosshairColor { get; set; } = "#00FF66";
    public double CrosshairSize { get; set; } = 12;
    public double CrosshairGap { get; set; } = 4;
    public double CrosshairThickness { get; set; } = 2;
    public double CrosshairOpacity { get; set; } = 90;
    public bool CrosshairAdaptiveHide { get; set; } = true;

    // 显示方式（参考实现）：always = 常显（叠加开镜隐藏，即原行为）；fire = 按住开火键才显示；
    // ads = 战术据枪（平时隐藏，按住/点击开镜键显示）。同一时间只有一种语义生效。
    public string CrosshairDisplayMode { get; set; } = "always";
    // 开镜方式：hold = 按住右键；toggle = 点击右键切换。只记录右键推定状态，不读取游戏。
    public string CrosshairAdsMode { get; set; } = "hold";
    // 开镜期间隐藏准星（fire 模式默认开；always 模式复用它替代旧的 CrosshairAdaptiveHide）。
    public bool CrosshairHideOnAds { get; set; } = true;
    // 触发键：MouseLeft / MouseRight / MouseMiddle / XButton1 / XButton2，或 System.Windows.Forms.Keys 名（如 F1）。
    public string CrosshairFireTrigger { get; set; } = "MouseLeft";
    public string CrosshairAdsTrigger { get; set; } = "MouseRight";
    // 同步快捷键：空 = 未设置。按一次把推定开镜状态拉回「未开镜」。
    public string CrosshairSyncTrigger { get; set; } = "";
    // 触发/还原延迟（毫秒，0 = 立即）。
    public int CrosshairShowDelayMs { get; set; }
    public int CrosshairHideDelayMs { get; set; }

    // 键鼠缓冲区深度（参考实现）：写入 kbdclass/mouclass 的 DataQueueSize，重启后生效。
    // 推荐值由鼠标报告率推出（见 Core/InputQueuePolicy），低于推荐值时界面提示并二次确认。
    // 默认就落在输入区间的 8 的步长网格上（100 会被规范化成 104，界面首屏数字会自己跳一格）。
    public int KeyboardQueueDepth { get; set; } = 104;
    internal const int DefaultMouseQueueDepth = 104;
    public int MouseQueueDepth { get; set; } = DefaultMouseQueueDepth;
    // 鼠标报告率（Hz），用于算覆盖时长与推荐深度；默认 1000。
    internal const int DefaultMousePollingRate = 1000;
    public int MousePollingRate { get; set; } = DefaultMousePollingRate;

    // Saving a tour or theme after a corrupt load must not authorize applying
    // recovery defaults to the two drivers, even on the next launch.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool InputQueueNeedsConfirmation { get; set; }
    // An explicitly accepted measurement can equal the default. It confirms
    // the rate alone, never the queue depths lost with the old settings.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool PollingRateConfirmedDuringRecovery { get; set; }

    // 音频：跟随系统默认输出设备（换耳机/音箱后把均衡器写到新的默认端点）。
    public bool AudioFollowDefaultOutput { get; set; } = true;

    // 安装信息被外部工具清掉时开机问过一次「要不要补回来」；用户说以后再说就不再打扰。
    public bool InstallRepairDeclined { get; set; }

    // 方案热键（Ctrl+Alt+1/2/3）：按下把方案库第 1/2/3 条套到桌面。写屏动作，默认关。
    public bool FilterSchemeHotkeysEnabled { get; set; }

    public bool HasContact =>
        !string.IsNullOrWhiteSpace(WeChat) ||
        !string.IsNullOrWhiteSpace(QQ) ||
        !string.IsNullOrWhiteSpace(Douyin) ||
        !string.IsNullOrWhiteSpace(Email);
}

/// <summary>按进程名触发配置方案的最小持久化映射。</summary>
public sealed class AutoProfileBinding
{
    public string DisplayName { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public string ExePath { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public bool Enabled { get; set; } = true;

    public AutoProfileBinding Clone() => new()
    {
        DisplayName = DisplayName,
        ProcessName = ProcessName,
        ExePath = ExePath,
        ProfileName = ProfileName,
        Enabled = Enabled
    };

    /// <summary>Process.GetProcessesByName 使用不带 .exe 的规范名。</summary>
    public static string NormalizeProcessName(string? value)
    {
        var text = (value ?? "").Trim().Trim('"');
        if (text.Length == 0)
            return "";

        var name = Path.GetFileName(text);
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return name.Trim();
    }
}

public static class SettingsService
{
    private static string BaseDir => UserDataPaths.Root;

    private static string SettingsFile => Path.Combine(BaseDir, "settings.json");

    public static AppSettings Current { get; private set; } = new();

    private static AppSettings CreateDefault() => new()
    {
        WeChat = "jiaxindeyang",
        QQ = "1335638265",
        Douyin = "jiaxindeyang",
        Email = "",
        WeChatLink = "",
        QQLink = ProductLinks.CommunityUrl,
        DouyinLink = "https://v.douyin.com/sf-DA6eLcjQ/",
        ThemeMode = "system"
    };

    /// <summary>
    /// 启动时读不到配置文件（IO/占用/权限）时置位：本轮按默认值运行，但**拒绝回写**，
    /// 否则用户下一次点任何开关都会用默认值覆盖掉磁盘上真正的设置。
    /// </summary>
    internal static bool SettingsFileUnreadable { get; private set; }

    /// <summary>启动读取/解析失败时给界面用的一句话（null = 一切正常）。</summary>
    internal static string? LoadWarning { get; private set; }
    private static SettingsRepair? _repair;
    internal static string? CorruptArchivePath => _repair?.ArchivePath;

    // The startup warning remains meaningful even after the user saves a repair.
    internal static bool UsingFallbackSettings { get; private set; }

    public static void Load() => Load(readOnly: false);

    internal static void Load(bool readOnly)
    {
        SettingsFileUnreadable = false;
        SettingsFileCorrupt = false;
        LoadWarning = null;
        _repair = null;
        UsingFallbackSettings = false;
        byte[]? original = null;
        try
        {
            original = ReadWithRetry();
            if (original is null)
            {
                Current = CreateDefault();
                return;
            }

            // Preserve the original decoder's BOM handling, including older UTF-16 files.
            using var reader = new StreamReader(new MemoryStream(original, writable: false), Encoding.UTF8);
            Current = JsonSerializer.Deserialize<AppSettings>(reader.ReadToEnd())
                ?? throw new JsonException("Expected a settings object.");
            Current.TourSeenVersion ??= "";
            Current.DismissedPageTips ??= [];
            Current.AutoProfileBindings ??= new List<AutoProfileBinding>();
            Current.Preparation ??= new();
            Current.MemoryAutoCleanup = (Current.MemoryAutoCleanup ?? new()).Normalize();
            Current.MemoryBackgroundApps ??= [];
            Current.AutoRecordGames = AutoPerformanceSessionService.NormalizePaths(Current.AutoRecordGames).ToList();
            Current.HudAppearance = (Current.HudAppearance ?? new()).Normalize();
            Current.Corners = (Current.Corners ?? new()).Normalize();
            Current.CloseAction = CloseBehavior.Normalize(Current.CloseAction);
            Current.WallpaperOpacity = WallpaperService.NormalizeOpacity(Current.WallpaperOpacity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 「读不出来」不等于「没有配置」：被杀毒软件占着、被别的进程锁着、权限不足都属这一类。
            // 这时既不要留档成损坏文件（会误导），也不能按默认值回写（会真的把用户设置覆盖掉）。
            Current = CreateDefault();
            UsingFallbackSettings = true;
            SettingsFileUnreadable = true;
            LoadWarning = ex.Message;
        }
        catch (Exception ex)
        {
            // 只有留档成功且原文件未变化，才允许用修复后的设置覆盖损坏版本。
            if (!readOnly && original is not null) _repair = SettingsRepair.Preserve(SettingsFile, original);
            SettingsFileUnreadable = _repair is null;
            UsingFallbackSettings = true;
            SettingsFileCorrupt = true;
            LoadWarning = ex.Message;
            Current = CreateDefault();
            Current.InputQueueNeedsConfirmation = true;
        }
    }

    /// <summary>设置文件偶尔会被瞬时占用（杀软扫描/同步盘），读三次再判定失败。</summary>
    private static byte[]? ReadWithRetry()
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return File.ReadAllBytes(SettingsFile);
            }
            // File.Exists reports false on access errors as well. Only a missing file
            // on the first attempt indicates a new profile.
            catch (FileNotFoundException) when (attempt == 0) { return null; }
            catch (DirectoryNotFoundException) when (attempt == 0) { return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                Thread.Sleep(80);
            }
        }
        throw last!;
    }

    /// <summary>true = 这次启动发现配置文件内容损坏。留档状态和当前可用性单独记录。</summary>
    public static bool SettingsFileCorrupt { get; private set; }

    public static SettingsSaveDisposition Save(AppSettings settings)
    {
        // 自动生成常用个人主页链接
        if (string.IsNullOrWhiteSpace(settings.QQLink) && !string.IsNullOrWhiteSpace(settings.QQ))
            settings.QQLink = "https://user.qzone.qq.com/" + Uri.EscapeDataString(settings.QQ);

        // 微信个人微信号没有公开主页，不能自动生成；点击时会复制微信号。
        // 如果你有自定义个人主页/二维码页面，可以在设置里手动填写。

        Current = settings;
        // 启动时原始文件读不出来：这一轮只在内存里生效，绝不把默认值覆盖回磁盘。
        // （会话中用户仍能改，界面按新值工作；下次启动读到原文件时设置会「回退」，比丢配置好。）
        if (SettingsFileUnreadable) return SettingsSaveDisposition.MemoryOnly;
        Directory.CreateDirectory(BaseDir);
        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
        if (UsingFallbackSettings && SettingsFileCorrupt)
        {
            if (_repair is null || !_repair.TryWrite(SettingsFile, json))
            {
                SettingsFileUnreadable = true;
                return SettingsSaveDisposition.MemoryOnly;
            }
        }
        else AtomicFile.WriteAllText(SettingsFile, json, new UTF8Encoding(false));
        UsingFallbackSettings = false;
        return SettingsSaveDisposition.Saved;
    }
}
