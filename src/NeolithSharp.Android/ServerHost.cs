using System.IO.Compression;
using Android.Content;
using NeolithSharp.Driver;
using NeolithSharp.Driver.Efuns;

namespace NeolithSharp.Android;

/// <summary>
/// Shared server state between the activity UI and the foreground
/// service: mudlib location/extraction, config selection, driver
/// thread lifecycle, log buffer, status snapshot.
///
/// mudlib 位置（手機開服可直接改 lib 的形狀）：
///   1. 使用者以 SAF 指定的資料夾（SharedPreferences 記住，
///      tree uri 轉真實路徑；非主儲存區轉換失敗時誠實報錯）。
///      指定資料夾本身即 mudlib、或其下有 mudlib/ 子目錄皆可，
///      判斷看有沒有 config.*（根目錄或 adm/etc/）或
///      adm/obj/master。指定資料夾永遠不被內建 lib 解壓覆寫。
///   2. 手機儲存區 Documents/NeolithSharp/mudlib（首次啟動
///      自動建立並解壓內建 lib；Android 11+ 需「所有檔案
///      存取權」才寫得進去，UI 有開權限設定按鈕）
///   3. App 專屬外部目錄 Android/data/&lt;pkg&gt;/files/
///      NeolithSharp/mudlib（免權限、檔案管理員看得到）
///   4. App 內部目錄（最後退路）
/// 內建 lib 更新（stamp 變化）時重新解壓，mudlib/data 存檔
/// 保留；使用者改過的 lib 檔案會被覆寫（log 明說，改前請
/// 備份或用指定資料夾）。
///
/// config 選擇：mudlib 內的相對路徑（SharedPreferences 記住，
/// 預設 config.mmorpg 相容舊行為）。UI 掃描根目錄與 adm/etc/ 的 config.* 與 *.ini 列出可選，也可手動輸入相對路徑（例如
/// adm/etc/config.ES2）。選定的 config 不存在時啟動直接報錯
/// 並列出掃到的 config，不靜默 fallback 到別的 lib/config。
/// </summary>
public static class ServerHost
{
    public const string DefaultConfigRel = "config.mmorpg";

    public static bool Running { get; private set; }
    public static string MudlibPath { get; private set; } = "";
    /// <summary>最近一次實際啟動用的 config 完整路徑（未啟動為空）。</summary>
    public static string ActiveConfigPath { get; private set; } = "";
    public static DateTime StartedAt { get; private set; }
    public static event Action LogChanged;

    static readonly List<string> _log = new();
    static Thread _thread;
    static bool _forceReextract;

    public static string LogText
    {
        get { lock (_log) return string.Join("\n", _log); }
    }

    public static string StatusText
    {
        get
        {
            if (!Running) return "已停止";
            string ports = string.Join("/", TransportEfuns.ListeningPorts);
            if (ports == "") ports = "啟動中…";
            var up = DateTime.Now - StartedAt;
            return $"執行中 — port {ports}，連線 {TransportEfuns.ConnectionCount}，" +
                   $"已運行 {up:hh\\:mm\\:ss}";
        }
    }

    public static void AppendLog(string line)
    {
        lock (_log)
        {
            _log.Add(line);
            if (_log.Count > 400) _log.RemoveRange(0, _log.Count - 400);
        }
        LogChanged?.Invoke();
    }

    static ISharedPreferences Prefs(Context context) =>
        context.GetSharedPreferences("neolith", FileCreationMode.Private);

    public static string CustomMudlibDir(Context context) =>
        Prefs(context).GetString("mudlib_dir", "") ?? "";

    public static void SetCustomMudlibDir(Context context, string path)
    {
        Prefs(context).Edit().PutString("mudlib_dir", path ?? "").Commit();
        AppendLog(string.IsNullOrEmpty(path)
            ? "mudlib 資料夾改回預設（儲存區 NeolithSharp）"
            : "mudlib 資料夾指定為：" + path);
        LogChanged?.Invoke();
    }

