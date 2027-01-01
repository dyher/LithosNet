using NeolithSharp.Driver;

// 桌面外殼邏輯層自帶測試（設定持久化/preset/偵測/log buffer），
// 不啟動 driver、不讀 config。
if (args.Contains("--selftest-shell"))
    return ShellLaunchSelfTest.Run(Console.Out) == 0 ? 0 : 1;

// Console host entry point. LPC compilation/interp. is recursive; a
// generous stack keeps deep (but legitimate) mudlib code from crashing
// the driver. Depth caps in the parser/compiler still reject
// pathological nesting cleanly.
int result = 1;
var t = new Thread(() => result = DriverMain.Run(args), 64 * 1024 * 1024);
t.Start();
t.Join();
return result;
