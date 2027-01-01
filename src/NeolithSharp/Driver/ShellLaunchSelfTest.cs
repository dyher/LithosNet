namespace NeolithSharp.Driver;

/// <summary>
/// ShellLaunch 邏輯層自帶測試（console host --selftest-shell）。
/// 桌面殼邏輯不在 LPC 測試範圍內，獨立驗證；用暫存目錄造
/// preset / 記住設定 / 各 lib 形狀，不碰使用者真實設定。
/// 回傳失敗數，0 = 全過。
/// </summary>
public static class ShellLaunchSelfTest
{
    static int _checks;
    static int _failures;
    static TextWriter _out;

    static void Check(bool ok, string name)
    {
        _checks++;
        if (!ok)
        {
            _failures++;
            _out.WriteLine("[shell-selftest] FAIL: " + name);
        }
    }

    static void WriteFile(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, text);
    }

    public static int Run(TextWriter output)
    {
        _out = output;
        _checks = 0;
        _failures = 0;
        string root = Path.Combine(Path.GetTempPath(),
            "lithosnet-shell-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            RunCases(root);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* 暫存清理失敗不算測試失敗 */ }
        }
        _out.WriteLine($"[shell-selftest] checks: {_checks}  failures: {_failures}");
        _out.WriteLine(_failures == 0
            ? "[shell-selftest] ALL PASSED"
            : "[shell-selftest] FAILED");
        return _failures;
    }

    static void RunCases(string root)
    {
        // --- 一鍵包 preset：相對路徑 + autoStart，preset 勝過記住設定 ---
        string pkg = Path.Combine(root, "pkg");
        string appData = Path.Combine(root, "appdata");
        WriteFile(Path.Combine(pkg, "mudlib", "config.ini"), "name : test\n");
        WriteFile(Path.Combine(pkg, ShellLaunch.PresetFileName),
            "{\"mudlibDirectory\":\"mudlib\",\"configPath\":\"mudlib/config.ini\",\"autoStart\":true}");
        WriteFile(Path.Combine(appData, ShellLaunch.RememberedFileName),
            "{\"mudlibDirectory\":\"" + Path.Combine(root, "elsewhere").Replace("\\", "\\\\") +
            "\",\"configPath\":\"" + Path.Combine(root, "elsewhere", "config.mmorpg").Replace("\\", "\\\\") + "\"}");
        var s = ShellLaunch.Resolve(pkg, root, appData);
        Check(s.Source == ShellSettingsSource.Preset, "preset 優先於記住設定");
        Check(s.MudlibDirectory == Path.Combine(pkg, "mudlib"), "preset 相對 mudlib 解析");
        Check(s.ConfigPath == Path.Combine(pkg, "mudlib", "config.ini"), "preset 相對 config 解析");
        Check(s.AutoStart, "preset autoStart");
        Check(s.SettingsFilePath == Path.Combine(pkg, ShellLaunch.PresetFileName),
            "preset 模式寫回 preset 本身");
        Check(s.Warnings.Count == 0, "preset 路徑存在時無警告");

        // --- 記住設定：無 preset 時用 appData，路徑不存在給白話警告不換 lib ---
        string bare = Path.Combine(root, "bare");
        Directory.CreateDirectory(bare);
        s = ShellLaunch.Resolve(bare, bare, appData);
        Check(s.Source == ShellSettingsSource.Remembered, "無 preset 用記住設定");
        Check(s.MudlibDirectory == Path.Combine(root, "elsewhere"),
            "記住的 lib 照帶入不靜默更換");
        Check(s.Warnings.Count == 2, "記住路徑不存在給兩條白話警告");

        // --- preset 損壞：警告 + 落到自動偵測，不閃退 ---
        string pkg2 = Path.Combine(root, "pkg2");
        WriteFile(Path.Combine(pkg2, "mudlib", "config.ini"), "name : test\n");
        WriteFile(Path.Combine(pkg2, ShellLaunch.PresetFileName), "{not json");
        s = ShellLaunch.Resolve(pkg2, pkg2, Path.Combine(root, "no-appdata"));
        Check(s.Source == ShellSettingsSource.Discovered, "preset 損壞落自動偵測");
        Check(s.Warnings.Count == 1 && s.Warnings[0].Contains("讀取失敗"),
            "preset 損壞有白話警告");
        Check(s.ConfigPath == Path.Combine(pkg2, "mudlib", "config.ini"),
            "偵測 config.ini（人在江湖形狀）");

        // --- 偵測優先序：config.mmorpg 勝 config.ini；adm/etc/config.* ---
        string lib1 = Path.Combine(root, "lib1");
        WriteFile(Path.Combine(lib1, "mudlib", "config.ini"), "x");
        WriteFile(Path.Combine(lib1, "mudlib", "config.mmorpg"), "x");
        Check(ShellLaunch.DiscoverConfig(Path.Combine(lib1, "mudlib")) ==
              Path.Combine(lib1, "mudlib", "config.mmorpg"),
            "config.mmorpg 優先於 config.ini");
        string lib2 = Path.Combine(root, "lib2");
        WriteFile(Path.Combine(lib2, "adm", "etc", "config.ES2"), "x");
        WriteFile(Path.Combine(lib2, "adm", "obj", "master.c"), "x");
        Check(ShellLaunch.DiscoverConfig(lib2) ==
              Path.Combine(lib2, "adm", "etc", "config.ES2"),
            "adm/etc/config.* 偵測（ES2 形狀）");
        s = ShellLaunch.Resolve(lib2, lib2, Path.Combine(root, "no-appdata2"));
        Check(s.Source == ShellSettingsSource.Discovered && s.MudlibDirectory == lib2,
            "目錄本身是 lib 根目錄時偵測得到");
        // 只有 config.ini 的隨便資料夾不誤認成 mudlib。
        string random = Path.Combine(root, "random");
        WriteFile(Path.Combine(random, "config.ini"), "x");
        s = ShellLaunch.Resolve(random, random, Path.Combine(root, "no-appdata3"));
        Check(s.Source == ShellSettingsSource.Default,
            "只有 config.ini 的資料夾不誤認");

        // --- 預設值 ---
        string empty = Path.Combine(root, "empty");
        Directory.CreateDirectory(empty);
        s = ShellLaunch.Resolve(empty, empty, Path.Combine(root, "no-appdata4"));
        Check(s.Source == ShellSettingsSource.Default, "什麼都沒有用預設值");
        Check(s.ConfigPath == Path.Combine(empty, "mudlib", "config.mmorpg"),
            "預設 config 路徑");

        // --- Save/Load roundtrip：同樹相對、異樹絕對、搬包仍有效 ---
        string pkg3 = Path.Combine(root, "pkg3");
        WriteFile(Path.Combine(pkg3, "mudlib", "config.ini"), "x");
        var toSave = new ShellLaunchSettings
        {
            MudlibDirectory = Path.Combine(pkg3, "mudlib"),
            ConfigPath = Path.Combine(pkg3, "mudlib", "config.ini"),
            AutoStart = true,
        };
        string preset3 = Path.Combine(pkg3, ShellLaunch.PresetFileName);
        ShellLaunch.Save(toSave, preset3);
        string savedText = File.ReadAllText(preset3);
        Check(savedText.Contains("\"mudlib\"") && !savedText.Contains(pkg3),
            "同樹路徑存相對路徑");
        string pkg3Moved = Path.Combine(root, "pkg3-moved");
        Directory.Move(pkg3, pkg3Moved);
        s = ShellLaunch.Resolve(pkg3Moved, pkg3Moved, Path.Combine(root, "no-appdata5"));
        Check(s.ConfigPath == Path.Combine(pkg3Moved, "mudlib", "config.ini"),
            "整個包搬移後 preset 仍有效");
        string outsideSave = Path.Combine(root, "outside", "gui-settings.json");
        toSave.MudlibDirectory = Path.Combine(pkg3Moved, "mudlib");
        toSave.ConfigPath = Path.Combine(pkg3Moved, "mudlib", "config.ini");
        ShellLaunch.Save(toSave, outsideSave);
        Check(File.ReadAllText(outsideSave).Contains(pkg3Moved),
            "異樹路徑存絕對路徑");

        // --- 只給 mudlib / 只給 config 的補齊 ---
        string onlyMudlib = Path.Combine(root, "only-mudlib.json");
        WriteFile(onlyMudlib, "{\"mudlib\":\"" +
            Path.Combine(pkg3Moved, "mudlib").Replace("\\", "\\\\") + "\"}");
        Check(ShellLaunch.TryLoadFile(onlyMudlib, out var only, out _) &&
              only.ConfigPath == Path.Combine(pkg3Moved, "mudlib", "config.ini"),
            "只給 mudlib 時自動補 config");
        string onlyConfig = Path.Combine(root, "only-config.json");
        WriteFile(onlyConfig, "{\"config\":\"" +
            Path.Combine(pkg3Moved, "mudlib", "config.ini").Replace("\\", "\\\\") + "\"}");
        Check(ShellLaunch.TryLoadFile(onlyConfig, out only, out _) &&
              only.MudlibDirectory == Path.Combine(pkg3Moved, "mudlib"),
            "只給 config 時自動補 mudlib");

        // --- Validate 白話錯誤 ---
        Check(ShellLaunch.Validate("", "").Count == 2, "空設定兩條錯誤");
        Check(ShellLaunch.Validate(pkg3Moved,
                Path.Combine(pkg3Moved, "mudlib", "config.ini")).Count == 0,
            "正確設定無錯誤");
        var errors = ShellLaunch.Validate(
            Path.Combine(root, "nope"), Path.Combine(root, "nope", "config.ini"));
        Check(errors.Count == 2 && errors[0].Contains("不存在") &&
              errors[1].Contains("config.mmorpg"),
            "不存在路徑的白話錯誤");

        // --- FindWwwUrl ---
        string wsConfig = Path.Combine(root, "ws-config");
        WriteFile(wsConfig,
            "name : test\nmudlib directory : .\nexternal_port_1 : websocket 8888\n");
        Check(ShellLaunch.FindWwwUrl(wsConfig) == "http://127.0.0.1:8888/",
            "websocket port 推 www URL");
        string telnetConfig = Path.Combine(root, "telnet-config");
        WriteFile(telnetConfig, "name : test\nmudlib directory : .\nport number : 4000\n");
        Check(ShellLaunch.FindWwwUrl(telnetConfig) == null,
            "只有 telnet 時不亂猜 www URL");
        Check(ShellLaunch.FindWwwUrl(Path.Combine(root, "missing")) == null,
            "config 不存在回 null");

        // --- ShellLogBuffer ---
        var log = new ShellLogBuffer(5);
        log.Append("a\nb\r\nc");
        var drained = log.DrainNew();
        Check(drained.Count == 3 && drained[0] == "a" && drained[2] == "c",
            "log 多行拆分與 drain 順序");
        Check(log.DrainNew().Count == 0, "drain 後無新行");
        for (int i = 0; i < 10; i++) log.Append("line" + i);
        Check(log.Count == 5, "log 歷史只留尾巴 capacity 行");
        Check(log.Snapshot()[4] == "line9", "log 尾巴是最新行");
        Check(log.TotalAppended == 13, "log 總行數計數");
        log.Clear();
        Check(log.Count == 0 && log.DrainNew().Count == 0, "log 清屏");
    }
}
