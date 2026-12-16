using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using FilePath = System.IO.Path;

namespace FpsTune.Wpf.Services;

/// <summary>Read only, known scalar fields; never executes config text or rewrites game files.</summary>
internal sealed record GameVideoConfig(string Path, DateTime LastWrite, string Sha256, Dictionary<string, string> Values)
{
    internal static readonly string[] Fields = ["width", "height", "mode", "vsync", "fps", "refresh"];
    private static readonly string[] Quality = ["render", "shadow", "effects", "texture", "post", "aa"];
    private static readonly string[] Limits = ["alwaysOn", "always", "menuOn", "menu", "backgroundOn", "background"];
    internal static IEnumerable<string> FieldsFor(CompetitiveGame game) => game switch
    {
        CompetitiveGame.DeltaForce => [.. Fields[..5], .. Quality],
        CompetitiveGame.Valorant => [.. Fields[..5], .. Limits, .. Quality],
        _ => Fields
    };
    internal string DisplayValue(string key) => DisplayValue(key, Values.GetValueOrDefault(key));
    internal static string DisplayValue(string key, string? value) => value is null ? Str.T("Str.TuningUnknown") : key switch
    {
        "mode" => Str.T(value switch { "Exclusive" => "Str.TuningModeExclusive", "Borderless" => "Str.TuningModeBorderless", "Windowed" => "Str.TuningModeWindowed", _ => "Str.TuningUnknown" }),
        "vsync" or "alwaysOn" or "menuOn" or "backgroundOn" => Str.T(value == "1" ? "Str.TuningEnabled" : "Str.Off"),
        "fps" or "always" or "menu" or "background" => value == "0" ? Str.T("Str.FrameOff") : value + " FPS",
        "render" => value + "%",
        "shadow" or "effects" or "texture" or "post" or "aa" => Str.T("Str.TuneQualityLevel", value),
        "refresh" => value + " Hz", _ => value
    };
    internal static bool ValidValues(Dictionary<string, string> values) => values.Count > 0 && values.Count <= Fields.Length + Quality.Length + Limits.Length && values.All(pair =>
        pair.Key switch
        {
            "mode" => pair.Value is "Exclusive" or "Borderless" or "Windowed",
            "vsync" or "alwaysOn" or "menuOn" or "backgroundOn" => pair.Value is "0" or "1",
            "shadow" or "effects" or "texture" or "post" or "aa" => pair.Value is "0" or "1" or "2" or "3" or "4",
            "render" or "always" or "menu" or "background" =>
                double.TryParse(pair.Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var scalar)
                && double.IsFinite(scalar) && scalar >= 1 && scalar <= (pair.Key == "render" ? 200 : 1000),
            "width" => int.TryParse(pair.Value, out var w) && w is >= 320 and <= 16384,
            "height" => int.TryParse(pair.Value, out var h) && h is >= 200 and <= 16384,
            "fps" or "refresh" => double.TryParse(pair.Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
                && double.IsFinite(n) && n >= (pair.Key == "fps" ? 0 : 20) && n <= 1000,
            _ => false
        });
    internal static string Label(string key) => Str.T(key switch
    {
        "width" => "Str.TuningFieldwidth", "height" => "Str.TuningFieldheight", "mode" => "Str.TuningFieldmode",
        "vsync" => "Str.TuningFieldvsync", "fps" => "Str.TuningFieldfps", "refresh" => "Str.TuningFieldrefresh",
        "alwaysOn" => "Str.TuneAlwaysOn", "always" => "Str.TuneAlways", "menuOn" => "Str.TuneMenuOn",
        "menu" => "Str.TuneMenuCap", "backgroundOn" => "Str.TuneBackgroundOn", "background" => "Str.TuneBackground",
        "render" => "Str.TuneScale", "shadow" => "Str.TuneShadows", "effects" => "Str.TuneEffects",
        "texture" => "Str.TuneTexture", "post" => "Str.TunePost", "aa" => "Str.TuneAA", _ => "Str.TuningUnknown"
    });

    private static bool LocalRegularPath(string path)
    {
        var full = FilePath.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.AsSpan(2).Contains(':')) return false;
        for (FileSystemInfo? entry = new FileInfo(full); entry is not null;
             entry = entry is FileInfo f ? f.Directory : ((DirectoryInfo)entry).Parent)
            if (!entry.Exists || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        return true;
    }

    internal static bool ValidFileName(string path, CompetitiveGame game)
    {
        var name = FilePath.GetFileName(path).ToLowerInvariant();
        return game switch
        {
            CompetitiveGame.Valorant => name is "gameusersettings.ini" or "shootergameusersettings.ini",
            CompetitiveGame.Cs2 => name == "cs2_video.txt",
            CompetitiveGame.Csgo => name == "csgo_video.txt",
            _ => name == "gameusersettings.ini"
        };
    }

    internal static GameVideoConfig Read(string path, CompetitiveGame game)
    {
        if (!LocalRegularPath(path)) throw new InvalidDataException(Str.T("Str.TuningConfigUnreadable"));
        var info = new FileInfo(path);
        using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > 1024 * 1024) throw new InvalidDataException(Str.T("Str.TuningConfigUnreadable"));
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        string text;
        try { text = reader.ReadToEnd(); }
        catch (DecoderFallbackException) { throw new InvalidDataException(Str.T("Str.TuningConfigUnreadable")); }
        var values = Parse(text, game);
        return new(info.FullName, info.LastWriteTime, Convert.ToHexString(SHA256.HashData(bytes)), values);
    }

