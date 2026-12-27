namespace NeolithSharp.Driver;

/// <summary>
/// Runtime configuration, read from the "name : value" config file
/// (the same format FluffOS and Neolith use).
/// </summary>
public sealed class Config
{
    public string MudName = "Neolith";
    public string MudIp = "0.0.0.0";
    public int Port;
    public string MudlibDirectory = "";
    /// <summary>Config file this was loaded from (full path).</summary>
    public string ConfigFilePath = "";
    /// <summary>True when the configured mudlib directory did not
    /// exist and the root was inferred from the config location
    /// (legacy libs ship absolute paths from the author's machine,
    /// e.g. adm/etc/config.ES2 pointing at /home/someone/es2).
    /// Inference only fires when the candidate root actually
    /// contains the configured master file, so a genuinely wrong
    /// config still fails loudly instead of booting the wrong lib.</summary>
    public bool MudlibDirectoryInferred;
    public string ConfiguredMudlibDirectory = "";
    public string BinaryDirectory = "";
    public string MasterFile = "/single/master";
    public string SimulEfunFile = "/adm/simul_efun";
    public string LogDirectory = "/log";
    public string IncludeDirectories = "/include";
    public string GlobalIncludeFile = "";
    public string DefaultFailMessage = "What?";
    public string DefaultErrorMessage = "";
    public int TimeToCleanUp = 1200;
    public int TimeToReset = 1800;
    public int MaxEvalCost = 3000000;
    public int MaxCallDepth = 100;
    public int MaxBits = 1200;
    public int MaxArraySize = 10000;
    public int MaxMappingSize = 100000;
    public bool OldRangeBehavior;
    public bool MudlibErrorHandler = true;
    public bool SaneExplodeString = true;
    public bool ReversibleExplodeString;
    public int MaxByteTransfer = 655360;
    public int MaxStringLength = 0;
    public int MaxLocalVariables = 0;
    public int HeartBeatInterval = 2;
    public int SaveBinaryMode = 2;
    public int MaxObjects = 0;
    public int ResetInterval = 1800;
    public bool NoAnsi = false;
    public bool NoIac = false;
    public bool StripCr = false;
    public bool EnableCommands = true;
    /// <summary>Source file charset: utf-8 (default), gbk, gb2312, big5,
    /// or auto (strict UTF-8, falling back to GBK). Legacy commercial
    /// libs (e.g. GBK-encoded) set this instead of transcoding the tree.</summary>
    public string SourceCharset = "utf-8";
    /// <summary>Opt-in legacy compat efun sets, comma-separated
    /// (currently "dhzg"). Default off: the FluffOS efun surface and
    /// testsuite counts stay untouched unless a lib asks for it.</summary>
    public string CompatEfuns = "";
    /// <summary>Extra predefined string macros, "NAME=value,NAME2"
    /// (bare NAME expands to the mud name). Legacy drivers baked
    /// game-name macros into the binary; this keeps them in config.</summary>
    public string PredefinedMacros = "";
    /// <summary>FluffOS "websocket http dir": static dir served on the
    /// websocket external port for plain HTTP GETs (relative to mudlib).</summary>
    public string WebsocketHttpDir = "";
    /// <summary>健康探針間隔秒數（0 停用探針與 watchdog）。</summary>
    public int HealthProbeInterval = 5;
    /// <summary>主迴圈無心跳達此秒數算硬故障一擊（0 停用硬故障判定，
    /// 只記軟故障）。預設 600 對齊 xd runboot 軟故障升級形狀，
    /// 長 preload（dhzg/RO 整樹）不在 server 迴圈內，不受影響。</summary>
    public int WatchdogStallSeconds = 600;
    /// <summary>連續硬故障擊數達此值觸發安全停機屏障。</summary>
    public int WatchdogStrikes = 3;
    /// <summary>屏障觸發後等主迴圈乾淨停機的寬限秒數，逾時 exit 70。</summary>
    public int WatchdogGraceSeconds = 30;
    /// <summary>開機自檢報告（master/simul/efun/preload/port 等）。</summary>
    public bool BootSelfCheck = true;

