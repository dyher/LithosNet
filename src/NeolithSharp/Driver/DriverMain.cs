using System.Net;
using System.Net.Sockets;
using NeolithSharp.Core;
using NeolithSharp.Lpc;
using NeolithSharp.Driver.Efuns;

namespace NeolithSharp.Driver;

/// <summary>
/// Driver startup: read config, build the efun table, boot the master and
/// simul_efun objects, then either run the network server, a test run or the
/// interactive console.
/// </summary>
public static class DriverMain
{
    /// <summary>The currently running driver instance (for embedders/hosts).</summary>
    public static MudDriver Current;

    /// <summary>Optional extra log sink for embedders (e.g. Android UI).
    /// Receives every driver log line in addition to stderr/log file.</summary>
    public static Action<string> LogSink;

    /// <summary>Ask the running server loop to shut down cleanly.
    /// Safe to call from another thread (e.g. an Android service).</summary>
    public static void RequestShutdown()
    {
        var d = Current;
        if (d != null) { d.ShutDown = true; d.Loop.ShutdownRequested = true; }
    }

    public static int Run(string[] args)
    {
        string configPath = null;
        bool console = false;
        bool pedantic = false;
        string testTarget = null;
        string dumpTarget = null;
        string tokenTarget = null;
        string compileCheckTarget = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-f": configPath = ++i < args.Length ? args[i] : null; break;
                case "-c": case "--console": console = true; break;
                case "-p": pedantic = true; break;
                case "--test": testTarget = ++i < args.Length ? args[i] : null; break;
                case "--dump": dumpTarget = ++i < args.Length ? args[i] : null; break;
                case "--tokens": tokenTarget = ++i < args.Length ? args[i] : null; break;
                case "--compile-check": compileCheckTarget = ++i < args.Length ? args[i] : "."; break;
                case "-h": case "--help":
                    Console.WriteLine("usage: neolith-sharp [-f config] [-c] [-p] [--test dir] [--compile-check dir]");
                    return 0;
            }
        }
        if (configPath == null)
        {
            configPath = File.Exists("neolith.cfg") ? "neolith.cfg" : "config.neolith";
            if (!File.Exists(configPath)) configPath = Path.Combine("mudlib", "config.neolith");
        }
        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine("neolith-sharp: config file not found: " + configPath);
            return 2;
        }
        Config config;
        try { config = Config.Load(configPath); }
        catch (DriverException e) { Console.Error.WriteLine("neolith-sharp: " + e.Message); return 2; }
        if (!Directory.Exists(config.MudlibDirectory))
        {
            Console.Error.WriteLine("neolith-sharp: mudlib directory not found: " +
                config.MudlibDirectory + " (config: " + config.ConfigFilePath + ")");
            return 2;
        }
        if (config.MudlibDirectoryInferred)
            Console.Error.WriteLine("neolith-sharp: config 的 mudlib directory（" +
                config.ConfiguredMudlibDirectory + "）不存在，改用 config 所在位置推斷的 mudlib 根目錄：" +
                config.MudlibDirectory);
        Console.Error.WriteLine("neolith-sharp: " + config.MudName + " booting, mudlib " + config.MudlibDirectory);

        var driver = new MudDriver(config, pedantic, console);
        Current = driver;
        try
        {
            if (compileCheckTarget != null) return driver.RunCompileCheck(compileCheckTarget);
            int rc = driver.Boot();
            if (rc != 0) return rc;
            if (tokenTarget != null) return driver.RunTokens(tokenTarget);
            if (dumpTarget != null) return driver.RunDump(dumpTarget);
            if (testTarget != null) return driver.RunTest(testTarget);
            if (console) return driver.RunConsole();
            return driver.RunServer();
        }
        catch (DriverException e) { Console.Error.WriteLine("neolith-sharp: fatal: " + e.Message); return 1; }
        catch (LpcCompileException e) { Console.Error.WriteLine("neolith-sharp: compile error: " + e.Message); return 1; }
        catch (LpcRuntimeException e) { Console.Error.WriteLine("neolith-sharp: runtime error: " + e.Message); return 1; }
    }
}

/// <summary>
/// The assembled driver: config, object manager, efuns, interpreter and loop,
/// plus master-object boot and apply dispatch.
/// </summary>
public sealed class MudDriver
{
    public readonly Config Config;
    public readonly EfunTable Efuns = new();
    public readonly SimulEfunRegistry Simul = new();
    public readonly EventLoop Loop;
    public readonly ObjectManager Objects;
    public readonly PreprocessorFactory Preprocessor;
    public readonly Interpreter Interp;
    public readonly bool Pedantic;
    public readonly bool ConsoleMode;
    public readonly List<InteractiveSession> Sessions = new();
    public int ShutdownCode;
    public bool ShutDown;
    public readonly string ErrorLogPath;
    readonly object _logLock = new();
    public long StartMillis = Environment.TickCount64;
    public InteractiveSession ConsoleSession;
    public int BootCount;

