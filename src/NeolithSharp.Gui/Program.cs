using System.Diagnostics;
using NeolithSharp.Driver;
using NeolithSharp.Driver.Efuns;

// NeolithSharp 桌面 GUI（Windows 優先，「小地球」托盤形狀）：
// 指定 mudlib 資料夾與 config 檔開服、縮小到右下角系統托盤、
// 托盤選單重開/停止 driver、狀態列顯示 port/連線數/運行時間、
// log 尾巴即時捲動；「新手旋鈕」分頁借 Fusion/Weiss 單一 INI
// 的新手設計：最常改的旋鈕一覽（名稱/預設/說明/所在檔案），
// 一鍵用系統編輯器開啟對應檔案（旋鈕不搬家，先給地圖）。
// driver 在同 process 背景執行緒跑（同 Android 形狀），停止走
// DriverMain.RequestShutdown() 乾淨關機；重開 = 停止後等執行緒
// 結束再以相同 config 啟動。Linux 無 WinForms：用 console host
// + 本文件形狀，托盤需另接 toolkit（誠實缺口，未實機驗證）。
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
    readonly Button _startBtn = new() { Text = "啟動伺服器" };
    readonly Button _stopBtn = new() { Text = "停止" };
    readonly Button _restartBtn = new() { Text = "重開 driver" };
    readonly NotifyIcon _tray = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    Thread _driverThread;
    DateTime _startedAt;
    bool _restartPending;
    bool _reallyExit;

    public MainForm()
    {
        Text = "NeolithSharp Server";
        Width = 860;
        Height = 620;
        MinimumSize = new Size(640, 440);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildServerTab());
        tabs.TabPages.Add(BuildKnobsTab());
        Controls.Add(tabs);

        // 系統托盤（右下角狀態列）：縮小/關閉視窗收進托盤，
        // 選單可開啟視窗、重開、停止、結束。
        Icon = LoadAppIcon();
        _tray.Icon = Icon;
        _tray.Text = "NeolithSharp Server（已停止）";
        _tray.Visible = true;
        var menu = new ContextMenuStrip();
        menu.Items.Add("開啟視窗", null, (s, e) => ShowFromTray());
        menu.Items.Add("重開 driver", null, (s, e) => RestartDriver());
        menu.Items.Add("停止伺服器", null, (s, e) => StopDriver());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("結束", null, (s, e) =>
        {
            _reallyExit = true;
            StopDriver();
            _tray.Visible = false;
            Close();
        });
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (s, e) => ShowFromTray();

        Resize += (s, e) =>
        {
            if (WindowState == FormWindowState.Minimized)
            {
                Hide();
                _tray.ShowBalloonTip(2000, "NeolithSharp",
                    "伺服器在背景繼續執行，點托盤圖示可開啟視窗。",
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

        _timer.Tick += (s, e) => RefreshStatus();
        _timer.Start();
        DriverMain.LogSink = AppendLog;
        GuessDefaults();
        RefreshStatus();
    }

    TabPage BuildServerTab()
    {
        var page = new TabPage("伺服器");
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 5,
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
                SelectedPath = _mudlibBox.Text,
            };
            if (dlg.ShowDialog() == DialogResult.OK)
            {
                _mudlibBox.Text = dlg.SelectedPath;
                string cfg = Path.Combine(dlg.SelectedPath, "config.mmorpg");
                if (File.Exists(cfg)) _configBox.Text = cfg;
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
                _configBox.Text = dlg.FileName;
        };
        layout.Controls.Add(pickConfig, 2, 1);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill };
        _startBtn.Click += (s, e) => StartDriver();
        _stopBtn.Click += (s, e) => StopDriver();
        _restartBtn.Click += (s, e) => RestartDriver();
        var trayBtn = new Button { Text = "縮小到托盤" };
        trayBtn.Click += (s, e) => WindowState = FormWindowState.Minimized;
        buttons.Controls.AddRange(new Control[]
            { _startBtn, _stopBtn, _restartBtn, trayBtn });
        layout.Controls.Add(buttons, 1, 2);

        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.Font = new Font(Font, FontStyle.Bold);
        layout.Controls.Add(_statusLabel, 0, 3);
        layout.SetColumnSpan(_statusLabel, 3);

        _logBox.Multiline = true;
        _logBox.ReadOnly = true;
        _logBox.ScrollBars = ScrollBars.Vertical;
        _logBox.Font = new Font("Consolas", 9);
        _logBox.Dock = DockStyle.Fill;
        layout.Controls.Add(_logBox, 0, 4);
        layout.SetColumnSpan(_logBox, 3);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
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

    void GuessDefaults()
    {
        // 執行檔旁或上層有 mudlib/ 就自動帶入（打包形狀）。
        foreach (string baseDir in new[]
                 { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            string mudlib = Path.Combine(baseDir, "mudlib");
            if (File.Exists(Path.Combine(mudlib, "config.mmorpg")))
            {
                _mudlibBox.Text = mudlib;
                _configBox.Text = Path.Combine(mudlib, "config.mmorpg");
                return;
            }
        }
        _mudlibBox.Text = Path.Combine(Directory.GetCurrentDirectory(), "mudlib");
        _configBox.Text = Path.Combine(_mudlibBox.Text, "config.mmorpg");
    }

    bool DriverRunning => _driverThread != null && _driverThread.IsAlive;

    void StartDriver()
    {
        if (DriverRunning) return;
        string config = _configBox.Text.Trim();
        if (!File.Exists(config))
        {
            MessageBox.Show("config 檔不存在：" + config,
                "NeolithSharp", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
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
            BeginInvoke(() =>
            {
                RefreshStatus();
                if (_restartPending)
                {
                    _restartPending = false;
                    StartDriver();
                }
            });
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
        _restartPending = true;
        StopDriver();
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

    void AppendLog(string line)
    {
        if (IsDisposed) return;
        try
        {
            BeginInvoke(() =>
            {
                _logBox.AppendText(line + Environment.NewLine);
                // log 尾巴：只留最後約 600 行
                if (_logBox.Lines.Length > 700)
                    _logBox.Lines = _logBox.Lines.Skip(200).ToArray();
                _logBox.SelectionStart = _logBox.TextLength;
                _logBox.ScrollToCaret();
            });
        }
        catch { /* 視窗關閉中 */ }
    }

    void RefreshStatus()
    {
        bool running = DriverRunning;
        _startBtn.Enabled = !running;
        _stopBtn.Enabled = running;
        _restartBtn.Enabled = true;
        if (running)
        {
            string ports = string.Join("/", TransportEfuns.ListeningPorts);
            if (ports == "") ports = "啟動中…";
            var up = DateTime.Now - _startedAt;
            _statusLabel.Text =
                $"執行中 — port {ports}，連線 {TransportEfuns.ConnectionCount}，" +
                $"已運行 {up:hh\\:mm\\:ss}（www http://127.0.0.1:18080/）";
            _tray.Text = "NeolithSharp Server（執行中 " + ports + "）";
        }
        else
        {
            _statusLabel.Text = "已停止 — 選好 mudlib/config 後按「啟動伺服器」";
            _tray.Text = "NeolithSharp Server（已停止）";
        }
    }
}
