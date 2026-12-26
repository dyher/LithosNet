using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace NeolithSharp.Android;

/// <summary>繁中 UI（Fusion 新手形狀借鑒）：狀態/啟動/停止/重開、
/// 指定 mudlib 資料夾（SAF）、指定 config（掃描根目錄 config.*
/// 與 adm/etc/config.* 下拉選，或手動輸入相對路徑）、儲存權限、
/// 重新解壓內建 lib、新手提示、log 尾巴。mudlib 預設放手機
/// 儲存區 Documents/NeolithSharp/mudlib，可直接修改；
/// config 預設 config.mmorpg（舊行為），選擇會記住。</summary>
[Activity(Name = "com.neolithsharp.server.MainActivity", Label = "NeolithSharp Server",
    MainLauncher = true, Exported = true)]
public class MainActivity : Activity
{
    const int RequestPickFolder = 1001;
    TextView _status;
    TextView _pathLabel;
    TextView _configLabel;
    Spinner _configSpinner;
    EditText _configEdit;
    TextView _log;
    ScrollView _scroll;
    Handler _handler;
    Java.Lang.Runnable _ticker;
    List<string> _configOptions = new();
    string _configOptionsKey = "";
    bool _updatingSpinner;

    protected override void OnCreate(Bundle savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        layout.SetPadding(32, 32, 32, 32);

        var title = new TextView(this)
        {
            Text = "NeolithSharp Server",
            TextSize = 22,
        };
        layout.AddView(title);

        _status = new TextView(this) { TextSize = 16 };
        layout.AddView(_status);
        _pathLabel = new TextView(this) { TextSize = 13 };
        layout.AddView(_pathLabel);
        _configLabel = new TextView(this) { TextSize = 13 };
        layout.AddView(_configLabel);

        var row1 = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var start = new Button(this) { Text = "啟動伺服器" };
        start.Click += (s, e) => StartServiceIntent();
        var stop = new Button(this) { Text = "停止" };
        stop.Click += (s, e) =>
        {
            ServerHost.Stop();
            StopService(new Intent(this, typeof(ServerService)));
            Refresh();
        };
        var restart = new Button(this) { Text = "重開 driver" };
        restart.Click += (s, e) =>
        {
            StartServiceIntent();
            ServerHost.Restart(this);
            Refresh();
        };
        row1.AddView(start);
        row1.AddView(stop);
        row1.AddView(restart);
        layout.AddView(row1);

        var row2 = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var pick = new Button(this) { Text = "指定 mudlib 資料夾" };
        pick.Click += (s, e) =>
        {
            var intent = new Intent(Intent.ActionOpenDocumentTree);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission |
                            ActivityFlags.GrantWriteUriPermission |
                            ActivityFlags.GrantPersistableUriPermission);
            StartActivityForResult(intent, RequestPickFolder);
        };
        var resetPath = new Button(this) { Text = "改回預設資料夾" };
        resetPath.Click += (s, e) =>
        {
            ServerHost.SetCustomMudlibDir(this, "");
            _configOptionsKey = "";
            Refresh();
        };
        row2.AddView(pick);
        row2.AddView(resetPath);
        layout.AddView(row2);

        // config 選擇：下拉掃描結果 + 手動輸入相對路徑
        var configTitle = new TextView(this)
        {
            TextSize = 14,
            Text = "啟動 config（mudlib 內相對路徑）：",
        };
        layout.AddView(configTitle);
        var rowConfig = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _configSpinner = new Spinner(this);
        _configSpinner.ItemSelected += (s, e) =>
        {
            if (_updatingSpinner) return;
            if (e.Position < 0 || e.Position >= _configOptions.Count) return;
            string rel = _configOptions[e.Position];
            if (rel != ServerHost.SelectedConfigRel(this))
            {
                ServerHost.SetSelectedConfigRel(this, rel);
                _configEdit.Text = rel;
            }
            Refresh();
        };
        rowConfig.AddView(_configSpinner, new LinearLayout.LayoutParams(
            0, LinearLayout.LayoutParams.WrapContent, 1f));
        var rescan = new Button(this) { Text = "重新掃描" };
        rescan.Click += (s, e) =>
        {
            _configOptionsKey = "";
            Refresh();
            ServerHost.AppendLog("掃到的 config：" +
                (_configOptions.Count > 0
                    ? string.Join("、", _configOptions)
                    : "（無；預設 lib 尚未解壓時請先啟動一次或按重新解壓）"));
        };
        rowConfig.AddView(rescan);
        layout.AddView(rowConfig);

