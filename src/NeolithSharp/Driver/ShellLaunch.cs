using System.Text.Json;

namespace NeolithSharp.Driver;

/// <summary>
/// 桌面外殼（Windows GUI / 之後其他桌面殼）共用的啟動設定邏輯：
/// 第一次打開選 lib 資料夾＋config、之後記住不用批次檔、一鍵包
/// 預設跳過首次設定。純邏輯、不碰任何 UI toolkit，跨平台可測；
/// GUI 只是殼，driver 本體行為不因這層改變。
///
/// 解析優先序：
///   1. 執行檔旁的 lithosnet-gui.json（preset：一鍵包作者預先放好，
///      相對路徑以該檔所在資料夾為基準；使用者在 GUI 改的設定
///      也寫回同一檔，整個包搬資料夾仍有效）
///   2. 使用者設定目錄的 gui-settings.json（記住上次選擇）
///   3. 自動偵測：執行檔旁/工作目錄下的 mudlib/，或該目錄本身
///      就是 lib 根目錄（config 候選 config.mmorpg → config.ini →
///      config.neolith → adm/etc/config.*）
///   4. 預設值（工作目錄/mudlib + config.mmorpg），等使用者選
/// </summary>
public enum ShellSettingsSource
{
    /// <summary>一鍵包 preset（執行檔旁 lithosnet-gui.json）。</summary>
    Preset,
    /// <summary>記住的上次選擇（使用者設定目錄）。</summary>
    Remembered,
    /// <summary>自動偵測到的 mudlib/config。</summary>
    Discovered,
    /// <summary>什麼都沒找到的預設值，等使用者選。</summary>
    Default,
}

public sealed class ShellLaunchSettings
{
    public string MudlibDirectory = "";
    public string ConfigPath = "";
    /// <summary>preset 可要求開啟 GUI 就自動啟動（一鍵包形狀）。</summary>
    public bool AutoStart;
    public ShellSettingsSource Source = ShellSettingsSource.Default;
    /// <summary>Save 應寫回的檔案（preset 模式寫回 preset 本身，
    /// 其餘寫使用者設定目錄）。</summary>
    public string SettingsFilePath = "";
    /// <summary>解析過程的白話警告（preset 損壞、記住的路徑已不存在等），
    /// GUI 顯示在終端窗口，不閃退、不靜默改用別的 lib。</summary>
    public readonly List<string> Warnings = new();
}

public static class ShellLaunch
{
    public const string PresetFileName = "lithosnet-gui.json";
    public const string RememberedFileName = "gui-settings.json";

    // config 候選順序：內建 lib 的 config.mmorpg 第一，人在江湖形狀
    // 的根目錄 config.ini 第二，其後 config.neolith 與 adm/etc/config.*
    // （ES2 形狀 adm/etc/config.ES2）。與 Android 端掃描順序一致。
    static readonly string[] ConfigCandidates =
        { "config.mmorpg", "config.ini", "config.neolith" };

    public static ShellLaunchSettings Resolve(string exeDir, string cwd, string appDataDir)
    {
        exeDir = FullOrEmpty(exeDir);
        cwd = FullOrEmpty(cwd);
        appDataDir = FullOrEmpty(appDataDir);
        string rememberedPath = appDataDir.Length > 0
            ? Path.Combine(appDataDir, RememberedFileName) : "";
        var warnings = new List<string>();

        // 1) 一鍵包 preset。
        if (exeDir.Length > 0)
        {
            string presetPath = Path.Combine(exeDir, PresetFileName);
            if (File.Exists(presetPath))
            {
                if (TryLoadFile(presetPath, out var preset, out string error))
                {
                    preset.Source = ShellSettingsSource.Preset;
                    preset.SettingsFilePath = presetPath;
                    preset.Warnings.AddRange(warnings);
                    AddMissingPathWarnings(preset);
                    return preset;
                }
                warnings.Add("一鍵包設定檔 " + PresetFileName + " 讀取失敗（" + error +
                             "），改用記住的設定或自動偵測。");
            }
        }

        // 2) 記住的上次選擇。路徑已不存在也照樣帶入並警告，
        //    不靜默換成別的 lib（使用者重新選即可）。
        if (rememberedPath.Length > 0 && File.Exists(rememberedPath))
        {
            if (TryLoadFile(rememberedPath, out var remembered, out string error))
            {
                remembered.Source = ShellSettingsSource.Remembered;
                remembered.SettingsFilePath = rememberedPath;
                remembered.Warnings.AddRange(warnings);
                AddMissingPathWarnings(remembered);
                return remembered;
            }
            warnings.Add("記住的設定檔讀取失敗（" + error + "），改用自動偵測。");
        }

        // 3) 自動偵測。
        foreach (string baseDir in new[] { exeDir, cwd })
        {
            if (baseDir.Length == 0) continue;
            foreach (string candidate in new[]
                     { Path.Combine(baseDir, "mudlib"), baseDir })
            {
                if (!Directory.Exists(candidate)) continue;
                string config = DiscoverConfig(candidate);
                if (config == null) continue;
                // 目錄本身當 lib 根目錄時要求更嚴（要有 master 或
                // 專屬 config 名），避免把隨便放了 config.ini 的
                // 資料夾誤認成 mudlib。
                if (candidate == baseDir && !LooksLikeMudlibRoot(candidate))
                    continue;
                var found = new ShellLaunchSettings
                {
                    MudlibDirectory = candidate,
                    ConfigPath = config,
                    Source = ShellSettingsSource.Discovered,
                    SettingsFilePath = rememberedPath,
                };
                found.Warnings.AddRange(warnings);
                return found;
            }
        }

        // 4) 預設值，等使用者選。
        string fallbackMudlib = Path.Combine(
            cwd.Length > 0 ? cwd : ".", "mudlib");
        var fallback = new ShellLaunchSettings
        {
            MudlibDirectory = fallbackMudlib,
            ConfigPath = Path.Combine(fallbackMudlib, "config.mmorpg"),
            Source = ShellSettingsSource.Default,
            SettingsFilePath = rememberedPath,
        };
        fallback.Warnings.AddRange(warnings);
        return fallback;
    }