    /// <summary>選定的 config（mudlib 內相對路徑，正斜線）。</summary>
    public static string SelectedConfigRel(Context context)
    {
        string rel = Prefs(context).GetString("config_rel", "") ?? "";
        return rel == "" ? DefaultConfigRel : rel;
    }

    /// <summary>正規化使用者輸入的 config 相對路徑；不合法回 null。
    /// 只接受 mudlib 內的相對路徑（拒絕絕對路徑與 .. 跳出）。</summary>
    public static string NormalizeConfigRel(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        string rel = input.Trim().Replace('\\', '/').TrimStart('/');
        if (rel == "" || rel.Contains(":")) return null;
        foreach (string seg in rel.Split('/'))
            if (seg == ".." || seg == "") return null;
        return rel;
    }

    public static bool SetSelectedConfigRel(Context context, string input)
    {
        string rel = NormalizeConfigRel(input);
        if (rel == null)
        {
            AppendLog("config 路徑不合法（請輸入 mudlib 內的相對路徑，" +
                      "例如 config.ini、config.mmorpg 或 adm/etc/config.ES2）：" + input);
            return false;
        }
        Prefs(context).Edit().PutString("config_rel", rel).Commit();
        AppendLog("config 指定為：" + rel + "（下次啟動/重開生效）");
        LogChanged?.Invoke();
        return true;
    }