        var rowConfigEdit = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        _configEdit = new EditText(this)
        {
            TextSize = 14,
            Hint = "例如 config.ini 或 adm/etc/config.ES2",
            Text = ServerHost.SelectedConfigRel(this),
        };
        rowConfigEdit.AddView(_configEdit, new LinearLayout.LayoutParams(
            0, LinearLayout.LayoutParams.WrapContent, 1f));
        var applyConfig = new Button(this) { Text = "套用輸入的 config" };
        applyConfig.Click += (s, e) =>
        {
            if (ServerHost.SetSelectedConfigRel(this, _configEdit.Text))
                _configEdit.Text = ServerHost.SelectedConfigRel(this);
            Refresh();
        };
        rowConfigEdit.AddView(applyConfig);
        layout.AddView(rowConfigEdit);

        var row3 = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var perm = new Button(this) { Text = "儲存權限設定" };
        perm.Click += (s, e) =>
        {
            // Android 11+ 寫入 Documents/NeolithSharp 需所有檔案存取權
            try
            {
                var intent = new Intent(
                    global::Android.Provider.Settings.ActionManageAppAllFilesAccessPermission,
                    global::Android.Net.Uri.Parse("package:" + PackageName));
                StartActivity(intent);
            }
            catch (Exception ex)
            {
                ServerHost.AppendLog("開啟權限設定失敗：" + ex.Message);
            }
        };
        var reextract = new Button(this) { Text = "重新解壓內建 lib" };
        reextract.Click += (s, e) =>
        {
            if (ServerHost.Running)
            {
                ServerHost.AppendLog("請先停止伺服器再重新解壓 lib");
                return;
            }
            if (ServerHost.CustomMudlibDir(this) != "")
            {
                ServerHost.AppendLog(
                    "目前用指定資料夾，不解壓內建 lib（不會覆寫你的 lib）；" +
                    "要回內建 lib 請先「改回預設資料夾」");
                return;
            }
            ServerHost.ForceReextract();
            try { ServerHost.EnsureMudlib(this); }
            catch (Exception ex) { ServerHost.AppendLog("解壓失敗：" + ex.Message); }
            _configOptionsKey = "";
            Refresh();
        };
        row3.AddView(perm);
        row3.AddView(reextract);
        layout.AddView(row3);

        var hint = new TextView(this)
        {
            TextSize = 13,
            Text = "跑別的 lib：先「指定 mudlib 資料夾」選到 lib 本身" +
                   "（或其上層），再從 config 下拉選 adm/etc/config.* " +
                   "等檔案，按「啟動伺服器」。選定的 config 不存在會" +
                   "直接報錯並列出掃到的 config，不會偷偷改用別的。" +
                   "內建 RO lib 預設 config.mmorpg（login 16900 / " +
                   "char 16121 / map 15121，瀏覽器開 " +
                   "http://127.0.0.1:18080/ 可玩 www 版 hero/secret）。" +
                   "長期常駐請在系統設定把本 App 省電策略設「無限制」" +
                   "並允許自啟動。",
        };
        layout.AddView(hint);

