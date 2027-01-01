using System.Diagnostics;
using NeolithSharp.Driver;
using NeolithSharp.Driver.Efuns;

// NeolithSharp 桌面 GUI（Windows 優先，「小地球」托盤形狀）：
// 第一次打開選 lib 資料夾＋config、之後記住設定不用批次檔
// （一鍵包在執行檔旁放 lithosnet-gui.json preset 可跳過首次
// 設定、甚至 autoStart）；終端 log 嵌在小窗口即時捲動；縮到
// 系統匣小地球，右鍵開啟窗口/重新啟動/停止/停止並結束；
// 軟體內換 lib/config 後按重開生效。設定解析/持久化/驗證/
// log 緩衝都在 Core 的 ShellLaunch 邏輯層（跨平台可測，
// console host --selftest-shell），本檔只是 WinForms 殼。
// driver 在同 process 背景執行緒跑（同 Android 形狀），停止走
// DriverMain.RequestShutdown() 乾淨關機；重開 = 停止後等執行緒
// 結束再以目前窗口內的設定啟動。Linux 無 WinForms：用 console
// host + 本文件形狀，托盤需另接 toolkit（誠實缺口，未實機驗證）。
namespace NeolithSharp.Gui;

static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

sealed class MainForm : Form
{
    readonly TextBox _mudlibBox = new();
    readonly TextBox _configBox = new();
    readonly TextBox _logBox = new();
    readonly Label _statusLabel = new();
    readonly Label _hintLabel = new();
    readonly Button _startBtn = new() { Text = "啟動伺服器" };
    readonly Button _stopBtn = new() { Text = "停止" };
    readonly Button _restartBtn = new() { Text = "重開 driver" };
    readonly Button _wwwBtn = new() { Text = "開啟 www 入口" };
    readonly NotifyIcon _tray = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    readonly ShellLogBuffer _logBuffer = new(2000);
    ToolStripMenuItem _trayRestartItem;
    ToolStripMenuItem _trayStopItem;
    ToolStripMenuItem _trayWwwItem;
    ShellLaunchSettings _settings;
    Thread _driverThread;
    DateTime _startedAt;
    string _runningMudlib = "";
    string _runningConfig = "";
    string _wwwUrl;
    bool _restartPending;
    bool _reallyExit;

    static string AppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LithosNet");

    public MainForm()
    {
        Text = "NeolithSharp Server";
        Width = 860;
        Height = 640;
        MinimumSize = new Size(640, 460);

        // 設定解析：preset（一鍵包）→ 記住的選擇 → 自動偵測 → 預設。
        _settings = ShellLaunch.Resolve(
            AppContext.BaseDirectory, Directory.GetCurrentDirectory(), AppDataDir);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildServerTab());
        tabs.TabPages.Add(BuildKnobsTab());
        Controls.Add(tabs);

        _mudlibBox.Text = _settings.MudlibDirectory;
        _configBox.Text = _settings.ConfigPath;
        _mudlibBox.TextChanged += (s, e) => RefreshStatus();
        _configBox.TextChanged += (s, e) => RefreshStatus();