    public MudDriver(Config config, bool pedantic, bool console)
    {
        Config = config;
        Pedantic = pedantic;
        ConsoleMode = console;
        Loop = new EventLoop(config, Log);
        Simul = new SimulEfunRegistry();
        Efuns = new EfunTable();
        Preprocessor = new PreprocessorFactory(config, Efuns, Simul, Log);
        Preprocessor.RegisterClass = (name, fields) => Objects.ClassFields[name] = fields;
        Preprocessor.OnWarning = (file, message) =>
        {
            if (Objects?.MasterObject != null)
            {
                try { ApplyMaster("log_error", new LpcString(file), new LpcString(message)); } catch { }
            }
        };
        Preprocessor.GetIncludePath = file =>
        {
            if (Objects?.MasterObject == null) return null;
            if (Objects.FindFunction(Objects.MasterObject, "get_include_path") == null) return null;
            var r = ApplyMaster("get_include_path", new LpcString(file));
            if (r is LpcArray arr) return arr.Items.Select(x => Values.ToText(x)).ToArray();
            return null;
        };
        Preprocessor.ValidReadInclude = candidate =>
        {
            if (Objects?.MasterObject == null) return true;
            if (Objects.FindFunction(Objects.MasterObject, "valid_read") == null) return true;
            var r = ApplyMaster("valid_read", new LpcString(candidate), LpcValue.Zero, new LpcString("include"));
            return r.IsTrue;
        };
        Preprocessor.IncludeFileHook = (compiled, from, path) =>
        {
            if (Objects?.MasterObject == null) return null;
            if (Objects.FindFunction(Objects.MasterObject, "include_file") == null) return null;
            try { return Interp.CallFunction(Objects.MasterObject, "include_file", new LpcString(compiled), new LpcString(from), new LpcString(path)); }
            catch { return null; }   // safe_apply: fall back to stock
        };
        Preprocessor.InheritProgramHook = (from, path, priv) =>
        {
            if (Objects?.MasterObject == null) return null;
            if (Objects.FindFunction(Objects.MasterObject, "inherit_program") == null) return null;
            try { return Interp.CallFunction(Objects.MasterObject, "inherit_program", new LpcString(from), new LpcString(path), new LpcInt(priv)); }
            catch { return null; }
        };
        Preprocessor.ValidOverrideHook = (file, name, mainfile) =>
        {
            if (Objects?.MasterObject == null) return true;
            if (Objects.FindFunction(Objects.MasterObject, "valid_override") == null) return true;
            var r = ApplyMaster("valid_override", new LpcString(file), new LpcString(name), new LpcString(mainfile));
            return r.IsTrue;
        };
        Objects = new ObjectManager(config, Preprocessor, Log);
        Preprocessor.MaterializeProgram = (name, source) => Objects.MaterializeProgram(name, source);
        Preprocessor.RegisterInheritedProgram = (name, program) => Objects.RegisterInheritedProgram(name, program);
        Interp = new Interpreter(Objects, Efuns, Simul, config, Loop);
        Loop.Interp = Interp;
        Loop.Objects = Objects;
        Objects.Interp = Interp;
        Objects.Loop = Loop;
        Interp.ShutdownCallback = code => { ShutdownCode = code; ShutDown = true; Loop.ShutdownRequested = true; };
        Objects.ShutdownHook = reason => { ShutDown = true; Loop.ShutdownRequested = true; };
        // NEOLITH_WATCHDOG=1: periodic LPC stack dump for slow-boot /
        // infinite-loop diagnosis (read-only snapshot from a side thread).
        if (Environment.GetEnvironmentVariable("NEOLITH_WATCHDOG") == "1")
        {
            var interp = Interp;
            var th = new System.Threading.Thread(() =>
            {
                while (true)
                {
                    System.Threading.Thread.Sleep(15000);
                    try
                    {
                        var frames = interp.Frames.ToArray();
                        Console.Error.WriteLine("[watchdog] eval=" + interp.EvalCost + " frames=" + frames.Length + " " +
                            string.Join(" <- ", frames.Reverse().Take(12).Select(f =>
                                f.Object.ObjectName + "::" + f.Function.Name + "@pc" + f.Pc)));
                    }
                    catch (Exception e) { Console.Error.WriteLine("[watchdog] " + e.Message); }
                }
            }) { IsBackground = true, Name = "neolith-watchdog" };
            th.Start();
        }
        ErrorLogPath = Path.Combine(config.MudlibFile(config.LogDirectory), "debug.log");
        try { Directory.CreateDirectory(Path.GetDirectoryName(ErrorLogPath)!); } catch { }
        RegisterEfuns();
    }