        _log = new TextView(this) { TextSize = 12 };
        _log.SetTypeface(global::Android.Graphics.Typeface.Monospace,
            global::Android.Graphics.TypefaceStyle.Normal);
        _scroll = new ScrollView(this);
        _scroll.AddView(_log);
        layout.AddView(_scroll, new LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MatchParent, 0, 1f));

        SetContentView(layout);
        ServerHost.LogChanged += OnLogChanged;

        // 狀態每秒刷新（port/連線數/運行時間）
        _handler = new Handler(Looper.MainLooper);
        _ticker = new Java.Lang.Runnable(() =>
        {
            Refresh();
            _handler.PostDelayed(_ticker, 1000);
        });
        _handler.PostDelayed(_ticker, 1000);
        Refresh();
    }

    void StartServiceIntent()
    {
        var intent = new Intent(this, typeof(ServerService));
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            StartForegroundService(intent);
        else
            StartService(intent);
        Refresh();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != RequestPickFolder || resultCode != Result.Ok ||
            data?.Data == null)
            return;
        var uri = data.Data;
        try
        {
            ContentResolver.TakePersistableUriPermission(uri,
                ActivityFlags.GrantReadUriPermission |
                ActivityFlags.GrantWriteUriPermission);
        }
        catch { }
        string path = ServerHost.TreeUriToPath(uri);
        if (path == null)
        {
            ServerHost.AppendLog(
                "指定資料夾無法轉成真實路徑（SD 卡等非主儲存區尚未支援），" +
                "請選手機儲存區內的資料夾");
            return;
        }
        ServerHost.SetCustomMudlibDir(this, path);
        _configOptionsKey = "";
        Refresh();
        ServerHost.AppendLog("下次啟動/重開時使用指定資料夾；掃到的 config：" +
            (_configOptions.Count > 0
                ? string.Join("、", _configOptions)
                : "（無，請確認選的是 mudlib 本身或其上層）"));
    }

    protected override void OnDestroy()
    {
        ServerHost.LogChanged -= OnLogChanged;
        _handler?.RemoveCallbacks(_ticker);
        base.OnDestroy();
    }

    void OnLogChanged() => RunOnUiThread(Refresh);

    void RefreshConfigSpinner(string mudlibDir)
    {
        var options = ServerHost.ScanConfigs(mudlibDir);
        string selected = ServerHost.SelectedConfigRel(this);
        // 選定的 config 即使掃不到（手動輸入/換了 lib）也列進來，
        // 讓使用者看見目前選擇；啟動時不存在會明確報錯。
        if (!options.Contains(selected)) options.Add(selected);
        string key = mudlibDir + "|" + string.Join("|", options) + "|" + selected;
        if (key == _configOptionsKey) return;
        _configOptionsKey = key;
        _configOptions = options;
        _updatingSpinner = true;
        try
        {
            var adapter = new ArrayAdapter<string>(this,
                global::Android.Resource.Layout.SimpleSpinnerItem, options);
            adapter.SetDropDownViewResource(
                global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
            _configSpinner.Adapter = adapter;
            int idx = options.IndexOf(selected);
            if (idx >= 0) _configSpinner.SetSelection(idx);
        }
        finally { _updatingSpinner = false; }
    }

    void Refresh()
    {
        _status.Text = "狀態：" + ServerHost.StatusText;
        string custom = ServerHost.CustomMudlibDir(this);
        string mudlibDir = ServerHost.PreviewMudlibDir(this);
        bool mudlibExists = Directory.Exists(mudlibDir);
        _pathLabel.Text = "mudlib：" + mudlibDir +
            (custom != "" ? "（指定資料夾）"
             : mudlibExists ? "（預設）"
             : "（預設，啟動時建立並解壓內建 lib）");
        string rel = ServerHost.SelectedConfigRel(this);
        string configFull = Path.Combine(mudlibDir,
            rel.Replace('/', Path.DirectorySeparatorChar));
        _configLabel.Text = "config：" + rel +
            (File.Exists(configFull) ? "（存在）"
             : mudlibExists ? "（⚠ 不存在，啟動會報錯）"
             : "（lib 尚未建立）") +
            (ServerHost.Running && ServerHost.ActiveConfigPath != ""
                ? "\n執行中 config：" + ServerHost.ActiveConfigPath : "");
        RefreshConfigSpinner(mudlibDir);
        _log.Text = ServerHost.LogText;
        _scroll.Post(() => _scroll.FullScroll(FocusSearchDirection.Down));
    }
}