    /// <summary>在 mudlib 根目錄找 config 檔，找不到回 null。</summary>
    public static string DiscoverConfig(string mudlibDir)
    {
        if (string.IsNullOrEmpty(mudlibDir) || !Directory.Exists(mudlibDir))
            return null;
        foreach (string name in ConfigCandidates)
        {
            string path = Path.Combine(mudlibDir, name);
            if (File.Exists(path)) return path;
        }
        string etcDir = Path.Combine(mudlibDir, "adm", "etc");
        if (Directory.Exists(etcDir))
        {
            var found = Directory.GetFiles(etcDir, "config.*");
            Array.Sort(found, StringComparer.OrdinalIgnoreCase);
            if (found.Length > 0) return found[0];
        }
        return null;
    }

    static bool LooksLikeMudlibRoot(string dir)
    {
        foreach (string rel in new[]
                 {
                     "adm/obj/master.c", "adm/obj/master.lpc",
                     "single/master.c", "single/master.lpc",
                     "config.mmorpg", "config.neolith",
                 })
        {
            if (File.Exists(Path.Combine(dir,
                    rel.Replace('/', Path.DirectorySeparatorChar))))
                return true;
        }
        string etcDir = Path.Combine(dir, "adm", "etc");
        return Directory.Exists(etcDir) &&
               Directory.GetFiles(etcDir, "config.*").Length > 0;
    }

    /// <summary>讀設定 JSON。相對路徑以設定檔所在資料夾為基準解析，
    /// 所以一鍵包整個搬走仍有效。欄位：mudlibDirectory / configPath /
    /// autoStart（也接受 mudlib / config 別名）。</summary>
    public static bool TryLoadFile(string path, out ShellLaunchSettings settings,
        out string error)
    {
        settings = null;
        error = null;
        try
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "內容不是 JSON 物件";
                return false;
            }
            string mudlib = GetString(root, "mudlibDirectory") ?? GetString(root, "mudlib");
            string config = GetString(root, "configPath") ?? GetString(root, "config");
            bool autoStart = root.TryGetProperty("autoStart", out var a) &&
                             a.ValueKind == JsonValueKind.True;
            var s = new ShellLaunchSettings { AutoStart = autoStart };
            if (!string.IsNullOrWhiteSpace(mudlib))
                s.MudlibDirectory = ResolvePath(dir, mudlib.Trim());
            if (!string.IsNullOrWhiteSpace(config))
                s.ConfigPath = ResolvePath(dir, config.Trim());
            if (s.MudlibDirectory.Length == 0 && s.ConfigPath.Length > 0)
                s.MudlibDirectory = Path.GetDirectoryName(s.ConfigPath) ?? "";
            if (s.ConfigPath.Length == 0 && s.MudlibDirectory.Length > 0)
                s.ConfigPath = DiscoverConfig(s.MudlibDirectory) ??
                               Path.Combine(s.MudlibDirectory, "config.mmorpg");
            if (s.MudlibDirectory.Length == 0 && s.ConfigPath.Length == 0)
            {
                error = "沒有 mudlibDirectory / configPath 欄位";
                return false;
            }
            settings = s;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>寫設定 JSON。落在設定檔同資料夾樹下的路徑存相對路徑
    /// （一鍵包搬移不失效），其餘存絕對路徑。先寫暫存檔再搬移，
    /// 避免寫一半損壞。</summary>
    public static void Save(ShellLaunchSettings settings, string path)
    {
        string full = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(full) ?? ".";
        Directory.CreateDirectory(dir);
        var payload = new Dictionary<string, object>
        {
            ["mudlibDirectory"] = StorePath(dir, settings.MudlibDirectory),
            ["configPath"] = StorePath(dir, settings.ConfigPath),
            ["autoStart"] = settings.AutoStart,
        };
        string json = JsonSerializer.Serialize(payload,
            new JsonSerializerOptions { WriteIndented = true });
        string tmp = full + ".tmp";
        File.WriteAllText(tmp, json + "\n");
        File.Move(tmp, full, true);
    }