    /// <summary>掃描 mudlib 內的 config 候選：根目錄與 adm/etc/ 的
    /// config.*（含名為 config 的檔案）與 *.ini（例如人在江湖的
    /// 根目錄 config.ini），回相對路徑清單。config.mmorpg 排第一
    /// （舊預設）、config.ini 第二，其餘根目錄先、adm/etc 後，
    /// 各自字母序。排除明顯是原始碼/文件副檔名。</summary>
    public static List<string> ScanConfigs(string mudlibDir)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(mudlibDir) || !Directory.Exists(mudlibDir))
            return result;
        foreach (string sub in new[] { "", "adm/etc" })
        {
            string dir = sub == "" ? mudlibDir : Path.Combine(mudlibDir, "adm", "etc");
            if (!Directory.Exists(dir)) continue;
            var names = new List<string>();
            try
            {
                foreach (string file in Directory.GetFiles(dir))
                {
                    string name = Path.GetFileName(file);
                    string ext = Path.GetExtension(name).ToLowerInvariant();
                    bool isConfigName =
                        name.StartsWith("config", StringComparison.OrdinalIgnoreCase) &&
                        (name.Length == 6 || name[6] == '.');
                    if (!isConfigName && ext != ".ini") continue;
                    if (ext == ".h" || ext == ".c" || ext == ".lpc" ||
                        ext == ".o" || ext == ".md")
                        continue;
                    names.Add(sub == "" ? name : sub + "/" + name);
                }
            }
            catch { }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            result.AddRange(names);
        }
        result.Remove(DefaultConfigRel);
        result.Remove("config.ini");
        int at = 0;
        if (File.Exists(Path.Combine(mudlibDir, DefaultConfigRel)))
            result.Insert(at++, DefaultConfigRel);
        if (File.Exists(Path.Combine(mudlibDir, "config.ini")))
            result.Insert(at, "config.ini");
        return result;
    }

    static bool LooksLikeMudlib(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
        if (ScanConfigs(dir).Count > 0) return true;
        return File.Exists(Path.Combine(dir, "adm", "obj", "master.c")) ||
               File.Exists(Path.Combine(dir, "adm", "obj", "master.lpc"));
    }

    /// <summary>SAF tree uri -> 真實路徑（主儲存區 primary: 形狀；
    /// SD 卡等非 primary 回 null，呼叫端誠實報錯不亂猜）。</summary>
    public static string TreeUriToPath(global::Android.Net.Uri uri)
    {
        try
        {
            string docId = global::Android.Provider.DocumentsContract
                .GetTreeDocumentId(uri);
            if (docId == null) return null;
            if (docId.StartsWith("primary:"))
                return Path.Combine("/storage/emulated/0",
                    docId.Substring("primary:".Length));
            return null;
        }
        catch { return null; }
    }

    static bool TryWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".neolith-write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>預設（非指定）mudlib 的父目錄：儲存區優先，
    /// 無權限逐級退到 App 目錄。</summary>
    static string ResolveDefaultRoot(Context context)
    {
        try
        {
            var docs = global::Android.OS.Environment
                .GetExternalStoragePublicDirectory(
                    global::Android.OS.Environment.DirectoryDocuments);
            if (docs != null)
            {
                string pub = Path.Combine(docs.AbsolutePath, "NeolithSharp");
                if (TryWritable(pub)) return pub;
            }
        }
        catch { }
        try
        {
            var ext = context.GetExternalFilesDir(null);
            if (ext != null)
            {
                string appExt = Path.Combine(ext.AbsolutePath, "NeolithSharp");
                if (TryWritable(appExt)) return appExt;
            }
        }
        catch { }
        return Path.Combine(context.FilesDir.AbsolutePath, "neolith");
    }

    /// <summary>目前會用的 mudlib 目錄（不解壓、不建立）：
    /// 指定資料夾本身是 mudlib 就用它、其下 mudlib/ 是就用子目錄、
    /// 都不像也回指定資料夾本身（啟動時明確報錯，不亂猜）；
    /// 未指定回預設位置（可能尚未解壓建立）。</summary>
    public static string PreviewMudlibDir(Context context)
    {
        string custom = CustomMudlibDir(context);
        if (custom != "")
        {
            if (LooksLikeMudlib(custom)) return custom;
            string sub = Path.Combine(custom, "mudlib");
            if (LooksLikeMudlib(sub)) return sub;
            return custom;
        }
        if (MudlibPath != "") return MudlibPath;
        // 不為了顯示就寫 probe 檔：已存在的預設位置直接用，
        // 都不存在時回儲存區目標路徑（啟動時才建立/解壓）。
        try
        {
            var docs = global::Android.OS.Environment
                .GetExternalStoragePublicDirectory(
                    global::Android.OS.Environment.DirectoryDocuments);
            if (docs != null)
            {
                string pub = Path.Combine(docs.AbsolutePath, "NeolithSharp", "mudlib");
                if (Directory.Exists(pub)) return pub;
            }
        }
        catch { }
        try
        {
            var ext = context.GetExternalFilesDir(null);
            if (ext != null)
            {
                string appExt = Path.Combine(ext.AbsolutePath, "NeolithSharp", "mudlib");
                if (Directory.Exists(appExt)) return appExt;
            }
        }
        catch { }
        try
        {
            var docs = global::Android.OS.Environment
                .GetExternalStoragePublicDirectory(
                    global::Android.OS.Environment.DirectoryDocuments);
            if (docs != null)
                return Path.Combine(docs.AbsolutePath, "NeolithSharp", "mudlib");
        }
        catch { }
        return Path.Combine(context.FilesDir.AbsolutePath, "neolith", "mudlib");
    }

    public static void ForceReextract() => _forceReextract = true;

    /// <summary>確保 mudlib 就緒並回其路徑。指定資料夾時只驗證
    /// 存在、絕不解壓覆寫；預設位置才解壓內建 lib。
    /// 失敗丟例外，呼叫端 log 後中止啟動。</summary>
    public static string EnsureMudlib(Context context)
    {
        string custom = CustomMudlibDir(context);
        if (custom != "")
        {
            _forceReextract = false;
            string mudlib = PreviewMudlibDir(context);
            if (!Directory.Exists(mudlib))
                throw new DirectoryNotFoundException(
                    "指定的 mudlib 資料夾不存在：" + mudlib);
            MudlibPath = mudlib;
            AppendLog("mudlib 位置（指定資料夾，不解壓覆寫）：" + mudlib);
            return mudlib;
        }

        string root = ResolveDefaultRoot(context);
        string mudlibDir = Path.Combine(root, "mudlib");
        string stampPath = Path.Combine(root, "mudlib.stamp");
        using var asset = context.Assets.Open("mudlib.zip");
        using var ms = new MemoryStream();
        asset.CopyTo(ms);
        string stamp = ms.Length.ToString();
        bool needExtract = _forceReextract ||
            !Directory.Exists(mudlibDir) ||
            !File.Exists(Path.Combine(mudlibDir, DefaultConfigRel)) ||
            !File.Exists(stampPath) || File.ReadAllText(stampPath) != stamp;
        _forceReextract = false;
        if (needExtract)
        {
            AppendLog("解壓內建 mudlib（" + ms.Length + " bytes）到 " +
                      mudlibDir + "（data 存檔保留，改過的 lib 檔案會被覆寫）…");
            string dataDir = Path.Combine(mudlibDir, "data");
            string backup = Path.Combine(root, "data-backup");
            if (Directory.Exists(dataDir))
            {
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
                Directory.Move(dataDir, backup);
            }
            if (Directory.Exists(mudlibDir)) Directory.Delete(mudlibDir, true);
            Directory.CreateDirectory(mudlibDir);
            ms.Position = 0;
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
                zip.ExtractToDirectory(mudlibDir);
            if (Directory.Exists(backup))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dataDir));
                if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true);
                Directory.Move(backup, dataDir);
            }
            Directory.CreateDirectory(root);
            File.WriteAllText(stampPath, stamp);
        }
        MudlibPath = mudlibDir;
        AppendLog("mudlib 位置：" + mudlibDir +
                  "（可直接用檔案管理員/編輯器修改，改完重開生效）");
        return mudlibDir;
    }

    /// <summary>啟動 driver。config 不存在等問題明確 log 並回
    /// false（不 fallback 到其他 config/lib）。</summary>
    public static bool Start(Context context)
    {
        if (Running) return true;
        string mudlib, config;
        try
        {
            mudlib = EnsureMudlib(context);
            string rel = SelectedConfigRel(context);
            config = Path.GetFullPath(Path.Combine(mudlib,
                rel.Replace('/', Path.DirectorySeparatorChar)));
            string mudlibFull = Path.GetFullPath(mudlib);
            if (!config.StartsWith(mudlibFull + Path.DirectorySeparatorChar,
                    StringComparison.Ordinal))
            {
                AppendLog("啟動中止：config 路徑跳出 mudlib 目錄：" + rel);
                return false;
            }
            if (!File.Exists(config))
            {
                var found = ScanConfigs(mudlib);
                AppendLog("啟動中止：找不到選定的 config「" + rel + "」（" +
                          config + "）。此 mudlib 掃到的 config：" +
                          (found.Count > 0 ? string.Join("、", found)
                                            : "（無，請確認資料夾選對）") +
                          "。請在上方改選 config 再啟動，不會自動改用其他 config。");
                return false;
            }
        }
        catch (Exception e)
        {
            AppendLog("啟動中止：" + e.Message);
            return false;
        }
        DriverMain.LogSink = AppendLog;
        Console.SetError(new LogWriter());
        Running = true;
        StartedAt = DateTime.Now;
        ActiveConfigPath = config;
        _thread = new Thread(() =>
        {
            try
            {
                int rc = DriverMain.Run(new[] { "-f", config });
                AppendLog("driver 已結束 rc=" + rc);
            }
            catch (Exception e)
            {
                AppendLog("driver fatal: " + e);
            }
            Running = false;
            LogChanged?.Invoke();
        }, 64 * 1024 * 1024);
        _thread.Start();
        AppendLog("啟動 driver，config：" + config);
        LogChanged?.Invoke();
        return true;
    }

    public static void Stop()
    {
        if (!Running) return;
        AppendLog("停止中…");
        DriverMain.RequestShutdown();
    }

    /// <summary>重開 driver：停止後等執行緒結束再啟動（吃最新
    /// 指定的資料夾/config）。</summary>
    public static void Restart(Context context)
    {
        if (!Running) { Start(context); return; }
        AppendLog("重開 driver…");
        var old = _thread;
        Stop();
        new Thread(() =>
        {
            old?.Join(TimeSpan.FromSeconds(30));
            Start(context);
        }).Start();
    }

    sealed class LogWriter : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void WriteLine(string value) => AppendLog(value ?? "");
        public override void Write(string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) AppendLog(value.TrimEnd());
        }
    }
}