    void RegisterEfuns()
    {
        ObjectEfuns.Register(Efuns);
        StringEfuns.Register(Efuns);
        ArrayEfuns.Register(Efuns);
        MathEfuns.Register(Efuns);
        FileEfuns.Register(Efuns);
        MappingEfuns.Register(Efuns);
        MiscEfuns.Register(Efuns);
        PcreEfuns.Register(Efuns);
        SocketEfuns.Register(Efuns);
        PromiseEfuns.Register(Efuns);
        DbEfuns.Register(Efuns);
        FfiEfuns.Register(Efuns);
        ParserEfuns.Register(Efuns);
        MmorpgEfuns.Register(Efuns);
        ResourceEfuns.Register(Efuns);
        ProtocolEfuns.Register(Efuns);
        TransportEfuns.Register(Efuns);
        ScriptEfuns.Register(Efuns);
        WorkerEfuns.Register(Efuns);
        StoreEfuns.Register(Efuns);
        ProfilerEfuns.Register(Efuns);
        HealthEfuns.Register(Efuns);
        // Legacy commercial-lib compat efuns are opt-in per mudlib
        // (config "compat efuns : dhzg") so the stock FluffOS efun
        // surface is unchanged for everyone else.
        if ((Config.CompatEfuns ?? "").Split(',', ' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(s => s.Equals("dhzg", StringComparison.OrdinalIgnoreCase)))
            CompatEfuns.Register(Efuns);
    }

    public void Log(string message)
    {
        lock (_logLock)
        {
            Console.Error.WriteLine("[log] " + message);
            try { DriverMain.LogSink?.Invoke(message); } catch { }
            try { File.AppendAllText(ErrorLogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + message + "\n"); } catch { }
        }
    }

    // ---- boot ----

    public int PreloadCount;

    public int Boot()
    {
        HealthMonitor.Reset();
        BootCount++;
        Loop.StartMillis = StartMillis;
        Objects.MaxObjects = Config.MaxObjects;
        // Master object must exist, or the mud cannot run.
        if (Objects.FindSourceFile(Util.CanonicalPath(Config.MasterFile)) == null)
            throw new DriverException("Master object file not found: " + Config.MasterFile);
        var master = Objects.LoadObject(Config.MasterFile);
        LpcObjectInstance simul = null;
        if (Config.SimulEfunFile.Length > 0 && Objects.FindSourceFile(Util.CanonicalPath(Config.SimulEfunFile)) != null)
            simul = Objects.LoadObject(Config.SimulEfunFile);
        Objects.Bootstrap(master, simul);
        Simul.SetSimulObject(simul);
        Simul.Refresh();
        // Let the master finish booting the mud: epilog() returns the
        // preload list, each entry goes through master->preload(file).
        var preloadList = ApplyMaster("epilog", LpcValue.Zero);
        if (preloadList is LpcArray preloads)
            foreach (var item in preloads.Items)
                if (item is LpcString ps) { ApplyMaster("preload", ps); PreloadCount++; }
        RunBootSelfCheck();
        return 0;
    }

    /// <summary>
    /// 開機自檢（借 xd TestUnit 啟動即跑形狀）：master/simul/efun 表/
    /// preload/物件數/port 設定逐項報告，結果存 HealthMonitor 供
    /// mmorpg_health() 讀取。自檢只報告不擋開機（master 缺失已在
    /// Boot 前段擲錯）；config "boot self check : 0" 可關閉輸出，
    /// 結果仍記錄。
    /// </summary>
    void RunBootSelfCheck()
    {
        var sc = HealthMonitor.SelfCheck;
        sc["master"] = Objects.MasterObject != null && !Objects.MasterObject.Destructed
            ? "ok " + Config.MasterFile : "missing";
        sc["simul_efun"] = Objects.SimulObject != null
            ? "ok " + Config.SimulEfunFile : "none";
        sc["efuns"] = Efuns.Count.ToString();
        sc["preload"] = PreloadCount.ToString();
        sc["objects"] = Objects.AllObjects.Count().ToString();
        var ports = Config.ExternalPorts().Select(p => p.Kind + ":" + p.Port).ToArray();
        sc["ports"] = ports.Length > 0 ? string.Join(",", ports) : "none";
        sc["charset"] = Config.SourceCharset;
        sc["compat"] = string.IsNullOrEmpty(Config.CompatEfuns) ? "none" : Config.CompatEfuns;
        sc["watchdog"] = Config.HealthProbeInterval > 0
            ? "probe " + Config.HealthProbeInterval + "s stall " + Config.WatchdogStallSeconds
              + "s strikes " + Config.WatchdogStrikes
            : "off";
        HealthMonitor.State = "booted";
        if (!Config.BootSelfCheck) return;
        Console.Error.WriteLine("[自檢] " + Config.MudName + " master=" + sc["master"]
            + " simul=" + sc["simul_efun"] + " efuns=" + sc["efuns"]
            + " preload=" + sc["preload"] + " objects=" + sc["objects"]
            + " ports=" + sc["ports"] + " charset=" + sc["charset"]
            + " compat=" + sc["compat"] + " watchdog=" + sc["watchdog"]);
    }

    /// <summary>Call a master apply if defined; returns its value or 0.</summary>
    public LpcValue ApplyMaster(string name, params LpcValue[] args)
    {
        var master = Objects.MasterObject;
        if (master == null || master.Destructed) return LpcValue.Zero;
        if (Objects.FindFunction(master, name) == null) return LpcValue.Zero;
        try { return Interp.CallFunction(master, name, args); }
        catch (LpcRuntimeException e)
        {
            HandleError(e, master, name);
            return LpcValue.Zero;
        }
    }

    /// <summary>Report an uncaught LPC error: master->error_handler, then the log.</summary>
    public void HandleError(Exception e, LpcObjectInstance where, string apply)
    {
        string message = e.Message;
        string context = (where?.ObjectName ?? "?") + (apply != null ? "::" + apply : "");
        var master = Objects.MasterObject;
        if (master != null && !master.Destructed && Objects.FindFunction(master, "error_handler") != null
            && !(e is LpcRuntimeException re && re.HandlerNotified))
        {
            try
            {
                var map = new LpcMapping();
                map[new LpcString("error")] = new LpcString(message);
                map[new LpcString("object")] = where?.Value ?? LpcValue.Zero;
                map[new LpcString("program")] = new LpcString(where?.Program?.FileName ?? "");
                map[new LpcString("file")] = new LpcString(where?.Program?.FileName ?? "");
                map[new LpcString("line")] = LpcValue.Zero;
                map[new LpcString("trace")] = LpcArray.Empty;
                Interp.CallFunction(master, "error_handler", map, LpcValue.Zero);
                return;
            }
            catch (LpcRuntimeException inner) { message += " (error_handler failed: " + inner.Message + ")"; }
        }
        Log("Uncaught error in " + context + ": " + message + (e is LpcRuntimeException re2 && re2.Trace != null ? "\n  " + re2.Trace : ""));
    }

    // ---- network server ----

    public int RunServer()
    {
        var listeners = new List<(TcpListener Listener, string Kind, int Port)>();
        try
        {
            foreach (var (kind, port, options) in Config.ExternalPorts())
            {
                var ip = Config.MudIp == "0.0.0.0" || Config.MudIp.Length == 0 ? IPAddress.Any : IPAddress.Parse(Config.MudIp);
                var listener = new TcpListener(ip, port);
                listener.Start();
                listeners.Add((listener, kind, port));
                Console.Error.WriteLine("neolith-sharp: listening on " + ip + ":" + port + " (" + kind + ")");
            }
        }
        catch (SocketException e)
        {
            throw new DriverException("Could not bind port: " + e.Message);
        }
        // Console.CancelKeyPress throws PlatformNotSupportedException on
        // Android (no console); embedded hosts stop via RequestShutdown().
        try { Console.CancelKeyPress += (s, e) => { ShutDown = true; Loop.ShutdownRequested = true; }; }
        catch (PlatformNotSupportedException) { }
        catch (IOException) { }
        HealthMonitor.StartProbe(Config, Log, DriverMain.RequestShutdown);
        while (!ShutDown)
        {
            HealthMonitor.Beat();
            foreach (var (listener, kind, port) in listeners)
            {
                try
                {
                    while (listener.Pending())
                    {
                        var socket = listener.AcceptSocket();
                        socket.NoDelay = true;
                        AcceptConnection(socket, kind, port);
                    }
                }
                catch (SocketException) { }
            }
            foreach (var session in Sessions.ToArray())
            {
                session.PollRead();
                DrainCommands(session);
                if (session.Closed) RemoveSession(session);
            }
            int loopEvents = Loop.RunOnce();
            if (Loop.ShutdownRequested) { ShutDown = true; ShutdownCode = Loop.ShutdownCode; break; }
            // v21: 固定 Sleep(10) 在 Windows/PocketNT 粒度下
            // 變 15-25ms 抖動，移動 ack 頓挫後爆衝；有事件
            // 睡 1ms、閒置睡 5ms。
            Thread.Sleep(loopEvents > 0 ? 1 : 5);
        }
        foreach (var (listener, _, _) in listeners) listener.Stop();
        // 安全停機屏障：先給 master 存檔機會（shutdown apply，
        // 未定義的 lib 直接跳過），再關連線。watchdog 觸發時同路徑。
        try { ApplyMaster("shutdown", new LpcInt(ShutdownCode)); } catch { }
        foreach (var session in Sessions.ToArray()) session.Close();
        HealthMonitor.State = "stopped";
        return ShutdownCode;
    }

    void AcceptConnection(Socket socket, string kind = "telnet", int port = 0)
    {
        var session = new InteractiveSession(socket, Loop, Objects);
        session.Interp = Interp;
        // 連線建立即綁定表現層資訊：本地 external port + 類型，
        // master connect(port) 據此 dispatch（單伺服多 port 不需 manager）。
        if (port != 0) session.LocalPort = port;
        session.Kind = kind;
        Sessions.Add(session);
        if (kind == "websocket")
        {
            // Defer user creation until the upgrade completes; plain
            // HTTP GETs on this port serve the websocket http dir.
            session.Websocket = true;
            string httpDir = string.IsNullOrEmpty(Config.WebsocketHttpDir)
                ? "www" : Config.WebsocketHttpDir;
            session.HttpRoot = System.IO.Path.IsPathRooted(httpDir)
                ? httpDir
                : System.IO.Path.Combine(Config.MudlibDirectory, httpDir);
            session.OnWsReady = s2 =>
            {
                var u = CreateUserObject(s2);
                if (u == null) { s2.Close(); return; }
                s2.UserObject = u;
                u.Session = s2;
                u.IsInteractive = true;
                Interp.ThisPlayer = u;
                Interp.CallFunctionSafe(u, "logon");
            };
            return;
        }
        if (kind == "telnet") { session.Telnet = true; session.StartTelnet(); }
        var user = CreateUserObject(session);
        if (user == null) { session.Close(); return; }
        session.UserObject = user;
        user.Session = session;
        user.IsInteractive = true;
        Interp.ThisPlayer = user;
        Interp.CallFunctionSafe(user, "logon");
    }

    void DrainCommands(InteractiveSession session)
    {
        while (session.CommandQueue.Count > 0)
        {
            string command = session.CommandQueue.Dequeue();
            if (session.InInput) { session.DeliverInputNow(command); continue; }
            var user = session.UserObject;
            if (user == null || user.Destructed) continue;
            Interp.ThisPlayer = user;
            try
            {
                string effective = command;
                if (Objects.FindFunction(user, "process_input") != null)
                {
                    var processed = Interp.CallFunction(user, "process_input", new LpcString(command));
                    if (processed is LpcString ps) effective = ps.ToString();
                }
                if (effective.Length > 0)
                {
                    Interp.CurrentObjectOverride = user;
                    try
                    {
                        var handled = ObjectEfuns.Command(Interp, new LpcValue[] { new LpcString(effective) });
                        if (handled == null || !handled.IsTrue)
                            session.Send(Config.DefaultFailMessage + "\n");
                    }
                    finally { Interp.CurrentObjectOverride = null; }
                }
            }
            catch (LpcRuntimeException e) { HandleError(e, user, "process_input"); }
        }
    }

    void RemoveSession(InteractiveSession session)
    {
        Sessions.Remove(session);
        session.Close();
        if (session.UserObject != null && !session.UserObject.Destructed)
        {
            Interp.CallFunctionSafe(session.UserObject, "net_dead");
        }
    }

    /// <summary>
    /// Create (clone) the user object for a new connection: master->connect(port)
    /// if defined, else the mudlib default "/clone/user". port 是連入的
    /// external port（FluffOS 語意），lib 據此分辨 telnet/websocket 等表現層；
    /// console 模式傳 0。舊 lib connect() 無參或忽略參數皆相容
    /// （Execute 只綁 ArgCount 個參數，多餘參數自然忽略）。
    /// </summary>
    LpcObjectInstance CreateUserObject(InteractiveSession session)
    {
        var master = Objects.MasterObject;
        if (master != null && Objects.FindFunction(master, "connect") != null)
        {
            try
            {
                var v = Interp.CallFunction(master, "connect", new LpcInt(session.LocalPort));
                var obj = Objects.ObjectFromValue(v);
                if (obj != null) return obj;
            }
            catch (LpcRuntimeException e) { HandleError(e, master, "connect"); }
        }
        try { return Objects.CloneObject("/clone/user"); }
        catch (LpcRuntimeException e) { Log("Could not create user object: " + e.Message); return null; }
    }

    // ---- console mode ----

    public int RunConsole()
    {
        var consoleSocket = new LocalConsoleSocket();
        var session = new InteractiveSession(null, Loop, Objects) { Interp = Interp };
        session.ConsoleOutput = Console.Write;
        ConsoleSession = session;
        Sessions.Add(session);
        var user = CreateUserObject(session);
        if (user == null) { Console.Error.WriteLine("neolith-sharp: no user object"); return 1; }
        session.UserObject = user;
        user.Session = session;
        user.IsInteractive = true;
        Interp.ThisPlayer = user;
        Interp.CallFunctionSafe(user, "logon");

        string line;
        while (!ShutDown && (line = Console.ReadLine()) != null)
        {
            session.EnqueueLine(line);
            DrainConsoleCommands(session);
            Loop.RunOnce();
            if (Loop.ShutdownRequested) { ShutDown = true; ShutdownCode = Loop.ShutdownCode; }
        }
        DrainConsoleCommands(session);
        return ShutdownCode;
    }

    void DrainConsoleCommands(InteractiveSession session)
    {
        while (session.CommandQueue.Count > 0)
        {
            string command = session.CommandQueue.Dequeue();
            if (session.InInput) { session.DeliverInputNow(command); continue; }
            if (session.UserObject == null || session.UserObject.Destructed) continue;
            try
            {
                if (Objects.FindFunction(session.UserObject, "process_input") != null)
                    Interp.CallFunction(session.UserObject, "process_input", new LpcString(command));
            }
            catch (LpcRuntimeException e) { HandleError(e, session.UserObject, "process_input"); }
        }
    }

    // ---- token dump ----

    public int RunTokens(string target)
    {
        string path = Objects.FindSourceFile(Util.CanonicalPath(target));
        var pp = new Preprocessor(target, p => Preprocessor.ResolveInclude(target, p));
        var toks = pp.Process(Config.ReadSource(path));
        foreach (var t in toks) Console.Write(t + " ");
        Console.WriteLine();
        return 0;
    }

    // ---- dump mode ----

    /// <summary>Print the compiled structure of one object (functions, variables, constants).</summary>
    public int RunDump(string target)
    {
        var obj = Objects.LoadObject(target);
        Console.WriteLine("object " + obj.ObjectName + " program " + obj.Program.FileName);
        Console.WriteLine("inherits: " + string.Join(", ", obj.Program.Inherits));
        Console.WriteLine("variables: " + string.Join(", ", obj.Program.Variables.Select(v => v.Name)));
        for (int i = 0; i < obj.Program.Functions.Length; i++)
        {
            var f = obj.Program.Functions[i];
            Console.WriteLine("[" + i + "] " + f.Name + " args=" + f.ArgCount + " locals=" + f.LocalCount + " owner=" + f.ProgramOwner);
            foreach (var ins in f.Code) Console.WriteLine("     " + ins);
        }
        return 0;
    }

    // ---- compile-check mode ----

    /// <summary>
    /// Compile every .c/.lpc file under a mudlib-relative directory
    /// without booting the master (measuring a foreign lib must not
    /// require its master/simul_efun to run). Reports pass/fail, the
    /// top compile-error shapes, and unresolved deferred call names
    /// (calls that are neither local/inherited functions nor efuns:
    /// the missing-efun/apply frequency table for a compat layer).
    /// Inherit parents are compiled for merging but NOT registered
    /// as blueprints, so no create() runs: measuring a foreign tree
    /// must be side-effect free and fast. The target files
    /// themselves are only compiled, never instantiated.
    /// </summary>
    public int RunCompileCheck(string target)
    {
        Preprocessor.RegisterInheritedProgram = (name, program) => program;
        string dir = Path.IsPathRooted(target) ? target
            : Path.Combine(Config.MudlibDirectory, target);
        if (!Directory.Exists(dir))
        {
            Console.Error.WriteLine("neolith-sharp: compile-check directory not found: " + dir);
            return 2;
        }
        var files = Directory.GetFiles(dir, "*.c", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(dir, "*.lpc", SearchOption.AllDirectories))
            .OrderBy(f => f, StringComparer.Ordinal).ToArray();
        int passed = 0, failed = 0;
        var errors = new Dictionary<string, int>(StringComparer.Ordinal);
        var errorExamples = new Dictionary<string, string>(StringComparer.Ordinal);
        var unresolved = new Dictionary<string, int>(StringComparer.Ordinal);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int seen = 0;
        foreach (var file in files)
        {
            if (++seen % 500 == 0)
                Console.Error.WriteLine("[compile-check] " + seen + "/" + files.Length
                    + " passed=" + passed + " failed=" + failed
                    + " " + sw.Elapsed.TotalSeconds.ToString("F0") + "s");
            string rel = "/" + Path.GetRelativePath(Config.MudlibDirectory, file)
                .Replace('\\', '/');
            string objName = Util.CanonicalPath(rel) ?? rel;
            try
            {
                var program = Preprocessor.CompileFile(objName, Config.ReadSource(file), file);
                passed++;
                foreach (var fn in program.Functions)
                    foreach (var ins in fn.Code)
                        if (ins.Op == Op.Call && ins.A == -2
                            && ins.B >= 0 && ins.B < program.Strings.Length)
                        {
                            string name = program.Strings[ins.B];
                            if (!Efuns.IsEfun(name) && !Simul.Has(name))
                                unresolved[name] = unresolved.GetValueOrDefault(name) + 1;
                        }
            }
            catch (Exception e)
            {
                failed++;
                string msg = e.Message ?? e.GetType().Name;
                // Normalise: strip paths/line numbers so shapes group.
                string shape = System.Text.RegularExpressions.Regex.Replace(
                    msg, @"[/\\][\w./\\-]*", "<path>");
                shape = System.Text.RegularExpressions.Regex.Replace(shape, @"\d+", "<n>");
                if (shape.Length > 160) shape = shape.Substring(0, 160);
                errors[shape] = errors.GetValueOrDefault(shape) + 1;
                string example = rel + ": " + msg;
                if (Environment.GetEnvironmentVariable("NEOLITH_COMPILE_CHECK_TRACE") == "1"
                    && e.StackTrace != null)
                    example += "\n" + string.Join("\n",
                        e.StackTrace.Split('\n').Take(6));
                errorExamples.TryAdd(shape, example);
            }
        }
        sw.Stop();
        Console.WriteLine("===== compile-check " + target + " =====");
        Console.WriteLine("files: " + files.Length + "  passed: " + passed
            + "  failed: " + failed + "  rate: "
            + (files.Length > 0 ? (100.0 * passed / files.Length).ToString("F2") : "0")
            + "%  time: " + sw.Elapsed.TotalSeconds.ToString("F1") + "s");
        Console.WriteLine("-- top compile errors --");
        foreach (var (shape, count) in errors.OrderByDescending(kv => kv.Value).Take(20))
            Console.WriteLine(count + "  " + shape + "\n     e.g. " + errorExamples[shape]);
        Console.WriteLine("-- unresolved call names (missing efun/apply candidates) --");
        foreach (var (name, count) in unresolved.OrderByDescending(kv => kv.Value).Take(40))
            Console.WriteLine(count + "  " + name);
        Console.WriteLine("unresolved distinct: " + unresolved.Count);
        return failed == 0 ? 0 : 1;
    }

    // ---- test mode ----

    /// <summary>
    /// Run every LPC test file in a directory. Each file must define
    /// do_tests(); assertion failures are collected by the harness object
    /// "/adm/obj/test_harness" and reported per file.
    /// </summary>
    public int RunTest(string target)
    {
        string dir = Path.IsPathRooted(target) ? target : Path.Combine(Config.MudlibDirectory, target);
        if (!Directory.Exists(dir))
        {
            Console.Error.WriteLine("neolith-sharp: test directory not found: " + dir);
            return 2;
        }
        var files = Directory.GetFiles(dir, "*.lpc", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(dir, "*.c", SearchOption.AllDirectories))
            .OrderBy(f => f, StringComparer.Ordinal).ToArray();
        // NeolithSharp harness, or FluffOS-style master (query_failures) when available.
        var master = Objects.MasterObject;
        bool fluffosMode = master != null && !master.Destructed &&
                           Interp.HasFunction(master, "query_failures") &&
                           Interp.HasFunction(master, "set_in_test_file");
        LpcObjectInstance harness = null;
        if (!fluffosMode)
        {
            try { harness = Objects.LoadObject("/adm/obj/test_harness"); }
            catch
            {
                fluffosMode = master != null && Interp.HasFunction(master, "query_failures");
            }
        }
        // Config scalars a test may mutate via set_config; restored per file
        // so one file's settings cannot leak into the next.
        var cfg0 = (Config.MaxEvalCost, Config.MaxCallDepth, Config.MaxArraySize,
            Config.MaxMappingSize, Config.MaxStringLength, Config.OldRangeBehavior,
            Config.MudlibErrorHandler, Config.SaneExplodeString,
            Config.ReversibleExplodeString, Config.TimeToCleanUp, Config.TimeToReset,
            Config.DefaultErrorMessage, Config.DefaultFailMessage);
        int passed = 0, failed = 0, errors = 0, skipped = 0;
        var failures = new List<string>();
        foreach (var file in files)
        {
            // Windows 列舉回傳反斜線路徑；先轉 LPC 的 / 再正規化，
            // 否則物件名變成 /\tests\foo 而找不到檔（Windows CI 首跑實抓）。
            string rel = Util.CanonicalPath("/" + Path.GetRelativePath(Config.MudlibDirectory, file)
                .Replace('\\', '/')) ?? file;
            LpcObjectInstance obj;
            try { obj = Objects.LoadObject(rel); }
            catch (Exception e)
            {
                errors++;
                failures.Add(rel + ": COMPILE ERROR: " + e.Message);
                continue;
            }
            if (!Interp.HasFunction(obj, "do_tests"))
            {
                // Helper file (shadow/light/talker fixtures): not a test.
                skipped++;
                Objects.Destruct(obj);
                continue;
            }
            if (fluffosMode) Interp.CallFunctionSafe(master, "set_in_test_file", new LpcInt(1));
            else Interp.CallFunctionSafe(harness, "set_test_file", new LpcString(rel));
            try
            {
                Interp.EvalCost = 0;
                Interp.MasterExecuting = fluffosMode;
                try { Interp.CallFunction(obj, "do_tests"); }
                finally { Interp.MasterExecuting = false; }
                passed++;
            }
            catch (Exception e)
            {
                errors++;
                failures.Add(rel + ": ERROR: " + e.Message);
            }
            finally
            {
                // Drain microtasks and hold the run open for declared latches.
                (Config.MaxEvalCost, Config.MaxCallDepth, Config.MaxArraySize,
                 Config.MaxMappingSize, Config.MaxStringLength, Config.OldRangeBehavior,
                 Config.MudlibErrorHandler, Config.SaneExplodeString,
                 Config.ReversibleExplodeString, Config.TimeToCleanUp, Config.TimeToReset,
                 Config.DefaultErrorMessage, Config.DefaultFailMessage) = cfg0;
                Interp.EvalCost = 0;
                Interp.MaxEvalCost = Config.MaxEvalCost;
                {
                    var drainDeadline = Environment.TickCount64 + 8000;
                    while ((Interp.MicrotaskCount > 0 || Interp.PendingYields.Count > 0) &&
                           Environment.TickCount64 < drainDeadline)
                    {
                        Loop.RunOnce();
                        Interp.DrainMicrotasks();
                    }
                }
                if (fluffosMode && Interp.HasFunction(master, "query_latches"))
                {
                    var deadline = Environment.TickCount64 + 8000;
                    while (Environment.TickCount64 < deadline)
                    {
                        var latches = Interp.CallFunction(master, "query_latches") as LpcArray;
                        if (latches == null || latches.Length == 0) break;
                        Loop.RunOnce();
                        Interp.DrainMicrotasks();
                        System.Threading.Thread.Sleep(5);
                    }
                    var left = Interp.CallFunction(master, "query_latches") as LpcArray;
                    if (left != null && left.Length > 0 && Interp.HasFunction(master, "expire_latches"))
                        Interp.CallFunctionSafe(master, "expire_latches");
                }
                // One more loop turn after the latches: work queued by the
                // last delivery (e.g. pending async_yields) settles here,
                // not inside the next file.
                {
                    var drainDeadline = Environment.TickCount64 + 8000;
                    while ((Interp.MicrotaskCount > 0 || Interp.PendingYields.Count > 0) &&
                           Environment.TickCount64 < drainDeadline)
                    {
                        Loop.RunOnce();
                        Interp.DrainMicrotasks();
                    }
                }
                if (fluffosMode) Interp.CallFunctionSafe(master, "set_in_test_file", new LpcInt(0));
            }
            Objects.Destruct(obj);
        }
        var collector = fluffosMode ? master : harness;
        var misses = Interp.CallFunction(collector, "query_failures") as LpcArray;
        int checks = (int)Values.ToLong(Interp.CallFunction(collector, "query_num_checks"));
        Console.WriteLine();
        Console.WriteLine("===== " + Config.MudName + " test summary =====");
        Console.WriteLine("files: " + (files.Length - skipped) + "  passed: " + passed + "  errors: " + errors + "  checks: " + checks + (skipped > 0 ? "  skipped(helpers): " + skipped : ""));
        if (misses != null && misses.Length > 0)
        {
            Console.WriteLine("failed checks: " + misses.Length);
            foreach (var m in misses.Items) Console.WriteLine("  FAIL " + Values.ToText(m));
        }
        foreach (var f in failures) Console.WriteLine("  " + f);
        bool ok = errors == 0 && (misses == null || misses.Length == 0);
        Console.WriteLine(ok ? "ALL TESTS PASSED" : "TESTS FAILED");
        return ok ? 0 : 1;
    }
}

/// <summary>Stand-in socket for console mode: output to the terminal, input from stdin.</summary>
public sealed class LocalConsoleSocket
{
}