    /// <summary>啟動前白話驗證。回空清單 = 可以啟動。</summary>
    public static List<string> Validate(string mudlibDir, string configPath)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(mudlibDir))
            errors.Add("尚未選擇 mudlib 資料夾，請按「選擇…」指定 lib 所在資料夾。");
        else if (!Directory.Exists(mudlibDir.Trim()))
            errors.Add("mudlib 資料夾不存在：" + mudlibDir.Trim() +
                       "（是不是被移動或刪除了？請重新選擇）");
        if (string.IsNullOrWhiteSpace(configPath))
            errors.Add("尚未選擇 config 檔，請按「選擇…」指定這個 lib 的 config。");
        else if (!File.Exists(configPath.Trim()))
            errors.Add("config 檔不存在：" + configPath.Trim() +
                       "（請確認選的是這個 lib 的 config，例如 config.mmorpg 或 config.ini）");
        return errors;
    }

    /// <summary>從 config 推 www 入口 URL：有 websocket external port
    /// 時同 port 通常也 serve www（websocket http dir 形狀）。
    /// 推不出來回 null，GUI 就不顯示按鈕、不亂猜 port。
    /// 注意：LPC 內 mmorpg_listen 開的 port 不在 config 裡，
    /// 這種 lib 推不出來，屬誠實缺口。</summary>
    public static string FindWwwUrl(string configPath)
    {
        try
        {
            if (string.IsNullOrEmpty(configPath) || !File.Exists(configPath))
                return null;
            var config = Config.Load(configPath);
            foreach (var (kind, port, _) in config.ExternalPorts())
            {
                if (kind == "websocket" && port > 0)
                    return "http://127.0.0.1:" + port + "/";
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    static void AddMissingPathWarnings(ShellLaunchSettings s)
    {
        foreach (string error in Validate(s.MudlibDirectory, s.ConfigPath))
            s.Warnings.Add(error);
    }

    static string GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    static string ResolvePath(string baseDir, string path) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(baseDir, path));

    static string StorePath(string baseDir, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string full = Path.GetFullPath(path.Trim());
        string rel = Path.GetRelativePath(baseDir, full);
        // 同樹下存相對（搬包不失效）；跳出上層就存絕對。
        return rel.StartsWith("..") ? full : rel;
    }

    static string FullOrEmpty(string path) =>
        string.IsNullOrWhiteSpace(path) ? "" : Path.GetFullPath(path.Trim());
}

/// <summary>
/// 終端窗口的 log 緩衝：driver 執行緒 Append、UI 執行緒 DrainNew，
/// 執行緒安全。歷史只留最後 capacity 行（尾巴形狀），
/// 待顯示佇列同樣有上限，GUI 縮在托盤沒人看也不會無限長。
/// log 同步寫檔由 driver 本體負責（mudlib/log/debug.log），
/// 這層只管窗口顯示。
/// </summary>
public sealed class ShellLogBuffer
{
    readonly object _lock = new();
    readonly Queue<string> _history = new();
    readonly Queue<string> _pending = new();
    readonly int _capacity;

    public long TotalAppended { get; private set; }

    public ShellLogBuffer(int capacity = 2000)
    {
        _capacity = Math.Max(1, capacity);
    }

    public int Count
    {
        get { lock (_lock) return _history.Count; }
    }

    public void Append(string text)
    {
        if (text == null) return;
        lock (_lock)
        {
            foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
            {
                _history.Enqueue(line);
                while (_history.Count > _capacity) _history.Dequeue();
                _pending.Enqueue(line);
                while (_pending.Count > _capacity) _pending.Dequeue();
                TotalAppended++;
            }
        }
    }

    /// <summary>取出上次 Drain 之後的新行（UI 執行緒呼叫）。</summary>
    public List<string> DrainNew()
    {
        lock (_lock)
        {
            var lines = new List<string>(_pending);
            _pending.Clear();
            return lines;
        }
    }

    public string[] Snapshot()
    {
        lock (_lock) return _history.ToArray();
    }

    public void Clear()
    {
        lock (_lock)
        {
            _history.Clear();
            _pending.Clear();
        }
    }
}