    internal GameVideoConfig Fresh(CompetitiveGame game)
    {
        var fresh = Read(Path, game);
        if (fresh.Sha256 != Sha256 || fresh.Values.Count != Values.Count ||
            Values.Any(p => fresh.Values.GetValueOrDefault(p.Key) != p.Value))
            throw new IOException(Str.T("Str.TuningConfigChanged"));
        return fresh;
    }

    internal static Dictionary<string, string> Parse(string text, CompetitiveGame game)
    {
        if (text.Length > 1024 * 1024 || text.Contains('\0')) throw new InvalidDataException(Str.T("Str.TuningConfigUnreadable"));
        var raw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string key, string value)
        {
            if (raw.TryGetValue(key, out var old) && old != value) conflicts.Add(key);
            else raw[key] = value;
        }
        // CS2 与 CS:GO 的视频配置同为 KeyValues 引号格式，共用一套解析。
        if (game is CompetitiveGame.Cs2 or CompetitiveGame.Csgo)
        {
            foreach (var line in text.Split('\n'))
            {
                var match = Regex.Match(line, "^\\s*\"(?<key>[^\"\\\\]+)\"\\s+\"(?<value>[^\"\\\\]+)\"\\s*(?://.*)?$", RegexOptions.CultureInvariant);
                if (match.Success) Add(match.Groups["key"].Value, match.Groups["value"].Value);
            }
        }
        else
        {
            var section = "";
            var matchedSection = false;
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] is ';' or '#') continue;
                if (line.StartsWith('['))
                {
                    section = line.EndsWith(']') ? line : "";
                    matchedSection |= section.Equals(game == CompetitiveGame.DeltaForce ? "[/Script/Engine.GameUserSettings]"
                        : "[/Script/ShooterGame.ShooterGameUserSettings]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                var split = line.IndexOf('=');
                if (split <= 0 || split > 80) continue;
                var key = line[..split].Trim();
                var value = line[(split + 1)..].Trim();
                if (game == CompetitiveGame.Ue) { Add(key, value); continue; }
                var settings = game == CompetitiveGame.DeltaForce ? "[/Script/Engine.GameUserSettings]"
                    : "[/Script/ShooterGame.ShooterGameUserSettings]";
                if (section.Equals("[ScalabilityGroups]", StringComparison.OrdinalIgnoreCase))
                {
                    if (key.StartsWith("sg.", StringComparison.OrdinalIgnoreCase)) Add(key, value);
                }
                else if (section.Equals(settings, StringComparison.OrdinalIgnoreCase) &&
                    !key.StartsWith("sg.", StringComparison.OrdinalIgnoreCase))
                    Add(key, value);
            }
            if (game != CompetitiveGame.Ue && !matchedSection)
                throw new InvalidDataException(Str.T("Str.TuningConfigUnreadable"));
        }
        foreach (var key in conflicts) raw.Remove(key);
        var result = new Dictionary<string, string>();
        string? Get(string ini, string cs) => raw.GetValueOrDefault(game is CompetitiveGame.Cs2 or CompetitiveGame.Csgo ? cs : ini);
        void Number(string field, string? value, double min, double max)
        {
            if (double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
                && double.IsFinite(number) && number >= min && number <= max && (field is not ("width" or "height") || number == Math.Truncate(number)))
                result[field] = number.ToString("0.###", CultureInfo.InvariantCulture);
        }
        Number("width", Get("ResolutionSizeX", "setting.defaultres"), 320, 16384);
        Number("height", Get("ResolutionSizeY", "setting.defaultresheight"), 200, 16384);
        Number("fps", Get("FrameRateLimit", "fps_max"), 0, 1000);
        var sync = Get("bUseVSync", "setting.mat_vsync");
        if (sync is "0" or "1") result["vsync"] = sync;
        else if (bool.TryParse(sync, out var vsync)) result["vsync"] = vsync ? "1" : "0";
        var mode = Get("FullscreenMode", "setting.fullscreen");
        if (game is CompetitiveGame.Cs2 or CompetitiveGame.Csgo)
        {
            if (mode == "1") result["mode"] = "Exclusive";
            else if (mode == "0" && raw.GetValueOrDefault("setting.nowindowborder") is { } border && border is "0" or "1")
                result["mode"] = border == "1" ? "Borderless" : "Windowed";
            if (double.TryParse(raw.GetValueOrDefault("setting.refreshrate_numerator"), CultureInfo.InvariantCulture, out var numerator)
                && double.TryParse(raw.GetValueOrDefault("setting.refreshrate_denominator"), CultureInfo.InvariantCulture, out var denominator)
                && denominator > 0) Number("refresh", (numerator / denominator).ToString(CultureInfo.InvariantCulture), 20, 1000);
        }
        else if (mode is "0" or "1" or "2") result["mode"] = mode switch { "0" => "Exclusive", "1" => "Borderless", _ => "Windowed" };
        if (game is CompetitiveGame.DeltaForce or CompetitiveGame.Valorant)
        {
            Number("render", raw.GetValueOrDefault("sg.ResolutionQuality"), 1, 200);
            foreach (var (name, field) in new[] { ("Shadow", "shadow"), ("Effects", "effects"), ("Texture", "texture"),
                ("PostProcess", "post"), ("AntiAliasing", "aa") })
            {
                if (raw.GetValueOrDefault("sg." + name + "Quality") is "0" or "1" or "2" or "3" or "4")
                    result[field] = raw["sg." + name + "Quality"];
            }
        }
        if (game == CompetitiveGame.Valorant)
        {
            foreach (var (suffix, field) in new[] { ("Always", "always"), ("InMenus", "menu"), ("InBackground", "background") })
            {
                var flag = "bLimitFPS" + suffix;
                var cap = "MaxFPS" + suffix;
                var enabled = raw.GetValueOrDefault(flag);
                if (enabled is "0" or "1") result[field + "On"] = enabled;
                else if (bool.TryParse(enabled, out var state)) result[field + "On"] = state ? "1" : "0";
                Number(field, raw.GetValueOrDefault(cap), 1, 1000);
                if (field != "always") continue;
                var generic = result.GetValueOrDefault("fps");
                result.Remove("fps");
                if (result.TryGetValue(field, out var limit) && result.TryGetValue(field + "On", out var on))
                {
                    var observed = on == "1" ? limit : "0";
                    if ((generic == "0" || generic == observed || !raw.ContainsKey("FrameRateLimit")) && !conflicts.Contains("FrameRateLimit"))
                        result["fps"] = observed;
                }
            }
        }
        if (result.Count == 0) throw new InvalidDataException(Str.T("Str.TuningConfigUnreadable"));
        return result;
    }

    internal static IReadOnlyList<string> Discover(string gamePath, CompetitiveGame game, string? localRoot = null, IEnumerable<string>? steamRoots = null)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string path)
        {
            if (File.Exists(path) && LocalRegularPath(path)) candidates.Add(FilePath.GetFullPath(path));
        }
        localRoot ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (game == CompetitiveGame.Valorant)
        {
            var root = System.IO.Path.Combine(localRoot, "VALORANT", "Saved", "Config");
            void Account(string directory)
            {
                foreach (var name in new[] { "GameUserSettings.ini", "ShooterGameUserSettings.ini" })
                    Add(FilePath.Combine(directory, "WindowsClient", name));
            }
            Account(root);
            if (Directory.Exists(root) && !File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
                foreach (var dir in Directory.EnumerateDirectories(root, "*", new EnumerationOptions
                    { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).Take(128)) Account(dir);
        }
        else if (game == CompetitiveGame.DeltaForce)
        {
            var exe = new DirectoryInfo(FilePath.GetDirectoryName(FilePath.GetFullPath(gamePath))!);
            var install = exe.Name.Equals("Win64", StringComparison.OrdinalIgnoreCase) &&
                exe.Parent?.Name.Equals("Binaries", StringComparison.OrdinalIgnoreCase) == true
                ? exe.Parent.Parent ?? exe : exe;
            foreach (var root in new[] { FilePath.Combine(localRoot, "DeltaForce"), install.FullName })
                foreach (var platform in new[] { "WindowsClient", "WindowsNoEditor" })
                    Add(FilePath.Combine(root, "Saved", "Config", platform, "GameUserSettings.ini"));
        }
        else if (game == CompetitiveGame.Ue)
        {
            // 通用 UE 档：%LOCALAPPDATA% 的目录名只来自 catalog 的 tuning.configRoots。
            // 猜错只会"找不到配置"，绝不会读到别的游戏的数据——这是不串读的硬保证。
            var roots = new List<string>();
            foreach (var hint in GameTuning.ConfigRoots(gamePath)) roots.Add(System.IO.Path.Combine(localRoot, hint));
            for (var dir = new DirectoryInfo(System.IO.Path.GetDirectoryName(gamePath)!); dir is not null && roots.Count < 9; dir = dir.Parent) roots.Add(dir.FullName);
            foreach (var root in roots) foreach (var platform in UeConfigPlatforms)
                Add(System.IO.Path.Combine(root, "Saved", "Config", platform, "GameUserSettings.ini"));
        }
        else
        {
            steamRoots ??= DefaultSteamRoots();
            // CS:GO 与 CS2 共用 appid 730，但视频配置文件名不同：只找本档自己的文件。
            var fileName = game == CompetitiveGame.Csgo ? "csgo_video.txt" : "cs2_video.txt";
            foreach (var root in steamRoots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var users = System.IO.Path.Combine(root, "userdata"); if (!Directory.Exists(users)) continue;
                foreach (var user in Directory.EnumerateDirectories(users).Take(128)) Add(System.IO.Path.Combine(user, "730", "local", "cfg", fileName));
            }
        }
        return candidates.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>UE 项目可能落在三种平台目录名下（编辑版 / 客户端 / 通用）。</summary>
    private static readonly string[] UeConfigPlatforms = ["WindowsClient", "WindowsNoEditor", "Windows"];

    private static IEnumerable<string> DefaultSteamRoots()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        return new[] { key?.GetValue("SteamPath") as string, System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam") }
            .Where(p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToArray();
    }
}