        // 系統托盤（小地球）：關閉/最小化收進托盤，右鍵選單
        // 開啟窗口（終端）/重新啟動/停止/www 入口/停止並結束，
        // 雙擊圖示開窗口。選單開啟時依運行狀態啟用/停用項目。
        Icon = LoadAppIcon();
        _tray.Icon = Icon;
        _tray.Text = "NeolithSharp Server（已停止）";
        _tray.Visible = true;
        var menu = new ContextMenuStrip();
        menu.Items.Add("開啟窗口（終端）", null, (s, e) => ShowFromTray());
        _trayRestartItem = new ToolStripMenuItem("重新啟動", null,
            (s, e) => RestartDriver());
        _trayStopItem = new ToolStripMenuItem("停止伺服器", null,
            (s, e) => StopDriver());
        _trayWwwItem = new ToolStripMenuItem("開啟 www 入口", null,
            (s, e) => OpenWww());
        menu.Items.Add(_trayRestartItem);
        menu.Items.Add(_trayStopItem);
        menu.Items.Add(_trayWwwItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("停止並結束", null, (s, e) => ExitApp());
        menu.Opening += (s, e) =>
        {
            _trayStopItem.Enabled = DriverRunning;
            _trayWwwItem.Enabled = DriverRunning && _wwwUrl != null;
            _trayRestartItem.Text = DriverRunning ? "重新啟動" : "啟動伺服器";
        };
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (s, e) => ShowFromTray();

        Resize += (s, e) =>
        {
            if (WindowState == FormWindowState.Minimized)
            {
                Hide();
                _tray.ShowBalloonTip(2000, "NeolithSharp",
                    "伺服器在背景繼續執行，點托盤圖示可開啟窗口。",
                    ToolTipIcon.Info);
            }
        };
        FormClosing += (s, e) =>
        {
            if (!_reallyExit)
            {
                e.Cancel = true;
                Hide();
            }
        };

        _timer.Tick += (s, e) =>
        {
            DrainLog();
            RefreshStatus();
        };
        _timer.Start();
        DriverMain.LogSink = line => _logBuffer.Append(line);

        AppendLog("[gui] 設定來源：" + DescribeSource(_settings.Source) +
                  "，mudlib=" + _settings.MudlibDirectory +
                  "，config=" + _settings.ConfigPath);
        foreach (string warning in _settings.Warnings)
            AppendLog("[gui] 注意：" + warning);
        RefreshStatus();

        if (_settings.AutoStart)
        {
            var errors = ShellLaunch.Validate(_mudlibBox.Text, _configBox.Text);
            if (errors.Count == 0) StartDriver();
            else AppendLog("[gui] preset 要求自動啟動，但設定有問題：" +
                           string.Join("；", errors));
        }
    }

    static string DescribeSource(ShellSettingsSource source) => source switch
    {
        ShellSettingsSource.Preset => "一鍵包 preset（lithosnet-gui.json）",
        ShellSettingsSource.Remembered => "記住的上次選擇",
        ShellSettingsSource.Discovered => "自動偵測",
        _ => "預設值（請選擇 mudlib 與 config）",
    };