    /// <summary>Read an LPC source/include file honouring SourceCharset.</summary>
    public string ReadSource(string path)
    {
        var bytes = System.IO.File.ReadAllBytes(path);
        string cs = (SourceCharset ?? "utf-8").Trim().ToLowerInvariant();
        if (Efuns.CharsetTables.IsTableCharset(cs))
            return Efuns.CharsetTables.Decode(bytes, cs);
        if (cs == "auto")
        {
            try { return new System.Text.UTF8Encoding(false, true).GetString(bytes); }
            catch (System.Text.DecoderFallbackException)
            { return Efuns.CharsetTables.Decode(bytes, "gbk"); }
        }
        return System.Text.Encoding.UTF8.GetString(bytes);
    }
    readonly List<(string Kind, int Port, string Options)> _ports = new();

    public Dictionary<string, string> Raw = new(StringComparer.OrdinalIgnoreCase);

    public string MudlibFile(string path) => System.IO.Path.Combine(MudlibDirectory, path.TrimStart('/'));

    public IEnumerable<(string Kind, int Port, string Options)> ExternalPorts()
    {
        if (Port > 0) yield return ("telnet", Port, "");
        foreach (var p in _ports) yield return p;
    }

    /// <summary>Parse a config file; unknown keys are kept in Raw and ignored.</summary>
    public static Config Load(string path)
    {
        var cfg = new Config();
        string[] lines;
        try { lines = System.IO.File.ReadAllLines(path); }
        catch (System.Exception e) { throw new DriverException("Could not read config file " + path + ": " + e.Message); }

        foreach (var rawLine in lines)
        {
            var line = rawLine;
            int hash = line.IndexOf('#');
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                if (line[i] == '"') quoted = !quoted;
                else if (line[i] == '#' && !quoted) { line = line.Substring(0, i); break; }
            }
            line = line.Trim();
            if (line.Length == 0) continue;
            int colon = line.IndexOf(':');
            if (colon < 0) continue;
            string key = line.Substring(0, colon).Trim().ToLowerInvariant();
            string value = line.Substring(colon + 1).Trim();
            cfg.Raw[key] = value;
            cfg.Apply(key, value);
        }
        if (cfg.MudlibDirectory.Length == 0) cfg.MudlibDirectory = ".";
        // Relative mudlib paths are relative to the config file, not the process cwd.
        string configDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? ".";
        cfg.ConfigFilePath = System.IO.Path.GetFullPath(path);
        cfg.ConfiguredMudlibDirectory = cfg.MudlibDirectory;
        cfg.MudlibDirectory = System.IO.Path.GetFullPath(System.IO.Path.Combine(configDir, cfg.MudlibDirectory));
        if (!System.IO.Directory.Exists(cfg.MudlibDirectory))
        {
            // Legacy shape: config lives inside the mudlib
            // (adm/etc/config.* or the lib root) but "mudlib
            // directory" is a stale absolute path from another
            // machine. Infer the root from the config location,
            // but only when that root really holds the master
            // file this config names.
            foreach (string candidate in MudlibRootCandidates(configDir))
            {
                if (HasMasterFile(candidate, cfg.MasterFile))
                {
                    cfg.MudlibDirectory = candidate;
                    cfg.MudlibDirectoryInferred = true;
                    break;
                }
            }
        }
        if (cfg.IncludeDirectories.Length == 0) cfg.IncludeDirectories = "/include";
        return cfg;
    }

    static System.Collections.Generic.IEnumerable<string> MudlibRootCandidates(string configDir)
    {
        // adm/etc/config.* -> lib root is two levels up.
        string parent = System.IO.Path.GetDirectoryName(configDir);
        string grand = parent == null ? null : System.IO.Path.GetDirectoryName(parent);
        if (grand != null &&
            string.Equals(System.IO.Path.GetFileName(configDir), "etc",
                System.StringComparison.OrdinalIgnoreCase) &&
            string.Equals(System.IO.Path.GetFileName(parent), "adm",
                System.StringComparison.OrdinalIgnoreCase))
            yield return grand;
        // config at (or one level below) the lib root.
        yield return configDir;
        if (parent != null) yield return parent;
    }

    static bool HasMasterFile(string root, string masterFile)
    {
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(masterFile))
            return false;
        string rel = masterFile.TrimStart('/');
        foreach (string ext in new[] { "", ".c", ".lpc" })
            if (System.IO.File.Exists(System.IO.Path.Combine(root, rel + ext)))
                return true;
        return false;
    }

    private void Apply(string key, string value)
    {
        var ext = System.Text.RegularExpressions.Regex.Match(key, @"^external_port_(\d+)(_tls)?$");
        if (ext.Success)
        {
            if (ext.Groups[2].Success)
            {
                if (_ports.Count > 0) _ports[^1] = (_ports[^1].Kind, _ports[^1].Port, "tls");
            }
            else
            {
                var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[1], out int p)) _ports.Add((parts[0], p, ""));
            }
            return;
        }
        switch (key)
        {
            case "name": MudName = value; break;
            case "mud ip": MudIp = value; break;
            case "port number": int.TryParse(value, out Port); break;
            case "mudlib directory": MudlibDirectory = value; break;
            case "binary directory": BinaryDirectory = value; break;
            case "master file": MasterFile = value; break;
            case "simulated efun file": SimulEfunFile = value; break;
            case "log directory": LogDirectory = value; break;
            case "include directories": IncludeDirectories = value; break;
            case "global include file": GlobalIncludeFile = value; break;
            case "default fail message": DefaultFailMessage = value; break;
            case "default error message": DefaultErrorMessage = value; break;
            case "time to clean up": int.TryParse(value, out TimeToCleanUp); break;
            case "time to reset": int.TryParse(value, out TimeToReset); break;
            case "maximum evaluation cost": int.TryParse(value, out MaxEvalCost); break;
            case "maximum call depth": int.TryParse(value, out MaxCallDepth); break;
            case "maximum bits in a bitfield": int.TryParse(value, out MaxBits); break;
            case "maximum array size": int.TryParse(value, out MaxArraySize); break;
            case "maximum byte transfer": int.TryParse(value, out MaxByteTransfer); break;
            case "maximum string length": int.TryParse(value, out MaxStringLength); break;
            case "maximum local variables": int.TryParse(value, out MaxLocalVariables); break;
            case "heartbeat interval": int.TryParse(value, out HeartBeatInterval); break;
            case "save binary mode": int.TryParse(value, out SaveBinaryMode); break;
            case "no ansi": NoAnsi = value != "0"; break;
            case "no iac": NoIac = value != "0"; break;
            case "strip cr": StripCr = value != "0"; break;
            case "enable commands": EnableCommands = value != "0"; break;
            case "source charset": SourceCharset = value; break;
            case "compat efuns": CompatEfuns = value; break;
            case "predefined macros": PredefinedMacros = value; break;
            case "websocket http dir": WebsocketHttpDir = value; break;
            case "health probe interval": int.TryParse(value, out HealthProbeInterval); break;
            case "watchdog stall seconds": int.TryParse(value, out WatchdogStallSeconds); break;
            case "watchdog strikes": int.TryParse(value, out WatchdogStrikes); break;
            case "watchdog grace seconds": int.TryParse(value, out WatchdogGraceSeconds); break;
            case "boot self check": BootSelfCheck = value != "0"; break;
            case "maximum objects": int.TryParse(value, out MaxObjects); break;
            case "sane explode string": SaneExplodeString = value != "0"; break;
            case "reversible explode string": ReversibleExplodeString = value != "0"; break;
            case "mudlib error handler": MudlibErrorHandler = value != "0"; break;
            case "maximum mapping size": int.TryParse(value, out MaxMappingSize); break;
            case "heartbeat interval msec": int.TryParse(value, out HeartBeatInterval); break;
            default:
                if (key.StartsWith("external_port_"))
                {
                    // "websocket 4001" / "telnet 4003" / "4002"
                    var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    string kind = "telnet"; int port = 0; string options = "";
                    for (int i = 0; i < parts.Length; i++)
                    {
                        if (parts[i] == "telnet" || parts[i] == "websocket" || parts[i] == "ascii" || parts[i] == "binary" || parts[i] == "Mud")
                        {
                            kind = parts[i] == "websocket" ? "websocket" : "telnet";
                        }
                        else if (int.TryParse(parts[i], out var p)) port = p;
                        else options += parts[i] + " ";
                    }
                    if (port > 0) _ports.Add((kind, port, options.Trim()));
                }
                else if (key.EndsWith("_tls"))
                {
                    // TLS options for the matching external port; ignored by the plain listener.
                }
                break;
        }
    }

    /// <summary>The default config file contents, modelled on src/Config.example.</summary>
    public static string DefaultText => @"# Neolith-Sharp configuration (same format as FluffOS/Neolith)
name : Neolith-Sharp
mud ip : 0.0.0.0
port number : 4000
mudlib directory : .
master file : /single/master
simulated efun file : /adm/simul_efun
log directory : /log
include directories : /include
default fail message : What?
maximum evaluation cost : 3000000
maximum call depth : 100
";
}