    TabPage BuildServerTab()
    {
        var page = new TabPage("伺服器");
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 6,
            Padding = new Padding(10),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));

        layout.Controls.Add(new Label { Text = "mudlib 資料夾", AutoSize = true }, 0, 0);
        _mudlibBox.Dock = DockStyle.Fill;
        layout.Controls.Add(_mudlibBox, 1, 0);
        var pickMudlib = new Button { Text = "選擇…" };
        pickMudlib.Click += (s, e) =>
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "選擇 mudlib 資料夾",
                SelectedPath = Directory.Exists(_mudlibBox.Text)
                    ? _mudlibBox.Text : "",
            };
            if (dlg.ShowDialog() == DialogResult.OK)
            {
                _mudlibBox.Text = dlg.SelectedPath;
                string cfg = ShellLaunch.DiscoverConfig(dlg.SelectedPath);
                if (cfg != null) _configBox.Text = cfg;
                SaveSettings();
            }
        };
        layout.Controls.Add(pickMudlib, 2, 0);

        layout.Controls.Add(new Label { Text = "config 檔", AutoSize = true }, 0, 1);
        _configBox.Dock = DockStyle.Fill;
        layout.Controls.Add(_configBox, 1, 1);
        var pickConfig = new Button { Text = "選擇…" };
        pickConfig.Click += (s, e) =>
        {
            using var dlg = new OpenFileDialog
            {
                Title = "選擇 config 檔",
                Filter = "config 檔|config.*|所有檔案|*.*",
                InitialDirectory = Directory.Exists(_mudlibBox.Text)
                    ? _mudlibBox.Text : "",
            };
            if (dlg.ShowDialog() == DialogResult.OK)
            {
                _configBox.Text = dlg.FileName;
                SaveSettings();
            }
        };
        layout.Controls.Add(pickConfig, 2, 1);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill };
        _startBtn.Click += (s, e) => StartDriver();
        _stopBtn.Click += (s, e) => StopDriver();
        _restartBtn.Click += (s, e) => RestartDriver();
        _wwwBtn.Click += (s, e) => OpenWww();
        var trayBtn = new Button { Text = "縮小到托盤" };
        trayBtn.Click += (s, e) => WindowState = FormWindowState.Minimized;
        var clearLogBtn = new Button { Text = "清屏" };
        clearLogBtn.Click += (s, e) =>
        {
            _logBuffer.Clear();
            _logBox.Clear();
        };
        var copyLogBtn = new Button { Text = "複製 log" };
        copyLogBtn.Click += (s, e) =>
        {
            if (_logBox.TextLength > 0) Clipboard.SetText(_logBox.Text);
        };
        var openLogBtn = new Button { Text = "開啟 log 檔" };
        openLogBtn.Click += (s, e) => OpenLogFile();
        buttons.Controls.AddRange(new Control[]
        {
            _startBtn, _stopBtn, _restartBtn, _wwwBtn, trayBtn,
            clearLogBtn, copyLogBtn, openLogBtn,
        });
        layout.Controls.Add(buttons, 1, 2);
        layout.SetColumnSpan(buttons, 2);

        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.Font = new Font(Font, FontStyle.Bold);
        layout.Controls.Add(_statusLabel, 0, 3);
        layout.SetColumnSpan(_statusLabel, 3);

        _hintLabel.Dock = DockStyle.Fill;
        _hintLabel.ForeColor = Color.Firebrick;
        layout.Controls.Add(_hintLabel, 0, 4);
        layout.SetColumnSpan(_hintLabel, 3);

        _logBox.Multiline = true;
        _logBox.ReadOnly = true;
        _logBox.ScrollBars = ScrollBars.Vertical;
        _logBox.Font = new Font("Consolas", 9);
        _logBox.Dock = DockStyle.Fill;
        layout.Controls.Add(_logBox, 0, 5);
        layout.SetColumnSpan(_logBox, 3);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.Controls.Add(layout);
        return page;
    }

    // Fusion 新手形狀：旋鈕一覽（名稱/預設值/說明/所在檔案），
    // 雙擊列或按按鈕以系統預設編輯器開啟檔案。改值優先寫
    // mudlib/conf/import/battle_conf.txt 差分檔，重開生效。
    TabPage BuildKnobsTab()
    {
        var page = new TabPage("新手旋鈕");
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        };
        grid.Columns.Add("knob", "旋鈕");
        grid.Columns.Add("default", "預設值");
        grid.Columns.Add("desc", "說明");
        grid.Columns.Add("file", "所在檔案（雙擊開啟）");
        string[][] rows =
        {
            new[] { "base_exp_rate", "100", "經驗倍率（100 = 1 倍）", "adm/battle_config.lpc" },
            new[] { "job_exp_rate", "100", "職業經驗倍率（100 = 1 倍）", "adm/battle_config.lpc" },
            new[] { "drop_rate", "100", "掉落倍率（100 = 1 倍）", "adm/battle_config.lpc" },
            new[] { "death_exp_loss_pct", "1", "死亡經驗懲罰（%）", "adm/battle_config.lpc" },
            new[] { "vending_tax", "200", "露天商店稅（萬分比，200 = 2%）", "adm/battle_config.lpc" },
            new[] { "auction_fee / auction_tax", "100 / 500", "拍賣上架費 / 成交稅（萬分比）", "adm/battle_config.lpc" },
            new[] { "woe_enabled", "1", "城戰開關與時段（woe_day/woe_start_hour）", "adm/battle_config.lpc" },
            new[] { "監聽 port", "16900/16121/15121", "login/char/map port 與 mudlib 路徑", "config.mmorpg" },
            new[] { "協定/packetver", "demo / 20211103", "真 RO client 協定與封包版本", "adm/protocols.lpc" },
            new[] { "運維差分檔", "（不啟用）", "複製 sample 改名，只寫要改的旋鈕", "conf/import/battle_conf_sample.txt" },
            new[] { "範例 NPC/物品/地圖", "—", "複製改名即用的最小範例", "examples/" },
        };
        foreach (var r in rows) grid.Rows.Add(r);
        grid.CellDoubleClick += (s, e) =>
        {
            if (e.RowIndex < 0) return;
            string rel = grid.Rows[e.RowIndex].Cells[3].Value?.ToString() ?? "";
            OpenMudlibPath(rel);
        };
        var hint = new Label
        {
            Dock = DockStyle.Top,
            Height = 44,
            Text = "改旋鈕優先寫 conf/import/battle_conf.txt 差分檔（複製 sample 改名），" +
                   "或直接改所在檔案；改完按「重開 driver」生效。執行期可用 GM 指令 @battle 暫時覆寫。",
        };
        page.Controls.Add(grid);
        page.Controls.Add(hint);
        return page;
    }

    void OpenMudlibPath(string rel)
    {
        string path = Path.Combine(_mudlibBox.Text, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            MessageBox.Show("找不到：" + path + "\n請先在「伺服器」分頁選好 mudlib 資料夾。",
                "NeolithSharp", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("開啟失敗：" + ex.Message, "NeolithSharp",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // 把窗口目前的 lib/config 記住：preset 模式寫回 preset 本身
    // （一鍵包搬移不失效），其餘寫使用者設定目錄。preset 唯讀
    // （例如放在唯讀位置）時退到使用者設定目錄並在終端明說。
    void SaveSettings()
    {
        _settings.MudlibDirectory = _mudlibBox.Text.Trim();
        _settings.ConfigPath = _configBox.Text.Trim();
        string target = _settings.SettingsFilePath;
        if (string.IsNullOrEmpty(target))
            target = Path.Combine(AppDataDir, ShellLaunch.RememberedFileName);
        try
        {
            ShellLaunch.Save(_settings, target);
            _settings.SettingsFilePath = target;
        }
        catch (Exception ex)
        {
            string fallback = Path.Combine(AppDataDir,
                ShellLaunch.RememberedFileName);
            try
            {
                ShellLaunch.Save(_settings, fallback);
                _settings.SettingsFilePath = fallback;
                AppendLog("[gui] 設定寫不進 " + target + "（" + ex.Message +
                          "），改記在 " + fallback);
            }
            catch (Exception ex2)
            {
                AppendLog("[gui] 設定儲存失敗：" + ex2.Message);
            }
        }
    }

    bool DriverRunning => _driverThread != null && _driverThread.IsAlive;

    bool SettingsChanged =>
        DriverRunning &&
        (!string.Equals(_mudlibBox.Text.Trim(), _runningMudlib,
             StringComparison.OrdinalIgnoreCase) ||
         !string.Equals(_configBox.Text.Trim(), _runningConfig,
             StringComparison.OrdinalIgnoreCase));

    void StartDriver()
    {
        if (DriverRunning) return;
        string mudlib = _mudlibBox.Text.Trim();
        string config = _configBox.Text.Trim();
        var errors = ShellLaunch.Validate(mudlib, config);
        if (errors.Count > 0)
        {
            _hintLabel.Text = string.Join("；", errors);
            MessageBox.Show(string.Join("\n", errors),
                "NeolithSharp", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _hintLabel.Text = "";
        SaveSettings();
        _runningMudlib = mudlib;
        _runningConfig = config;
        _wwwUrl = ShellLaunch.FindWwwUrl(config);
        AppendLog("[gui] 啟動 driver，config=" + config);
        _startedAt = DateTime.Now;
        _driverThread = new Thread(() =>
        {
            try
            {
                int rc = DriverMain.Run(new[] { "-f", config });
                AppendLog("[gui] driver 已結束 rc=" + rc);
            }
            catch (Exception ex)
            {
                AppendLog("[gui] driver fatal: " + ex);
            }
            try
            {
                BeginInvoke(() =>
                {
                    RefreshStatus();
                    if (_restartPending)
                    {
                        _restartPending = false;
                        // 以窗口目前的設定重開（換 lib/config 在此生效）。
                        StartDriver();
                    }
                });
            }
            catch { /* 視窗已結束 */ }
        }, 64 * 1024 * 1024)
        { IsBackground = true, Name = "neolith-driver" };
        _driverThread.Start();
        RefreshStatus();
    }

    void StopDriver()
    {
        if (!DriverRunning) return;
        AppendLog("[gui] 停止 driver…");
        DriverMain.RequestShutdown();
    }

    void RestartDriver()
    {
        if (!DriverRunning) { StartDriver(); return; }
        if (SettingsChanged)
            AppendLog("[gui] 設定已變更，停止後以新 lib/config 重開。");
        _restartPending = true;
        StopDriver();
    }

    // 停止並結束：先乾淨停止 driver、等執行緒結束（上限 5 秒，
    // 逾時照樣結束並在終端留話），port 才確實釋放。
    void ExitApp()
    {
        _reallyExit = true;
        SaveSettings();
        if (DriverRunning)
        {
            StopDriver();
            if (!_driverThread.Join(5000))
                AppendLog("[gui] driver 停止逾時，直接結束。");
        }
        _tray.Visible = false;
        Close();
    }

    void OpenWww()
    {
        if (_wwwUrl == null) return;
        try
        {
            Process.Start(new ProcessStartInfo(_wwwUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("開啟瀏覽器失敗：" + ex.Message,
                "NeolithSharp", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // driver 本體同步寫的 log 檔（mudlib/log/debug.log）。
    void OpenLogFile()
    {
        string mudlib = DriverRunning ? _runningMudlib : _mudlibBox.Text.Trim();
        string path = Path.Combine(mudlib, "log", "debug.log");
        if (!File.Exists(path))
        {
            MessageBox.Show("log 檔還不存在：" + path + "\n啟動伺服器後才會產生。",
                "NeolithSharp", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("開啟失敗：" + ex.Message, "NeolithSharp",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // 小電腦地球圖標（內嵌資源 windows.ico）；載入失敗退回系統圖標。
    static Icon LoadAppIcon()
    {
        try
        {
            using var stream = typeof(MainForm).Assembly
                .GetManifestResourceStream("windows.ico");
            if (stream != null) return new Icon(stream);
        }
        catch { /* 圖標非關鍵路徑，退回預設 */ }
        return SystemIcons.Application;
    }

    void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    void AppendLog(string line) => _logBuffer.Append(line);

    // UI 執行緒定時把 buffer 新行倒進終端窗口（driver 執行緒
    // 只 Append buffer，不直接碰控件）。
    void DrainLog()
    {
        var lines = _logBuffer.DrainNew();
        if (lines.Count == 0) return;
        _logBox.AppendText(string.Join(Environment.NewLine, lines) +
                           Environment.NewLine);
        // 終端尾巴：只留最後約 600 行。
        if (_logBox.Lines.Length > 700)
            _logBox.Lines = _logBox.Lines.Skip(200).ToArray();
        _logBox.SelectionStart = _logBox.TextLength;
        _logBox.ScrollToCaret();
    }

    void RefreshStatus()
    {
        bool running = DriverRunning;
        _startBtn.Enabled = !running;
        _stopBtn.Enabled = running;
        _restartBtn.Enabled = true;
        _wwwBtn.Enabled = running && _wwwUrl != null;
        if (running)
        {
            string ports = string.Join("/", TransportEfuns.ListeningPorts);
            if (ports == "") ports = "啟動中…";
            var up = DateTime.Now - _startedAt;
            _statusLabel.Text =
                $"執行中 — port {ports}，連線 {TransportEfuns.ConnectionCount}，" +
                $"已運行 {up:hh\\:mm\\:ss}" +
                (_wwwUrl != null ? "（www " + _wwwUrl + "）" : "");
            _tray.Text = "NeolithSharp Server（執行中 " + ports + "）";
            _hintLabel.Text = SettingsChanged
                ? "設定已變更（目前運行的是舊 lib/config），按「重開 driver」以新設定生效。"
                : "";
        }
        else
        {
            _statusLabel.Text = "已停止 — 選好 mudlib/config 後按「啟動伺服器」" +
                                "（選擇會記住，下次打開不用重選）";
            _tray.Text = "NeolithSharp Server（已停止）";
        }
    }
}
