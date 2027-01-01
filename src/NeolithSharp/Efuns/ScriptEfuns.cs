using System.Globalization;
using System.Text;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// Generic NPC/dialogue script engine (see MMORPG.md "npc script 執行"):
/// a native lexer/parser/bytecode VM for the C-like script language most
/// MMORPG content ships in (statements, expressions, arrays, labels,
/// goto, switch, command calls). The driver owns only the language
/// mechanics -- parsing thousands of scripts is the hot path, so it is
/// native -- while every command's *meaning* is LPC: unknown calls are
/// dispatched to an LPC handler object, variable-prefix -> storage
/// mapping is LPC configuration, and dialogue packets are LPC's choice.
///
/// Dialogue is coroutine-shaped: when the LPC handler answers a command
/// with ([ "suspend": 1, "prompt": ... ]) the VM stops mid-expression
/// with its full state (frames, value stack, scope variables) kept in a
/// session; mmorpg_script_resume(session, value) continues it, the
/// value becoming the suspended call's result. Menu/input are language
/// primitives (label jump / variable assignment on resume) but still
/// dispatch to the handler so LPC decides how to ask the player.
///
/// No game-specific command or variable name lives here: mes/getitem/
/// warp/Zeny are all LPC handler/store concerns.
///
/// Variable references: every command call also hands the handler a
/// refs array (5th argument) describing which arguments were written
/// as plain variables / indexed variables in the source --
/// 0 for a value argument, ([ "name": ".@x", "index": -1 ]) for a
/// plain variable, ([ "name": ".@a", "index": i ]) for .@a[i]. The
/// handler may answer with a mapping carrying "refs":
/// ([ argument_index: new_value, ... ]); the engine writes those
/// values back into the caller's variables (coerced like an
/// assignment, arrays auto-vivify) before the call's own result is
/// pushed, suspended on, or ended with. Writing a non-variable
/// argument is a script error. Which commands use references, and
/// what they write, is entirely the LPC handler's configuration.
///
/// User-defined functions (the rAthena shape, kept generic): a script
/// compiled with ([ "name": "F_X", "function": 1 ]) registers in the
/// engine's global function table (name matched case-insensitively),
/// so any other script can reach it by callfunc "F_X", ... or by
/// calling it directly like a command, F_X(...); / F_X; -- the call
/// pushes a VM frame instead of dispatching to the LPC handler, so
/// dialogue suspension, getarg() and return values work across the
/// boundary. A `function Name { ... }` definition inside a script
/// body is a local function of that script only and shadows a global
/// function (and a handler command) of the same name within it;
/// resolution order is local, then global, then handler. Entering a
/// global function can swap variable stores per frame: the run
/// context's "call_stores" maps a lower-cased function name to a
/// store-name -> mapping table (e.g. the function's own NPC-variable
/// store for the "." prefix), which local functions and callsub
/// labels inherit from their caller frame.
///
/// Mappings (the LPC shape, added as the script bridge's first
/// step so NPC-script authors can grow into LPC): a literal
/// ([ key: value, ... ]) builds a real LpcMapping -- the same
/// value the LPC side uses, so a mapping stored in a variable
/// store is directly readable from LPC and vice versa. Indexing
/// generalises: var[key] reads/writes a mapping entry when the
/// variable holds a mapping (auto-vivifying one on a string-key
/// write to an unset variable), and keeps the legacy array
/// behaviour otherwise; chains nest (var["a"]["b"] = 1 vivifies
/// intermediate mappings). getmapsize/mapkeys/mapdelete are
/// language builtins; mapping + mapping is union (right wins,
/// neither operand mutated). This is an original implementation
/// of the shape only -- no upstream script-engine code.
/// </summary>
public static class ScriptEfuns
{
    public static void Register(EfunTable t)
    {
        t.Add("mmorpg_script_parse", (i, a) => ParseInfo(a));
        t.Add("mmorpg_script_compile", (i, a) => Compile(a));
        t.Add("mmorpg_script_compile_info", (i, a) => CompileInfo(a));
        t.Add("mmorpg_script_info", (i, a) => Info(a));
        t.Add("mmorpg_script_run", (i, a) => Run(i, a));
        t.Add("mmorpg_script_resume", (i, a) => Resume(i, a));
        t.Add("mmorpg_script_close", (i, a) => Close(a));
        t.Add("mmorpg_script_sessions", (i, a) => Sessions());
        t.Add("mmorpg_script_list", (i, a) => ListScripts());
        t.Add("mmorpg_script_register_function",
            (i, a) => RegisterFunction(a));
        t.Add("mmorpg_script_clear_functions",
            (i, a) => ClearFunctions());
        t.Add("mmorpg_script_functions", (i, a) => Functions());
        t.Add("mmorpg_script_current", (i, a) => Current(a));
        t.Add("mmorpg_brace_extract", (i, a) => BraceExtract(a));
    }

    // mmorpg_brace_extract(string *lines, int start) -> ({ body, next })
    // Generic braced-block extraction: the block was opened by a '{'
    // on the header line before `start`; scan lines natively (brace
    // counting, ignoring braces in strings and // comments) until the
    // matching close. body is the inner text, next is the index just
    // past the closing line (or lines.Length when unterminated).
    // Extracting thousands of script bodies char-by-char in LPC was
    // the whole-tree load bottleneck; this is the native hot path,
    // the header semantics stay in LPC.
    static LpcValue BraceExtract(LpcValue[] a)
    {
        if (a.Length < 2 || a[0] is not LpcArray lines)
            throw new LpcRuntimeException("mmorpg_brace_extract: expected (string *lines, int start)");
        int start = (int)Values.ToLong(a[1]);
        var body = new StringBuilder();
        int depth = 1;
        for (int li = start; li < lines.Items.Length; li++)
        {
            string bl = Values.ToText(lines.Items[li]);
            bool inStr = false;
            for (int j = 0; j < bl.Length; j++)
            {
                char ch = bl[j];
                if (inStr)
                {
                    if (ch == '\\') j++;
                    else if (ch == '"') inStr = false;
                }
                else if (ch == '"') inStr = true;
                else if (ch == '/' && j + 1 < bl.Length && bl[j + 1] == '/') break;
                else if (ch == '{') depth++;
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0)
                        return new LpcArray(new LpcValue[]
                            { new LpcString(body.ToString()), new LpcInt(li + 1) });
                }
            }
            body.Append(bl).Append('\n');
        }
        return new LpcArray(new LpcValue[]
            { new LpcString(body.ToString()), new LpcInt(lines.Items.Length) });
    }

    // ---------- registries ----------
    static readonly Dictionary<long, Program> Programs = new();
    static readonly Dictionary<string, long> ByName = new();
    // Global user-defined functions: lower-cased name -> program id.
    // Only scripts compiled/registered as functions land here, so a
    // direct call F_X(...) never reaches a placed NPC of that name.
    static readonly Dictionary<string, long> FunctionByName = new();
    static readonly Dictionary<long, Session> SessionMap = new();
    static long _nextProgram = 1, _nextSession = 1;

    sealed class ScriptError : Exception
    {
        public readonly int Line;
        public ScriptError(string msg, int line = 0) : base(msg) { Line = line; }
    }

    // ---------- efun entry points ----------

    static string SourceOf(LpcValue[] a, string what)
    {
        if (a.Length < 1 || a.Length > 2)
            throw new LpcRuntimeException(what + ": expected (source[, options])");
        return Encoding.UTF8.GetString(MmorpgEfuns.BytesOf(a[0]));
    }

    // mmorpg_script_parse(source) -> ([ ok, error, line, labels,
    // commands, instructions ]) ; never throws for bad source, so LPC
    // can survey a whole npc tree's parse rate. Registers nothing.
    static LpcValue ParseInfo(LpcValue[] a)
    {
        string src = SourceOf(a, "mmorpg_script_parse");
        var m = new LpcMapping();
        try
        {
            var prog = Compiler.Compile(src, "");
            m[new LpcString("ok")] = new LpcInt(1);
            m[new LpcString("error")] = new LpcString("");
            m[new LpcString("line")] = new LpcInt(0);
            m[new LpcString("labels")] = StrArray(prog.Labels.Keys.OrderBy(x => x));
            m[new LpcString("commands")] = StrArray(prog.Commands.OrderBy(x => x));
            m[new LpcString("functions")] =
                StrArray(prog.Functions.Keys.OrderBy(x => x));
            m[new LpcString("instructions")] = new LpcInt(prog.Code.Count);
        }
        catch (ScriptError e)
        {
            m[new LpcString("ok")] = LpcValue.Zero;
            m[new LpcString("error")] = new LpcString(e.Message);
            m[new LpcString("line")] = new LpcInt(e.Line);
            m[new LpcString("labels")] = LpcArray.Empty;
            m[new LpcString("commands")] = LpcArray.Empty;
            m[new LpcString("functions")] = LpcArray.Empty;
            m[new LpcString("instructions")] = LpcValue.Zero;
        }
        return m;
    }

    static LpcArray StrArray(IEnumerable<string> xs) =>
        new(xs.Select(x => (LpcValue)new LpcString(x)).ToArray());

    // Register a freshly compiled program under its name; with
    // isFunction it also enters the global function table (direct
    // calls and callfunc resolve there, case-insensitively).
    // Recompiling the same name replaces the registry entries.
    static long RegisterProgram(Program prog, string name, bool isFunction)
    {
        long id = _nextProgram++;
        prog.Id = id;
        Programs[id] = prog;
        if (name != "")
        {
            ByName[name] = id;
            if (isFunction)
                FunctionByName[name.ToLowerInvariant()] = id;
        }
        return id;
    }

    static bool FunctionOption(LpcMapping opt, string name, string what)
    {
        bool isFunction = Truthy(MmorpgEfuns.Get(opt, "function"));
        if (isFunction && name == "")
            throw new LpcRuntimeException(what +
                ": \"function\" option needs a \"name\"");
        return isFunction;
    }

    // mmorpg_script_compile(source[, ([ "name": "Guide" ])]) -> id
    // A named script can be reached by callfunc "Guide", ... from other
    // scripts; with ([ "function": 1 ]) it also registers as a global
    // user-defined function callable directly by name. Parse errors
    // throw with the source line.
    static LpcValue Compile(LpcValue[] a)
    {
        string src = SourceOf(a, "mmorpg_script_compile");
        var opt = MmorpgEfuns.OptMap(a, 1, "mmorpg_script_compile");
        MmorpgEfuns.CheckKeys(opt, "mmorpg_script_compile",
            "name", "function");
        string name = MmorpgEfuns.GetStr(opt, "name", "", "mmorpg_script_compile");
        bool isFunction = FunctionOption(opt, name, "mmorpg_script_compile");
        Program prog;
        try { prog = Compiler.Compile(src, name); }
        catch (ScriptError e)
        {
            throw new LpcRuntimeException("mmorpg_script_compile" +
                (name != "" ? " (" + name + ")" : "") + ": line " + e.Line +
                ": " + e.Message);
        }
        return new LpcInt(RegisterProgram(prog, name, isFunction));
    }

    // mmorpg_script_compile_info(source[, options]) -> mapping like
    // mmorpg_script_parse plus "id" (0 on parse failure, never throws
    // for bad source). One parse instead of parse+compile: whole-tree
    // boot compiles ~10k scripts.
    static LpcValue CompileInfo(LpcValue[] a)
    {
        string src = SourceOf(a, "mmorpg_script_compile_info");
        var opt = MmorpgEfuns.OptMap(a, 1, "mmorpg_script_compile_info");
        MmorpgEfuns.CheckKeys(opt, "mmorpg_script_compile_info",
            "name", "function");
        string name = MmorpgEfuns.GetStr(opt, "name", "", "mmorpg_script_compile_info");
        bool isFunction = FunctionOption(opt, name,
            "mmorpg_script_compile_info");
        var m = new LpcMapping();
        try
        {
            var prog = Compiler.Compile(src, name);
            long id = RegisterProgram(prog, name, isFunction);
            m[new LpcString("ok")] = new LpcInt(1);
            m[new LpcString("id")] = new LpcInt(id);
            m[new LpcString("error")] = new LpcString("");
            m[new LpcString("line")] = new LpcInt(0);
            m[new LpcString("labels")] = StrArray(prog.Labels.Keys.OrderBy(x => x));
            m[new LpcString("commands")] = StrArray(prog.Commands.OrderBy(x => x));
            m[new LpcString("functions")] =
                StrArray(prog.Functions.Keys.OrderBy(x => x));
            m[new LpcString("instructions")] = new LpcInt(prog.Code.Count);
        }
        catch (ScriptError e)
        {
            m[new LpcString("ok")] = LpcValue.Zero;
            m[new LpcString("id")] = LpcValue.Zero;
            m[new LpcString("error")] = new LpcString(e.Message);
            m[new LpcString("line")] = new LpcInt(e.Line);
            m[new LpcString("labels")] = LpcArray.Empty;
            m[new LpcString("commands")] = LpcArray.Empty;
            m[new LpcString("functions")] = LpcArray.Empty;
            m[new LpcString("instructions")] = LpcValue.Zero;
        }
        return m;
    }

    static Program ProgramOf(LpcValue v, string what)
    {
        long id = Values.ToLong(v);
        if (!Programs.TryGetValue(id, out var p))
            throw new LpcRuntimeException(what + ": unknown script id " + id);
        return p;
    }

    static LpcValue Info(LpcValue[] a)
    {
        if (a.Length != 1) throw new LpcRuntimeException("mmorpg_script_info: expected (id)");
        var p = ProgramOf(a[0], "mmorpg_script_info");
        var m = new LpcMapping();
        m[new LpcString("id")] = new LpcInt(p.Id);
        m[new LpcString("name")] = new LpcString(p.Name);
        m[new LpcString("labels")] = StrArray(p.Labels.Keys.OrderBy(x => x));
        m[new LpcString("commands")] = StrArray(p.Commands.OrderBy(x => x));
        m[new LpcString("functions")] =
            StrArray(p.Functions.Keys.OrderBy(x => x));
        m[new LpcString("instructions")] = new LpcInt(p.Code.Count);
        return m;
    }

    static LpcValue ListScripts() =>
        new LpcArray(Programs.Keys.OrderBy(x => x)
            .Select(x => (LpcValue)new LpcInt(x)).ToArray());

    static LpcValue Sessions() =>
        new LpcArray(SessionMap.Keys.OrderBy(x => x)
            .Select(x => (LpcValue)new LpcInt(x)).ToArray());

    // mmorpg_script_register_function(name, id) -> 1: enter an already
    // compiled script in the global function table (replacing any
    // previous registration of the name, case-insensitively).
    static LpcValue RegisterFunction(LpcValue[] a)
    {
        if (a.Length != 2)
            throw new LpcRuntimeException(
                "mmorpg_script_register_function: expected (name, id)");
        string name = Values.ToText(a[0]);
        if (name == "")
            throw new LpcRuntimeException(
                "mmorpg_script_register_function: empty name");
        var prog = ProgramOf(a[1], "mmorpg_script_register_function");
        FunctionByName[name.ToLowerInvariant()] = prog.Id;
        return new LpcInt(1);
    }

    // mmorpg_script_clear_functions() -> count cleared. Whole-tree
    // reloads clear first so a function removed from the tree stops
    // resolving instead of lingering from the previous load.
    static LpcValue ClearFunctions()
    {
        int n = FunctionByName.Count;
        FunctionByName.Clear();
        return new LpcInt(n);
    }

    // mmorpg_script_functions() -> ([ lower_name: script_id, ... ])
    static LpcValue Functions()
    {
        var m = new LpcMapping();
        foreach (var kv in FunctionByName.OrderBy(x => x.Key))
            m[new LpcString(kv.Key)] = new LpcInt(kv.Value);
        return m;
    }

    // mmorpg_script_current(session) -> ([ "id":, "name":,
    // "function": ]) for the session's top frame (function = the
    // user-defined function being executed, "" at script top level),
    // or 0 when the session is unknown/finished. Handlers use this
    // to answer "which script is running" inside a function call.
    static LpcValue Current(LpcValue[] a)
    {
        if (a.Length != 1)
            throw new LpcRuntimeException(
                "mmorpg_script_current: expected (session)");
        if (!SessionMap.TryGetValue(Values.ToLong(a[0]), out var s) ||
            s.Frames.Count == 0)
            return LpcValue.Zero;
        var f = s.Frames[^1];
        var m = new LpcMapping();
        m[new LpcString("id")] = new LpcInt(f.Prog.Id);
        m[new LpcString("name")] = new LpcString(f.Prog.Name);
        m[new LpcString("function")] =
            new LpcString(f.FunctionName ?? "");
        return m;
    }

    static LpcValue Close(LpcValue[] a)
    {
        if (a.Length != 1) throw new LpcRuntimeException("mmorpg_script_close: expected (session)");
        return new LpcInt(SessionMap.Remove(Values.ToLong(a[0])) ? 1 : 0);
    }

    // mmorpg_script_run(id, handler, context) -> result mapping
    // context: ([
    //   "vars":      ([ store_name: mapping, ... ])  variable stores,
    //                mutated in place (persistence is LPC's job)
    //   "prefixes":  ([ ".@": "scope", "@": "char_temp", "": "char",
    //                   "#": "account", "$": "global", ... ])
    //                longest prefix wins; "scope" is the reserved
    //                per-call-frame store owned by the engine
    //   "constants": ([ "Job_Novice": 0, ... ]) read-only bare names
    //   "data":      any value, handed to the handler untouched
    //   "handler_fn": handler function name ("script_command")
    //   "entry":     label to start at ("" = top; e.g. "OnInit")
    //   "args":      ({ ... }) for getarg()/getargcount()
    //   "max_steps": instruction budget per segment (100000)
    //   "call_stores": ([ lower_function_name:
    //                     ([ store_name: mapping, ... ]), ... ])
    //                per-function variable-store overrides applied
    //                while that global function executes
    // ])
    // Handler: handler->script_command(session, name, args, data, refs)
    // (refs: per-argument variable-reference metadata, see class
    // comment; handlers that do not declare the 5th parameter simply
    // never see it) returns a plain value, or a mapping with keys:
    //   "suspend": 1 (+ "prompt": anything) -- pause until resume
    //   "end": 1 (+ "value": v)             -- terminate the script
    //   "error": "msg"                      -- script error
    //   "value": v                          -- wrapped return value
    //   "refs": ([ arg_index: v, ... ])     -- write v back into the
    //                                          variable that argument
    //                                          was written as
    // Result: ([ "status": "suspended"/"ended"/"error", "session": id,
    //            "prompt": ..., "value": ..., "error": "..." ])
    static LpcValue Run(Interpreter interp, LpcValue[] a)
    {
        if (a.Length != 3)
            throw new LpcRuntimeException("mmorpg_script_run: expected (id, handler, context)");
        var prog = ProgramOf(a[0], "mmorpg_script_run");
        var handler = interp.Objects.ObjectFromValue(a[1])
            ?? throw new LpcRuntimeException("mmorpg_script_run: handler must be an object");
        var ctx = a[2] as LpcMapping
            ?? throw new LpcRuntimeException("mmorpg_script_run: context must be a mapping");
        MmorpgEfuns.CheckKeys(ctx, "mmorpg_script_run",
            "vars", "prefixes", "constants", "data", "handler_fn",
            "entry", "args", "max_steps", "call_stores");
        var s = new Session
        {
            Id = _nextSession++,
            Handler = handler,
            HandlerFn = MmorpgEfuns.GetStr(ctx, "handler_fn", "script_command", "mmorpg_script_run"),
            Data = MmorpgEfuns.Has(ctx, "data") ? MmorpgEfuns.Get(ctx, "data") : LpcValue.Zero,
            MaxSteps = MmorpgEfuns.GetInt(ctx, "max_steps", 100000, "mmorpg_script_run"),
        };
        if (MmorpgEfuns.Get(ctx, "vars") is LpcMapping vars)
            foreach (var kv in vars.Entries())
                if (kv.Key is LpcString k && kv.Value is LpcMapping store)
                    s.Stores[k.ToString()] = store;
        if (MmorpgEfuns.Get(ctx, "prefixes") is LpcMapping prefixes)
            foreach (var kv in prefixes.Entries())
                if (kv.Key is LpcString k && kv.Value is LpcString v)
                    s.Prefixes.Add((k.ToString(), v.ToString()));
        s.Prefixes.Sort((x, y) => y.Prefix.Length.CompareTo(x.Prefix.Length));
        if (MmorpgEfuns.Get(ctx, "constants") is LpcMapping constants)
            s.Constants = constants;
        if (MmorpgEfuns.Get(ctx, "call_stores") is LpcMapping callStores)
            foreach (var kv in callStores.Entries())
                if (kv.Key is LpcString fn && kv.Value is LpcMapping stores)
                {
                    var overrides = new Dictionary<string, LpcMapping>();
                    foreach (var sv in stores.Entries())
                        if (sv.Key is LpcString sn &&
                            sv.Value is LpcMapping store)
                            overrides[sn.ToString()] = store;
                    s.CallStores[fn.ToString().ToLowerInvariant()] =
                        overrides;
                }
        string entry = MmorpgEfuns.GetStr(ctx, "entry", "", "mmorpg_script_run");
        int pc = 0;
        if (entry != "" && !prog.Labels.TryGetValue(entry, out pc))
            throw new LpcRuntimeException("mmorpg_script_run: no label \"" + entry +
                "\" in script " + (prog.Name != "" ? prog.Name : prog.Id.ToString()));
        var args = MmorpgEfuns.Get(ctx, "args") is LpcArray arr
            ? arr.Items : Array.Empty<LpcValue>();
        s.Frames.Add(new Frame { Prog = prog, Pc = pc, Args = args });
        SessionMap[s.Id] = s;
        return Execute(interp, s);
    }

    // mmorpg_script_resume(session, value) -> result mapping (as run).
    // For a menu suspension value is the 1-based choice; for input it
    // is the entered value; otherwise it becomes the suspended
    // command call's return value.
    static LpcValue Resume(Interpreter interp, LpcValue[] a)
    {
        if (a.Length != 2)
            throw new LpcRuntimeException("mmorpg_script_resume: expected (session, value)");
        long id = Values.ToLong(a[0]);
        if (!SessionMap.TryGetValue(id, out var s) || !s.Suspended)
            throw new LpcRuntimeException("mmorpg_script_resume: session " + id + " is not suspended");
        s.Suspended = false;
        var frame = s.Frames[^1];
        switch (s.PendingKind)
        {
            case "menu":
            {
                long choice = Values.ToLong(a[1]);
                if (choice < 1 || choice > s.PendingLabels.Count)
                    return Fail(s, "menu choice " + choice + " out of range");
                string label = s.PendingLabels[(int)choice - 1];
                if (label != null)
                {
                    if (!frame.Prog.Labels.TryGetValue(label, out int addr))
                        return Fail(s, "menu label \"" + label + "\" not found");
                    frame.Pc = addr;
                }
                break;
            }
            case "input":
                SetVar(s, frame, s.PendingTarget, a[1]);
                s.Stack.Add(GetVar(s, frame, s.PendingTarget));
                break;
            default:
                s.Stack.Add(a[1]);
                break;
        }
        s.PendingKind = null;
        s.PendingLabels = null;
        s.PendingTarget = null;
        return Execute(interp, s);
    }

    static LpcValue Fail(Session s, string msg)
    {
        SessionMap.Remove(s.Id);
        var m = new LpcMapping();
        m[new LpcString("status")] = new LpcString("error");
        m[new LpcString("session")] = new LpcInt(s.Id);
        m[new LpcString("error")] = new LpcString(msg);
        m[new LpcString("value")] = LpcValue.Zero;
        m[new LpcString("prompt")] = LpcValue.Zero;
        return m;
    }

    static LpcValue Result(Session s, string status, LpcValue value, LpcValue prompt, string error)
    {
        var m = new LpcMapping();
        m[new LpcString("status")] = new LpcString(status);
        m[new LpcString("session")] = new LpcInt(s.Id);
        m[new LpcString("value")] = value ?? LpcValue.Zero;
        m[new LpcString("prompt")] = prompt ?? LpcValue.Zero;
        m[new LpcString("error")] = new LpcString(error ?? "");
        return m;
    }

    // ---------- VM ----------
    sealed class Frame
    {
        public Program Prog;
        public int Pc;
        public LpcValue[] Args = Array.Empty<LpcValue>();
        public readonly Dictionary<string, LpcValue> Scope = new();
        // User-defined function this frame executes ("" at top level
        // or in a callsub label of the entry script).
        public string FunctionName = "";
        // Variable-store overrides for this frame (a global
        // function's own stores); local functions/callsub inherit
        // the caller's, null means the session stores apply.
        public Dictionary<string, LpcMapping> StoreOverrides;
    }

    sealed class Session
    {
        public long Id;
        public LpcObjectInstance Handler;
        public string HandlerFn;
        public LpcValue Data;
        public long MaxSteps;
        public readonly Dictionary<string, LpcMapping> Stores = new();
        // lower function name -> store overrides (context call_stores)
        public readonly Dictionary<string,
            Dictionary<string, LpcMapping>> CallStores = new();
        public readonly List<(string Prefix, string Store)> Prefixes = new();
        public LpcMapping Constants;
        public readonly List<Frame> Frames = new();
        public readonly List<LpcValue> Stack = new();
        public bool Suspended;
        public string PendingKind;          // menu / input / command
        public List<string> PendingLabels;  // menu: label per option (null = fall through)
        public string PendingTarget;        // input: variable name
    }

    static (string Store, string Prefix) ResolveStore(Session s, string name)
    {
        foreach (var (prefix, store) in s.Prefixes)
            if (prefix == "" || name.StartsWith(prefix, StringComparison.Ordinal))
                return (store, prefix);
        return (null, null);
    }

    static bool IsStringVar(string name) => name.EndsWith("$", StringComparison.Ordinal);
    static LpcValue DefaultOf(string name) =>
        IsStringVar(name) ? new LpcString("") : LpcValue.Zero;

    static LpcValue CoerceFor(string name, LpcValue v)
    {
        if (v is LpcArray or LpcMapping) return v;
        if (IsStringVar(name))
            return v is LpcString ? v : new LpcString(Values.ToText(v));
        return v switch
        {
            LpcInt or LpcFloat => v,
            LpcString str => new LpcInt(ParseAtoi(str.ToString())),
            _ => LpcValue.Zero,
        };
    }

    static long ParseAtoi(string s)
    {
        s = s.Trim();
        int i = 0; bool neg = false;
        if (i < s.Length && (s[i] == '-' || s[i] == '+')) { neg = s[i] == '-'; i++; }
        long v = 0; bool any = false;
        while (i < s.Length && char.IsAsciiDigit(s[i])) { v = v * 10 + (s[i] - '0'); i++; any = true; }
        return any ? (neg ? -v : v) : 0;
    }

    // The mapping backing a store for this frame: a global
    // function's overrides win over the session stores.
    static bool StoreMap(Session s, Frame f, string store,
        out LpcMapping map)
    {
        if (f.StoreOverrides != null &&
            f.StoreOverrides.TryGetValue(store, out map))
            return true;
        return s.Stores.TryGetValue(store, out map);
    }

    static LpcValue GetVar(Session s, Frame f, string name)
    {
        var (store, prefix) = ResolveStore(s, name);
        if (store == null)
            throw new ScriptError("no storage configured for variable \"" + name + "\"");
        if (store == "scope")
            return f.Scope.TryGetValue(name, out var sv) ? sv : DefaultOf(name);
        if (!StoreMap(s, f, store, out var map))
            throw new ScriptError("variable store \"" + store + "\" (for \"" + name + "\") not provided");
        var v = map[new LpcString(name)];
        if (v is not LpcUndefined) return v;
        // bare-name constants (LPC-supplied) read through when unset
        if (prefix == "" && s.Constants != null)
        {
            var c = s.Constants[new LpcString(name)];
            if (c is not LpcUndefined) return c;
        }
        return DefaultOf(name);
    }

    static void SetVar(Session s, Frame f, string name, LpcValue v)
    {
        var (store, _) = ResolveStore(s, name);
        if (store == null)
            throw new ScriptError("no storage configured for variable \"" + name + "\"");
        v = CoerceFor(name, v);
        if (store == "scope") { f.Scope[name] = v; return; }
        if (!StoreMap(s, f, store, out var map))
            throw new ScriptError("variable store \"" + store + "\" (for \"" + name + "\") not provided");
        map[new LpcString(name)] = v;
    }

    // Array variable auto-vivifies on indexed write (grows with defaults).
    static LpcArray EnsureArray(Session s, Frame f, string name, int minSize)
    {
        var cur = GetVar(s, f, name);
        if (cur is LpcArray arr)
        {
            if (arr.Items.Length < minSize)
            {
                var grown = new LpcValue[minSize];
                Array.Copy(arr.Items, grown, arr.Items.Length);
                for (int i = arr.Items.Length; i < minSize; i++)
                    grown[i] = DefaultOf(name);
                arr.Items = grown;
                SetVarRaw(s, f, name, arr);
            }
            return arr;
        }
        var fresh = new LpcArray(minSize);
        for (int i = 0; i < minSize; i++) fresh.Items[i] = DefaultOf(name);
        SetVarRaw(s, f, name, fresh);
        return fresh;
    }

    static void SetVarRaw(Session s, Frame f, string name, LpcValue v)
    {
        var (store, _) = ResolveStore(s, name);
        if (store == "scope") { f.Scope[name] = v; return; }
        if (StoreMap(s, f, store, out var map))
            map[new LpcString(name)] = v;
    }

    // ---- mapping / container indexing ----
    // A key is any script value. Reads: mapping entry (missing ->
    // 0), array/string element for a numeric key, else 0 -- the
    // same forgiving shape as legacy array reads.
    static LpcValue IndexRead(LpcValue target, LpcValue key, int line)
    {
        if (target is LpcMapping map)
        {
            var v = map[key];
            return v is LpcUndefined ? LpcValue.Zero : v;
        }
        int idx = (int)Num(key);
        if (target is LpcArray arr)
            return idx >= 0 && idx < arr.Items.Length ? arr.Items[idx] : LpcValue.Zero;
        if (target is LpcString str)
            return idx >= 0 && idx < str.Length
                ? new LpcString(new[] { str.Bytes[idx] }) : new LpcString("");
        return LpcValue.Zero;
    }

    // Write value into a container under key; returns the stored
    // value. Mapping values are stored as-is (heterogeneous);
    // array elements keep the legacy variable-name coercion.
    static LpcValue StoreInto(LpcValue container, LpcValue key,
        LpcValue v, string varName, int line)
    {
        if (container is LpcMapping map)
        {
            map[key] = v;
            return v;
        }
        if (container is LpcArray arr)
        {
            int idx = (int)Num(key);
            if (idx < 0) throw new ScriptError("negative array index", line);
            if (arr.Items.Length < idx + 1)
            {
                var grown = new LpcValue[idx + 1];
                Array.Copy(arr.Items, grown, arr.Items.Length);
                for (int i = arr.Items.Length; i < grown.Length; i++)
                    grown[i] = varName != null ? DefaultOf(varName) : LpcValue.Zero;
                arr.Items = grown;
            }
            arr.Items[idx] = varName != null ? CoerceFor(varName, v) : v;
            return arr.Items[idx];
        }
        throw new ScriptError("index assignment on a non-mapping/array value", line);
    }

    // The container a variable holds for an indexed write,
    // auto-vivifying when unset/scalar: a string (or aggregate)
    // key makes a mapping, a numeric key keeps the legacy array.
    static LpcValue EnsureVarContainer(Session s, Frame f, string name,
        LpcValue key)
    {
        var cur = GetVar(s, f, name);
        if (cur is LpcMapping or LpcArray) return cur;
        LpcValue fresh = key is LpcString or LpcMapping or LpcArray
            ? new LpcMapping()
            : EnsureArray(s, f, name, (int)Num(key) + 1);
        if (fresh is LpcMapping) SetVarRaw(s, f, name, fresh);
        return fresh;
    }

    // Intermediate chain step var[k1][k2]...: the child container
    // under key, vivifying a fresh mapping when the slot is unset
    // or scalar (an existing array/mapping child is kept, so
    // .@m["a"] = {1,2}; .@m["a"][0] = 9; works as written).
    static LpcValue EnsureChild(LpcValue container, LpcValue key,
        string varName, int line)
    {
        var child = IndexRead(container, key, line);
        if (child is LpcMapping or LpcArray) return child;
        var fresh = new LpcMapping();
        StoreInto(container, key, fresh, varName, line);
        return fresh;
    }

    static bool Truthy(LpcValue v) => v switch
    {
        LpcInt i => i.Value != 0,
        LpcFloat fl => fl.Value != 0.0,
        LpcString str => str.Length > 0,
        // LPC shape: an empty mapping/array is false
        LpcMapping map => map.Count > 0,
        LpcArray arr => arr.Items.Length > 0,
        LpcUndefined => false,
        _ => true,
    };

    static double Num(LpcValue v) => v switch
    {
        LpcInt i => i.Value,
        LpcFloat fl => fl.Value,
        LpcString str => ParseAtoi(str.ToString()),
        _ => 0,
    };

    static LpcValue Binary(string op, LpcValue a, LpcValue b, int line)
    {
        switch (op)
        {
            case "+":
                // LPC shape: mapping union (right wins, operands
                // unmutated) and array concatenation
                if (a is LpcMapping ma && b is LpcMapping mb)
                    return LpcMapping.Union(ma.Copy(), mb);
                if (a is LpcArray aa && b is LpcArray ab)
                    return new LpcArray(aa.Items.Concat(ab.Items).ToArray());
                if (a is LpcString || b is LpcString)
                    return new LpcString(Values.ToText(a) + Values.ToText(b));
                return Arith(op, a, b, line);
            case "-": case "*": case "/": case "%":
                return Arith(op, a, b, line);
            case "==": return new LpcInt(ValuesEqual(a, b) ? 1 : 0);
            case "!=": return new LpcInt(ValuesEqual(a, b) ? 0 : 1);
            case "<": case "<=": case ">": case ">=":
            {
                int cmp = (a is LpcString && b is LpcString)
                    ? string.CompareOrdinal(a.ToString(), b.ToString())
                    : Num(a).CompareTo(Num(b));
                bool r = op switch { "<" => cmp < 0, "<=" => cmp <= 0, ">" => cmp > 0, _ => cmp >= 0 };
                return new LpcInt(r ? 1 : 0);
            }
            case "&": return new LpcInt((long)Num(a) & (long)Num(b));
            case "|": return new LpcInt((long)Num(a) | (long)Num(b));
            case "^": return new LpcInt((long)Num(a) ^ (long)Num(b));
            case "<<": return new LpcInt((long)Num(a) << (int)((long)Num(b) & 63));
            case ">>": return new LpcInt((long)Num(a) >> (int)((long)Num(b) & 63));
            default: throw new ScriptError("unknown operator " + op, line);
        }
    }

    static bool ValuesEqual(LpcValue a, LpcValue b)
    {
        // aggregates compare as LPC == does (identity, with the
        // shared empty mapping/array equal to itself-shaped empty)
        if (a is LpcMapping or LpcArray || b is LpcMapping or LpcArray)
            return Values.EqualOperator(a, b);
        if (a is LpcString || b is LpcString)
            return Values.ToText(a) == Values.ToText(b);
        return Num(a) == Num(b);
    }

    static LpcValue Arith(string op, LpcValue a, LpcValue b, int line)
    {
        if (a is LpcFloat || b is LpcFloat)
        {
            double x = Num(a), y = Num(b);
            return new LpcFloat(op switch
            {
                "+" => x + y, "-" => x - y, "*" => x * y,
                "/" => y == 0 ? throw new ScriptError("division by zero", line) : x / y,
                _ => y == 0 ? throw new ScriptError("modulo by zero", line) : x % y,
            });
        }
        long xi = (long)Num(a), yi = (long)Num(b);
        return new LpcInt(op switch
        {
            "+" => xi + yi, "-" => xi - yi, "*" => xi * yi,
            "/" => yi == 0 ? throw new ScriptError("division by zero", line) : xi / yi,
            _ => yi == 0 ? throw new ScriptError("modulo by zero", line) : xi % yi,
        });
    }

    // Dispatch one command to the LPC handler. Returns (action, value,
    // prompt, refWrites): action = "value" / "suspend" / "end";
    // refWrites is the handler's "refs" mapping (arg index -> value)
    // or null. refs describes each argument's variable reference
    // (see class comment); menu/input pass an all-value array.
    static (string, LpcValue, LpcValue, LpcMapping) Dispatch(
        Interpreter interp, Session s, string name, LpcValue[] args,
        LpcValue[] refs, int line)
    {
        LpcValue r;
        try
        {
            r = interp.CallFunction(s.Handler, s.HandlerFn,
                new LpcInt(s.Id), new LpcString(name), new LpcArray(args),
                s.Data, new LpcArray(refs));
        }
        catch (LpcRuntimeException e)
        {
            throw new ScriptError("command \"" + name + "\" handler error: " + e.Message, line);
        }
        if (r is LpcMapping m)
        {
            var err = MmorpgEfuns.Get(m, "error");
            if (err is LpcString es && es.Length > 0)
                throw new ScriptError(es.ToString(), line);
            var prompt = MmorpgEfuns.Has(m, "prompt") ? MmorpgEfuns.Get(m, "prompt") : LpcValue.Zero;
            var value = MmorpgEfuns.Has(m, "value") ? MmorpgEfuns.Get(m, "value") : LpcValue.Zero;
            var writes = MmorpgEfuns.Get(m, "refs") as LpcMapping;
            if (Truthy(MmorpgEfuns.Get(m, "end"))) return ("end", value, prompt, writes);
            if (Truthy(MmorpgEfuns.Get(m, "suspend"))) return ("suspend", value, prompt, writes);
            if (MmorpgEfuns.Has(m, "value") || writes != null)
                return ("value", value, prompt, writes);
        }
        return ("value", r, LpcValue.Zero, null);
    }

    // Apply a handler's "refs" write-backs to the caller's variables.
    // descriptors[i] is (variable name or null, hasIndex); indexes[i]
    // is the evaluated index for an indexed variable. Writing an
    // argument that was not written as a variable, or an index past
    // the argument list, is a script error -- never a silent drop.
    static void ApplyRefWrites(Session s, Frame f, string cmd,
        (string Name, bool HasIndex)[] descriptors, long[] indexes,
        LpcMapping writes, int line)
    {
        if (writes == null) return;
        foreach (var kv in writes.Entries())
        {
            if (kv.Key is not LpcInt ki)
                throw new ScriptError("command \"" + cmd +
                    "\" refs write key must be an argument index", line);
            long i = ki.Value;
            if (i < 0 || i >= descriptors.Length)
                throw new ScriptError("command \"" + cmd +
                    "\" refs write to argument " + i + " out of range", line);
            var (name, hasIndex) = descriptors[i];
            if (name == null)
                throw new ScriptError("command \"" + cmd +
                    "\" cannot write back argument " + i +
                    ": not a variable", line);
            if (!hasIndex)
            {
                SetVar(s, f, name, kv.Value);
            }
            else
            {
                long idx = indexes[i];
                if (idx < 0)
                    throw new ScriptError("command \"" + cmd +
                        "\" refs write to negative index of " + name, line);
                var arr = EnsureArray(s, f, name, (int)idx + 1);
                arr.Items[idx] = CoerceFor(name, kv.Value);
            }
        }
    }

    static LpcValue[] NoRefs(int argc)
    {
        var refs = new LpcValue[argc];
        Array.Fill(refs, LpcValue.Zero);
        return refs;
    }

    // Resolve a user-defined function call: a local `function Name`
    // definition in the caller's own script first (inheriting the
    // caller frame's store overrides), then the global function
    // table (with that function's call_stores overrides, if the run
    // context supplied any). Names match case-insensitively.
    // Returns false when neither exists -- the caller then
    // dispatches to the LPC handler (direct call) or errors
    // (callfunc, which may still fall back to a named script).
    static bool TryPushUserFunction(Session s, Frame f, string name,
        LpcValue[] args)
    {
        string low = name.ToLowerInvariant();
        if (f.Prog.Functions.TryGetValue(low, out int addr))
        {
            s.Frames.Add(new Frame
            {
                Prog = f.Prog, Pc = addr, Args = args,
                FunctionName = name,
                StoreOverrides = f.StoreOverrides,
            });
            return true;
        }
        if (FunctionByName.TryGetValue(low, out long pid) &&
            Programs.TryGetValue(pid, out var prog))
        {
            s.Frames.Add(new Frame
            {
                Prog = prog, Pc = 0, Args = args,
                FunctionName = prog.Name != "" ? prog.Name : name,
                StoreOverrides = s.CallStores.TryGetValue(low,
                    out var overrides) ? overrides : null,
            });
            return true;
        }
        return false;
    }

    static LpcValue Execute(Interpreter interp, Session s)
    {
        long steps = 0;
        try
        {
            while (s.Frames.Count > 0)
            {
                if (++steps > s.MaxSteps)
                    throw new ScriptError("step limit exceeded (" + s.MaxSteps +
                        "); possible infinite loop");
                var f = s.Frames[^1];
                if (f.Pc >= f.Prog.Code.Count)
                {
                    // fell off the end: implicit return 0
                    s.Frames.RemoveAt(s.Frames.Count - 1);
                    if (s.Frames.Count == 0)
                    {
                        SessionMap.Remove(s.Id);
                        return Result(s, "ended", LpcValue.Zero, null, "");
                    }
                    s.Stack.Add(LpcValue.Zero);
                    continue;
                }
                var ins = f.Prog.Code[f.Pc++];
                switch (ins.Op)
                {
                    case Op.Const: s.Stack.Add((LpcValue)ins.Arg); break;
                    case Op.LoadVar: s.Stack.Add(GetVar(s, f, (string)ins.Arg)); break;
                    case Op.StoreVar:
                    {
                        var v = Pop(s);
                        SetVar(s, f, (string)ins.Arg, v);
                        s.Stack.Add(GetVar(s, f, (string)ins.Arg));
                        break;
                    }
                    case Op.LoadIndex:
                    {
                        var key = Pop(s);
                        var target = Pop(s);
                        s.Stack.Add(IndexRead(target, key, ins.Line));
                        break;
                    }
                    case Op.MakeMapping:
                    {
                        int pairs = (int)ins.Arg;
                        var vals = PopArgs(s, pairs * 2);
                        var map = new LpcMapping();
                        for (int i = 0; i < pairs; i++)
                            map[vals[i * 2]] = vals[i * 2 + 1];
                        s.Stack.Add(map);
                        break;
                    }
                    case Op.StoreVarKey:
                    {
                        var v = Pop(s);
                        var key = Pop(s);
                        string name = (string)ins.Arg;
                        var container = EnsureVarContainer(s, f, name, key);
                        s.Stack.Add(StoreInto(container, key, v, name, ins.Line));
                        break;
                    }
                    case Op.EnsureVarKey:
                    {
                        var key = Pop(s);
                        string name = (string)ins.Arg;
                        var container = EnsureVarContainer(s, f, name, key);
                        s.Stack.Add(EnsureChild(container, key, name, ins.Line));
                        break;
                    }
                    case Op.EnsureKey:
                    {
                        var key = Pop(s);
                        var container = Pop(s);
                        s.Stack.Add(EnsureChild(container, key, null, ins.Line));
                        break;
                    }
                    case Op.StoreKey:
                    {
                        var v = Pop(s);
                        var key = Pop(s);
                        var container = Pop(s);
                        s.Stack.Add(StoreInto(container, key, v, null, ins.Line));
                        break;
                    }
                    case Op.IncVarKey:
                    {
                        // Arg = (name, delta, pre)
                        var (name, delta, pre) = ((string, long, bool))ins.Arg;
                        var key = Pop(s);
                        var container = EnsureVarContainer(s, f, name, key);
                        long old = (long)Num(IndexRead(container, key, ins.Line));
                        StoreInto(container, key, new LpcInt(old + delta),
                            name, ins.Line);
                        s.Stack.Add(new LpcInt(pre ? old + delta : old));
                        break;
                    }
                    case Op.IncKey:
                    {
                        // Arg = (delta, pre)
                        var (delta, pre) = ((long, bool))ins.Arg;
                        var key = Pop(s);
                        var container = Pop(s);
                        long old = (long)Num(IndexRead(container, key, ins.Line));
                        StoreInto(container, key, new LpcInt(old + delta),
                            null, ins.Line);
                        s.Stack.Add(new LpcInt(pre ? old + delta : old));
                        break;
                    }
                    case Op.MapKeys:
                    {
                        var v = Pop(s);
                        s.Stack.Add(v is LpcMapping map
                            ? new LpcArray(map.Keys().ToArray())
                            : LpcArray.Empty);
                        break;
                    }
                    case Op.MapDelete:
                    {
                        var key = Pop(s);
                        var v = Pop(s);
                        s.Stack.Add(new LpcInt(
                            v is LpcMapping map && map.Remove(key) ? 1 : 0));
                        break;
                    }
                    case Op.Pop: Pop(s); break;
                    case Op.Dup: s.Stack.Add(s.Stack[^1]); break;
                    case Op.Binary:
                    {
                        var b = Pop(s); var a = Pop(s);
                        s.Stack.Add(Binary((string)ins.Arg, a, b, ins.Line));
                        break;
                    }
                    case Op.Unary:
                    {
                        var a = Pop(s);
                        s.Stack.Add((string)ins.Arg switch
                        {
                            "!" => new LpcInt(Truthy(a) ? 0 : 1),
                            "-" => a is LpcFloat ? new LpcFloat(-Num(a)) : new LpcInt(-(long)Num(a)),
                            "~" => new LpcInt(~(long)Num(a)),
                            _ => a,
                        });
                        break;
                    }
                    case Op.Jump: f.Pc = (int)ins.Arg; break;
                    case Op.JumpIfFalse: if (!Truthy(Pop(s))) f.Pc = (int)ins.Arg; break;
                    case Op.JumpIfTrue: if (Truthy(Pop(s))) f.Pc = (int)ins.Arg; break;
                    case Op.Call:
                    {
                        var (name, descriptors) =
                            ((string, (string, bool)[]))ins.Arg;
                        int argc = descriptors.Length;
                        var args = new LpcValue[argc];
                        var indexes = new long[argc];
                        var refs = new LpcValue[argc];
                        for (int i = argc - 1; i >= 0; i--)
                        {
                            if (descriptors[i].Item2)
                                indexes[i] = (long)Num(Pop(s));
                            args[i] = Pop(s);
                            if (descriptors[i].Item1 == null)
                                refs[i] = LpcValue.Zero;
                            else
                            {
                                var rm = new LpcMapping();
                                rm[new LpcString("name")] =
                                    new LpcString(descriptors[i].Item1);
                                rm[new LpcString("index")] = new LpcInt(
                                    descriptors[i].Item2 ? indexes[i] : -1);
                                refs[i] = rm;
                            }
                        }
                        // Direct user-function call (F_X(...); /
                        // F_X; / F_X arg;) resolves before the
                        // handler; variable arguments pass by value
                        // (getarg/set getarg), refs write-back is a
                        // handler-command mechanism only.
                        if (TryPushUserFunction(s, f, name, args))
                            break;
                        var (action, value, prompt, writes) = Dispatch(
                            interp, s, name, args, refs, ins.Line);
                        ApplyRefWrites(s, f, name,
                            descriptors.Select(d =>
                                (d.Item1, d.Item2)).ToArray(),
                            indexes, writes, ins.Line);
                        if (action == "end")
                        {
                            SessionMap.Remove(s.Id);
                            return Result(s, "ended", value, prompt, "");
                        }
                        if (action == "suspend")
                        {
                            s.Suspended = true;
                            s.PendingKind = "command";
                            return Result(s, "suspended", value, prompt, "");
                        }
                        s.Stack.Add(value);
                        break;
                    }
                    case Op.Menu:
                    {
                        var (labels, argc) = ((List<string>, int))ins.Arg;
                        var texts = PopArgs(s, argc);
                        var (action, value, prompt, _) = Dispatch(interp, s,
                            "menu", texts, NoRefs(texts.Length), ins.Line);
                        if (action == "end")
                        {
                            SessionMap.Remove(s.Id);
                            return Result(s, "ended", value, prompt, "");
                        }
                        if (action == "value")
                        {
                            // handler answered immediately: value = choice
                            long choice = (long)Num(value);
                            if (choice >= 1 && choice <= labels.Count &&
                                labels[(int)choice - 1] != null)
                            {
                                if (!f.Prog.Labels.TryGetValue(labels[(int)choice - 1], out int addr))
                                    throw new ScriptError("menu label \"" +
                                        labels[(int)choice - 1] + "\" not found", ins.Line);
                                f.Pc = addr;
                            }
                            break;
                        }
                        s.Suspended = true;
                        s.PendingKind = "menu";
                        s.PendingLabels = labels;
                        return Result(s, "suspended", value, prompt, "");
                    }
                    case Op.Input:
                    {
                        string name = (string)ins.Arg;
                        var (action, value, prompt, _) = Dispatch(interp, s,
                            "input",
                            new LpcValue[] { new LpcString(name),
                                new LpcInt(IsStringVar(name) ? 1 : 0) },
                            NoRefs(2), ins.Line);
                        if (action == "end")
                        {
                            SessionMap.Remove(s.Id);
                            return Result(s, "ended", value, prompt, "");
                        }
                        if (action == "value")
                        {
                            SetVar(s, f, name, value);
                            s.Stack.Add(GetVar(s, f, name));
                            break;
                        }
                        s.Suspended = true;
                        s.PendingKind = "input";
                        s.PendingTarget = name;
                        return Result(s, "suspended", value, prompt, "");
                    }
                    case Op.CallSub:
                    {
                        var (label, argc) = ((string, int))ins.Arg;
                        var args = PopArgs(s, argc);
                        if (!f.Prog.Labels.TryGetValue(label, out int addr))
                            throw new ScriptError("callsub label \"" + label + "\" not found", ins.Line);
                        s.Frames.Add(new Frame
                        {
                            Prog = f.Prog, Pc = addr, Args = args,
                            FunctionName = f.FunctionName,
                            StoreOverrides = f.StoreOverrides,
                        });
                        break;
                    }
                    case Op.CallFunc:
                    {
                        int argc = (int)ins.Arg;
                        var args = PopArgs(s, argc);
                        string name = Values.ToText(Pop(s));
                        // local definition, then global function
                        // table (both case-insensitive)
                        if (TryPushUserFunction(s, f, name, args))
                            break;
                        // Back-compat: a named script that was not
                        // registered as a function is still
                        // reachable by callfunc under its exact name.
                        if (!ByName.TryGetValue(name, out long pid) ||
                            !Programs.TryGetValue(pid, out var prog))
                            throw new ScriptError("callfunc \"" + name +
                                "\" not compiled/registered", ins.Line);
                        s.Frames.Add(new Frame
                        {
                            Prog = prog, Pc = 0, Args = args,
                            FunctionName = name,
                            StoreOverrides = s.CallStores.TryGetValue(
                                name.ToLowerInvariant(), out var ov)
                                ? ov : null,
                        });
                        break;
                    }
                    case Op.Return:
                    {
                        var v = Pop(s);
                        s.Frames.RemoveAt(s.Frames.Count - 1);
                        if (s.Frames.Count == 0)
                        {
                            SessionMap.Remove(s.Id);
                            return Result(s, "ended", v, null, "");
                        }
                        s.Stack.Add(v);
                        break;
                    }
                    case Op.GetArg:
                    {
                        // Arg = has default value on the stack
                        var dflt = (bool)ins.Arg ? Pop(s) : LpcValue.Zero;
                        int idx = (int)Num(Pop(s));
                        s.Stack.Add(idx >= 0 && idx < f.Args.Length
                            ? f.Args[idx] : dflt);
                        break;
                    }
                    case Op.GetArgCount:
                        s.Stack.Add(new LpcInt(f.Args.Length)); break;
                    case Op.SetArg:
                    {
                        var v = Pop(s);
                        int idx = (int)Num(Pop(s));
                        if (idx >= 0 && idx < f.Args.Length)
                            f.Args[idx] = v;
                        s.Stack.Add(v);
                        break;
                    }
                    case Op.ArraySize:
                    {
                        // getarraysize / getmapsize share this op:
                        // element count for either container shape
                        var v = Pop(s);
                        s.Stack.Add(new LpcInt(v switch
                        {
                            LpcArray arr => arr.Items.Length,
                            LpcMapping map => map.Count,
                            _ => 0,
                        }));
                        break;
                    }
                    case Op.SetArray:
                    {
                        // Arg = (name, startIndex or -1, argc)
                        var (name, start0, argc) = ((string, int, int))ins.Arg;
                        var vals = PopArgs(s, argc);
                        int start = start0 < 0 ? (int)Num(Pop(s)) : start0;
                        if (start < 0) start = 0;
                        int baseIdx = start < 0 ? (int)Num(Pop(s)) : start;
                        if (baseIdx < 0) baseIdx = 0;
                        var arr = EnsureArray(s, f, name, baseIdx + vals.Length);
                        for (int i = 0; i < vals.Length; i++)
                            arr.Items[baseIdx + i] = CoerceFor(name, vals[i]);
                        s.Stack.Add(new LpcInt(vals.Length));
                        break;
                    }
                    case Op.DeleteArray:
                    {
                        // Arg = (name, startIndex, argc) argc 0/1 = count
                        var (name, start0, argc) = ((string, int, int))ins.Arg;
                        int count = argc > 0 ? (int)Num(Pop(s)) : 1;
                        int start = start0 < 0 ? (int)Num(Pop(s)) : start0;
                        var cur = GetVar(s, f, name);
                        if (cur is LpcArray arr && start >= 0 && start < arr.Items.Length)
                        {
                            var kept = arr.Items.Where((_, i) =>
                                i < start || i >= start + count).ToArray();
                            SetVarRaw(s, f, name, new LpcArray(kept));
                        }
                        s.Stack.Add(LpcValue.Zero);
                        break;
                    }
                    case Op.ClearArray:
                    {
                        // Arg = (name, startIndex, argc) args: value, count
                        var (name, start0, argc) = ((string, int, int))ins.Arg;
                        var vals = PopArgs(s, argc);
                        int start = start0 < 0 ? (int)Num(Pop(s)) : start0;
                        if (start < 0) start = 0;
                        LpcValue fill = vals.Length > 0 ? vals[0] : DefaultOf(name);
                        int count = vals.Length > 1 ? (int)Num(vals[1]) : 0;
                        var cur = GetVar(s, f, name);
                        int size = cur is LpcArray a0 ? a0.Items.Length : 0;
                        if (count <= 0) count = Math.Max(0, size - start);
                        var arr = EnsureArray(s, f, name, start + count);
                        for (int i = 0; i < count; i++)
                            arr.Items[start + i] = CoerceFor(name, fill);
                        s.Stack.Add(LpcValue.Zero);
                        break;
                    }
                    case Op.CopyArray:
                    {
                        // Arg = (dstName, dstStart, srcName, srcStart, argc)
                        var (dst, dstStart0, src, srcStart0, argc) =
                            ((string, int, string, int, int))ins.Arg;
                        int count = argc > 0 ? (int)Num(Pop(s)) : int.MaxValue;
                        int srcStart = srcStart0 < 0 ? (int)Num(Pop(s)) : srcStart0;
                        int dstStart = dstStart0 < 0 ? (int)Num(Pop(s)) : dstStart0;
                        if (dstStart < 0) dstStart = 0;
                        if (srcStart < 0) srcStart = 0;
                        var srcArr = GetVar(s, f, src) as LpcArray;
                        int avail = srcArr == null ? 0
                            : Math.Max(0, srcArr.Items.Length - srcStart);
                        count = Math.Min(count, avail);
                        var dstArr = EnsureArray(s, f, dst, dstStart + count);
                        for (int i = 0; i < count; i++)
                            dstArr.Items[dstStart + i] = srcArr.Items[srcStart + i];
                        s.Stack.Add(new LpcInt(count));
                        break;
                    }
                    case Op.GetD:
                    {
                        string name = Values.ToText(Pop(s));
                        s.Stack.Add(GetDVar(s, f, name));
                        break;
                    }
                    case Op.SetD:
                    {
                        var v = Pop(s);
                        string name = Values.ToText(Pop(s));
                        SetDVar(s, f, name, v);
                        s.Stack.Add(GetDVar(s, f, name));
                        break;
                    }
                    default:
                        throw new ScriptError("bad opcode " + ins.Op, ins.Line);
                }
            }
            SessionMap.Remove(s.Id);
            return Result(s, "ended", LpcValue.Zero, null, "");
        }
        catch (ScriptError e)
        {
            SessionMap.Remove(s.Id);
            string where = e.Line > 0 ? "line " + e.Line + ": " : "";
            return Result(s, "error", null, null, where + e.Message);
        }
    }

    // getd/setd names may carry an array index: "DynArr[1]",
    // "$agit_x[0]" -- split it off and index the array variable.
    static (string, int) SplitDName(string name)
    {
        int lb = name.IndexOf('[');
        if (lb > 0 && name.EndsWith("]", StringComparison.Ordinal) &&
            int.TryParse(name[(lb + 1)..^1], out int idx))
            return (name[..lb], idx);
        return (name, -1);
    }
    static LpcValue GetDVar(Session s, Frame f, string name)
    {
        var (baseName, idx) = SplitDName(name);
        if (idx < 0) return GetVar(s, f, name);
        return IndexRead(GetVar(s, f, baseName), new LpcInt(idx), 0);
    }
    static void SetDVar(Session s, Frame f, string name, LpcValue v)
    {
        var (baseName, idx) = SplitDName(name);
        if (idx < 0) { SetVar(s, f, name, v); return; }
        if (v is LpcArray)
        {
            // setarray getd("$arr[0]"),v,... writes from idx
            var arr = EnsureArray(s, f, baseName,
                idx + ((LpcArray)v).Items.Length);
            for (int i = 0; i < ((LpcArray)v).Items.Length; i++)
                arr.Items[idx + i] =
                    CoerceFor(baseName, ((LpcArray)v).Items[i]);
            return;
        }
        // a mapping variable keeps its shape under setd("x[1]", v)
        if (GetVar(s, f, baseName) is LpcMapping map)
        {
            map[new LpcInt(idx)] = v;
            return;
        }
        var a = EnsureArray(s, f, baseName, idx + 1);
        a.Items[idx] = CoerceFor(baseName, v);
    }

    static LpcValue Pop(Session s)
    {
        if (s.Stack.Count == 0) throw new ScriptError("value stack underflow");
        var v = s.Stack[^1];
        s.Stack.RemoveAt(s.Stack.Count - 1);
        return v;
    }

    static LpcValue[] PopArgs(Session s, int argc)
    {
        var args = new LpcValue[argc];
        for (int i = argc - 1; i >= 0; i--) args[i] = Pop(s);
        return args;
    }

    // ---------- program / bytecode ----------
    enum Op
    {
        Const, LoadVar, StoreVar, LoadIndex,
        MakeMapping, StoreVarKey, EnsureVarKey, EnsureKey, StoreKey,
        IncVarKey, IncKey, MapKeys, MapDelete,
        Pop, Dup, Binary, Unary, Jump, JumpIfFalse, JumpIfTrue,
        Call, Menu, Input, CallSub, CallFunc, Return,
        GetArg, GetArgCount, SetArg, ArraySize,
        SetArray, DeleteArray, ClearArray, CopyArray, GetD, SetD,
    }

    sealed class Instr
    {
        public Op Op; public object Arg; public int Line;
        public Instr(Op op, object arg, int line) { Op = op; Arg = arg; Line = line; }
    }

    sealed class Program
    {
        public long Id;
        public string Name = "";
        public readonly List<Instr> Code = new();
        public readonly Dictionary<string, int> Labels = new();
        public readonly HashSet<string> Commands = new();
        // Local `function Name { ... }` definitions in this script:
        // lower-cased name -> entry address. Visible only within
        // this program (direct call / callfunc), shadowing globals.
        public readonly Dictionary<string, int> Functions = new();
    }

    // ---------- lexer ----------
    enum TokKind { Eof, Ident, Number, Str, Sym }
    sealed class Tok
    {
        public TokKind Kind; public string Text; public LpcValue Value; public int Line;
    }

    static List<Tok> Lex(string src)
    {
        var toks = new List<Tok>();
        int i = 0, line = 1, n = src.Length;
        while (i < n)
        {
            char c = src[i];
            if (c == '\n') { line++; i++; continue; }
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < n && src[i + 1] == '/')
            { while (i < n && src[i] != '\n') i++; continue; }
            if (c == '/' && i + 1 < n && src[i + 1] == '*')
            {
                int start = line; i += 2;
                bool closed = false;
                while (i < n)
                {
                    if (src[i] == '\n') line++;
                    if (src[i] == '*' && i + 1 < n && src[i + 1] == '/')
                    { i += 2; closed = true; break; }
                    i++;
                }
                if (!closed) throw new ScriptError("unterminated /* comment", start);
                continue;
            }
            if (c == '"')
            {
                int start = line; i++;
                var sb = new StringBuilder();
                bool closed = false;
                while (i < n)
                {
                    char ch = src[i++];
                    if (ch == '"') { closed = true; break; }
                    if (ch == '\n') throw new ScriptError("unterminated string", start);
                    if (ch == '\\' && i < n)
                    {
                        char e = src[i++];
                        sb.Append(e switch
                        {
                            'n' => '\n', 't' => '\t', 'r' => '\r',
                            '"' => '"', '\\' => '\\', '\'' => '\'',
                            _ => e,
                        });
                    }
                    else sb.Append(ch);
                }
                if (!closed) throw new ScriptError("unterminated string", start);
                toks.Add(new Tok { Kind = TokKind.Str, Text = sb.ToString(), Line = start });
                continue;
            }
            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < n && char.IsAsciiDigit(src[i + 1])))
            {
                int start = i;
                if (c == '0' && i + 1 < n && (src[i + 1] == 'x' || src[i + 1] == 'X'))
                {
                    i += 2;
                    while (i < n && Uri.IsHexDigit(src[i])) i++;
                    string hex = src[(start + 2)..i];
                    if (hex.Length == 0) throw new ScriptError("bad hex number", line);
                    toks.Add(new Tok { Kind = TokKind.Number, Line = line,
                        Value = new LpcInt(long.Parse(hex, NumberStyles.HexNumber,
                            CultureInfo.InvariantCulture)) });
                    continue;
                }
                bool dot = false;
                while (i < n && (char.IsAsciiDigit(src[i]) ||
                       (src[i] == '.' && !dot && i + 1 < n && char.IsAsciiDigit(src[i + 1]))))
                { if (src[i] == '.') dot = true; i++; }
                // digit-led constant names (4_DR_KID_01, 00EBFF):
                // digits run straight into letters/underscore
                if (!dot && i < n && (char.IsLetter(src[i]) || src[i] == '_'))
                {
                    while (i < n && (char.IsLetterOrDigit(src[i]) || src[i] == '_')) i++;
                    if (i < n && src[i] == '$') i++;
                    toks.Add(new Tok { Kind = TokKind.Ident, Text = src[start..i], Line = line });
                    continue;
                }
                string text = src[start..i];
                toks.Add(new Tok { Kind = TokKind.Number, Line = line,
                    Value = dot
                        ? new LpcFloat(double.Parse(text, CultureInfo.InvariantCulture))
                        : new LpcInt(long.Parse(text, CultureInfo.InvariantCulture)) });
                continue;
            }
            // identifier, possibly with variable-scope prefix (.@ @ # ## $ $@ . ')
            // and string suffix ($)
            {
                int j = i;
                while (j < n && ".@#$'".Contains(src[j])) j++;
                // prefixed variables may start with a digit
                // ($050320_ein_typing, $@08_ep13..., .@4th..., '1hmoon)
                if (j < n && (char.IsLetter(src[j]) || src[j] == '_' ||
                              (j > i && char.IsAsciiDigit(src[j]))))
                {
                    int k = j;
                    while (k < n && (char.IsLetterOrDigit(src[k]) || src[k] == '_')) k++;
                    if (k < n && src[k] == '$') k++;
                    toks.Add(new Tok { Kind = TokKind.Ident, Text = src[i..k], Line = line });
                    i = k;
                    continue;
                }
            }
            string two = i + 1 < n ? src.Substring(i, 2) : "";
            if (two is "++" or "--" or "+=" or "-=" or "*=" or "/=" or "%=" or
                "==" or "!=" or "<=" or ">=" or "&&" or "||" or "<<" or ">>" or
                "&=" or "|=" or "^=")
            {
                toks.Add(new Tok { Kind = TokKind.Sym, Text = two, Line = line });
                i += 2;
                continue;
            }
            if ("+-*/%<>=!~&|^?:;,()[]{}".Contains(c))
            {
                toks.Add(new Tok { Kind = TokKind.Sym, Text = c.ToString(), Line = line });
                i++;
                continue;
            }
            throw new ScriptError("unexpected character '" + c + "'", line);
        }
        toks.Add(new Tok { Kind = TokKind.Eof, Text = "", Line = line });
        return toks;
    }

    // ---------- AST ----------
    sealed class Node
    {
        public string Kind;
        public string Text;
        public LpcValue Value;
        public int Line;
        public readonly List<Node> Kids = new();
        public Node(string kind, int line, string text = null)
        { Kind = kind; Line = line; Text = text; }
    }

    sealed class Parser
    {
        readonly List<Tok> _t;
        int _p;
        public Parser(List<Tok> t) { _t = t; }
        Tok Cur => _t[_p];
        Tok Peek(int ahead = 1) => _t[Math.Min(_p + ahead, _t.Count - 1)];
        Tok Next() => _t[_p++];
        bool IsSym(string s) => Cur.Kind == TokKind.Sym && Cur.Text == s;
        bool EatSym(string s) { if (IsSym(s)) { _p++; return true; } return false; }
        void ExpectSym(string s)
        {
            if (!EatSym(s))
                throw new ScriptError("expected '" + s + "', got '" +
                    (Cur.Kind == TokKind.Eof ? "<eof>" : Cur.Text) + "'", Cur.Line);
        }
        bool IsKw(string kw) => Cur.Kind == TokKind.Ident && Cur.Text == kw;
        bool EatKw(string kw) { if (IsKw(kw)) { _p++; return true; } return false; }

        public Node ParseProgram()
        {
            var block = new Node("block", 1);
            while (Cur.Kind != TokKind.Eof)
                block.Kids.Add(ParseStatement());
            return block;
        }

        Node ParseBlock()
        {
            var block = new Node("block", Cur.Line);
            ExpectSym("{");
            while (!IsSym("}"))
            {
                if (Cur.Kind == TokKind.Eof)
                    throw new ScriptError("unterminated block", Cur.Line);
                block.Kids.Add(ParseStatement());
            }
            ExpectSym("}");
            return block;
        }

        // '(' expr ')' possibly chained: if (a) && (b) || (c) { ... }
        Node ParseCondition()
        {
            ExpectSym("(");
            var cond = ParseExpr();
            ExpectSym(")");
            while (IsSym("&&") || IsSym("||"))
            {
                string op = Next().Text;
                var node = new Node("logic", cond.Line, op);
                node.Kids.Add(cond);
                node.Kids.Add(ParseUnary());
                cond = node;
            }
            return cond;
        }

        Node ParseStatement()
        {
            int line = Cur.Line;
            if (IsSym("{")) return ParseBlock();
            if (EatSym(";")) return new Node("block", line);
            if (EatKw("if"))
            {
                var node = new Node("if", line);
                node.Kids.Add(ParseCondition());
                node.Kids.Add(ParseStatement());
                if (EatKw("else")) node.Kids.Add(ParseStatement());
                return node;
            }
            if (EatKw("while"))
            {
                var node = new Node("while", line);
                node.Kids.Add(ParseCondition());
                node.Kids.Add(ParseStatement());
                return node;
            }
            if (EatKw("do"))
            {
                var node = new Node("dowhile", line);
                node.Kids.Add(ParseStatement());
                if (!EatKw("while"))
                    throw new ScriptError("expected 'while' after do block", Cur.Line);
                ExpectSym("("); node.Kids.Add(ParseExpr()); ExpectSym(")");
                ExpectSym(";");
                return node;
            }
            if (EatKw("for"))
            {
                var node = new Node("for", line);
                ExpectSym("(");
                node.Kids.Add(IsSym(";") ? new Node("block", line) : ParseExprListStmt());
                ExpectSym(";");
                node.Kids.Add(IsSym(";") ? new Node("const", line) { Value = new LpcInt(1) }
                                         : ParseExpr());
                ExpectSym(";");
                node.Kids.Add(IsSym(")") ? new Node("block", line) : ParseExprListStmt());
                ExpectSym(")");
                node.Kids.Add(ParseStatement());
                return node;
            }
            if (EatKw("switch"))
            {
                var node = new Node("switch", line);
                ExpectSym("("); node.Kids.Add(ParseExpr()); ExpectSym(")");
                ExpectSym("{");
                while (!IsSym("}"))
                {
                    if (Cur.Kind == TokKind.Eof)
                        throw new ScriptError("unterminated switch", Cur.Line);
                    if (EatKw("case"))
                    {
                        var c = new Node("case", line);
                        c.Kids.Add(ParseExpr());
                        ExpectSym(":");
                        node.Kids.Add(c);
                    }
                    else if (EatKw("default"))
                    {
                        ExpectSym(":");
                        node.Kids.Add(new Node("default", line));
                    }
                    else node.Kids.Add(ParseStatement());
                }
                ExpectSym("}");
                return node;
            }
            if (EatKw("break")) { ExpectSym(";"); return new Node("break", line); }
            if (EatKw("continue")) { ExpectSym(";"); return new Node("continue", line); }
            if (EatKw("return"))
            {
                var node = new Node("return", line);
                if (!IsSym(";")) node.Kids.Add(ParseExpr());
                ExpectSym(";");
                return node;
            }
            if (EatKw("goto"))
            {
                if (Cur.Kind != TokKind.Ident)
                    throw new ScriptError("goto needs a label", Cur.Line);
                var node = new Node("goto", line, Next().Text);
                ExpectSym(";");
                return node;
            }
            if (EatKw("function"))
            {
                // nested/local function definition:
                //   function Name { ... }   or   function Name;
                // Compiled as a subroutine reachable within this
                // script by direct call Name(...); / Name; or by
                // callfunc "Name", ... (case-insensitive).
                if (Cur.Kind != TokKind.Ident)
                    throw new ScriptError("function needs a name", Cur.Line);
                var node = new Node("funcdef", line, Next().Text);
                if (EatSym(";")) return node; // declaration only
                node.Kids.Add(ParseBlock());
                return node;
            }
            if (Cur.Kind == TokKind.Ident)
            {
                string name = Cur.Text;
                // label definition: Ident ':'
                if (Peek().Kind == TokKind.Sym && Peek().Text == ":")
                {
                    Next(); Next();
                    return new Node("label", line, name);
                }
                string low = name.ToLowerInvariant();
                bool bareName = !name.StartsWith(".") && !name.StartsWith("@") &&
                                !name.StartsWith("#") && !name.StartsWith("$") &&
                                !name.StartsWith("'");
                if (bareName && low is "menu" or "input" or "set" or "setarray" or
                    "deletearray" or "cleararray" or "copyarray" or "callsub" or
                    "callfunc")
                {
                    // parenthesized form callfunc("F", ...); goes
                    // through the expression parser
                    bool paren = Peek().Kind == TokKind.Sym && Peek().Text == "(";
                    if (!paren || low == "menu")
                        return ParseBuiltinStatement(low, line);
                }
                // command statement: name [arg, arg, ...] ';'
                // (not when it is an assignment / call / inc-dec expression)
                var after = Peek();
                bool exprForm = after.Kind == TokKind.Sym &&
                    after.Text is "(" or "=" or "+=" or "-=" or "*=" or "/=" or
                    "%=" or "&=" or "|=" or "^=" or "++" or "--" or "[";
                if (bareName && !exprForm)
                {
                    Next();
                    var node = new Node("call", line, name);
                    if (!IsSym(";"))
                    {
                        node.Kids.Add(ParseExpr());
                        while (EatSym(",")) node.Kids.Add(ParseExpr());
                    }
                    ExpectSym(";");
                    var stmt = new Node("exprstmt", line);
                    stmt.Kids.Add(node);
                    return stmt;
                }
            }
            var expr = ParseExpr();
            // command with parenthesized first argument(s):
            //   heal (MaxHp-Hp),(MaxSp-Sp);
            if (expr.Kind is "call" or "setd" or "setarray" or
                "deletearray" or "cleararray" or "copyarray" or "input")
                while (EatSym(",")) expr.Kids.Add(ParseExpr());
            else if (expr.Kind == "ternary" &&
                     expr.Kids[0].Kind == "call" && IsSym(","))
            {
                // getexp (checkre(3))?900:9000,0;
                // the ternary is the command's first argument
                var call = expr.Kids[0];
                var node = new Node("call", expr.Line, call.Text);
                node.Kids.Add(expr);
                // rebuild: command args = ternary, then comma args;
                // but the call node inside ternary already consumed
                // checkre(3) as its argument -- rAthena parses this
                // as getexp(ternary, 0), so drop that inner call
                // wrapper by using its sole argument as condition
                expr.Kids[0] = call.Kids.Count == 1
                    ? call.Kids[0] : call;
                while (EatSym(",")) node.Kids.Add(ParseExpr());
                expr = node;
            }
            ExpectSym(";");
            var es = new Node("exprstmt", line);
            es.Kids.Add(expr);
            return es;
        }

        // for-init / for-inc: comma-separated expressions, no ';'.
        // Builtin command forms appear here too:
        //   for (set .@i,1; .@i<=10; set .@i,.@i+1)
        Node ParseExprListStmt()
        {
            var block = new Node("block", Cur.Line);
            while (true)
            {
                if (Cur.Kind == TokKind.Ident &&
                    Cur.Text.ToLowerInvariant() is "set" or "setarray" or
                        "deletearray" or "cleararray" or "copyarray" &&
                    !(Peek().Kind == TokKind.Sym && Peek().Text == "("))
                {
                    block.Kids.Add(ParseBuiltinStatement(
                        Cur.Text.ToLowerInvariant(), Cur.Line, semi: false));
                    // a builtin consumed its own commas; a further
                    // ',' would start another init/inc item only if
                    // what follows is not the for ';' / ')' -- the
                    // builtin grammar already took its arguments, so
                    // stop here (single builtin per clause in the
                    // wild).
                    break;
                }
                var es = new Node("exprstmt", Cur.Line);
                es.Kids.Add(ParseExpr());
                block.Kids.Add(es);
                if (!EatSym(",")) break;
            }
            return block;
        }

        // Target of set/input/setarray/...: var or var[const-or-expr]
        Node ParseTarget()
        {
            // reference-returning call as target:
            //   set getvariableofnpc(.var,"npc"), 0;
            if (Cur.Kind == TokKind.Ident &&
                Peek().Kind == TokKind.Sym && Peek().Text == "(")
                return ParsePrimary();
            if (Cur.Kind != TokKind.Ident)
                throw new ScriptError("expected a variable", Cur.Line);
            var node = new Node("var", Cur.Line, Next().Text);
            if (EatSym("["))
            {
                var idx = new Node("index", node.Line);
                idx.Kids.Add(node);
                idx.Kids.Add(ParseExpr());
                ExpectSym("]");
                return idx;
            }
            return node;
        }

        Node ParseBuiltinStatement(string low, int line, bool semi = true)
        {
            void Semi() { if (semi) ExpectSym(";"); }
            Next(); // builtin name
            switch (low)
            {
                case "menu":
                {
                    // menu "text",Label,"text2",-;   (- = fall through)
                    var node = new Node("menu", line);
                    while (true)
                    {
                        node.Kids.Add(ParseExpr()); // option text
                        ExpectSym(",");
                        if (EatSym("-")) node.Kids.Add(new Node("nolabel", line));
                        else if (Cur.Kind == TokKind.Ident)
                            node.Kids.Add(new Node("labelref", Cur.Line, Next().Text));
                        else throw new ScriptError("menu option needs a label or '-'", Cur.Line);
                        if (!EatSym(",")) break;
                    }
                    Semi();
                    return node;
                }
                case "input":
                {
                    var node = new Node("input", line);
                    node.Kids.Add(ParseTarget());
                    while (EatSym(",")) ParseExpr(); // min/max etc: parsed, unused
                    Semi();
                    var stmt = new Node("exprstmt", line);
                    stmt.Kids.Add(node);
                    return stmt;
                }
                case "set":
                {
                    var target = ParseTarget();
                    ExpectSym(",");
                    var assign = new Node("assign", line, "=");
                    assign.Kids.Add(target);
                    assign.Kids.Add(ParseExpr());
                    Semi();
                    var stmt = new Node("exprstmt", line);
                    stmt.Kids.Add(assign);
                    return stmt;
                }
                case "setarray": case "deletearray": case "cleararray":
                {
                    var node = new Node(low, line);
                    node.Kids.Add(ParseTarget());
                    while (EatSym(",")) node.Kids.Add(ParseExpr());
                    Semi();
                    var stmt = new Node("exprstmt", line);
                    stmt.Kids.Add(node);
                    return stmt;
                }
                case "copyarray":
                {
                    var node = new Node("copyarray", line);
                    node.Kids.Add(ParseTarget());
                    ExpectSym(",");
                    node.Kids.Add(ParseTarget());
                    if (EatSym(",")) node.Kids.Add(ParseExpr());
                    Semi();
                    var stmt = new Node("exprstmt", line);
                    stmt.Kids.Add(node);
                    return stmt;
                }
                case "callsub":
                {
                    var node = new Node("callsub", line);
                    if (Cur.Kind == TokKind.Ident)
                        node.Text = Next().Text;
                    else if (Cur.Kind == TokKind.Str)
                        node.Text = Next().Text;
                    else throw new ScriptError("callsub needs a label", Cur.Line);
                    while (EatSym(",")) node.Kids.Add(ParseExpr());
                    Semi();
                    var stmt = new Node("exprstmt", line);
                    stmt.Kids.Add(node);
                    return stmt;
                }
                case "callfunc":
                {
                    var node = new Node("callfunc", line);
                    node.Kids.Add(ParseExpr()); // function name
                    while (EatSym(",")) node.Kids.Add(ParseExpr());
                    Semi();
                    var stmt = new Node("exprstmt", line);
                    stmt.Kids.Add(node);
                    return stmt;
                }
                default:
                    throw new ScriptError("unsupported builtin " + low, line);
            }
        }

        // ---- expressions (precedence climbing) ----
        public Node ParseExpr() => ParseAssign();

        Node ParseAssign()
        {
            var left = ParseTernary();
            if (Cur.Kind == TokKind.Sym && Cur.Text is "=" or "+=" or "-=" or
                "*=" or "/=" or "%=" or "&=" or "|=" or "^=")
            {
                string op = Next().Text;
                if (left.Kind is not ("var" or "index" or "call"))
                    throw new ScriptError("assignment target must be a variable", left.Line);
                var node = new Node("assign", left.Line, op);
                node.Kids.Add(left);
                node.Kids.Add(ParseAssign());
                return node;
            }
            return left;
        }

        Node ParseTernary()
        {
            var cond = ParseBinary(0);
            if (EatSym("?"))
            {
                var node = new Node("ternary", cond.Line);
                node.Kids.Add(cond);
                node.Kids.Add(ParseExpr());
                ExpectSym(":");
                node.Kids.Add(ParseTernary());
                return node;
            }
            return cond;
        }

        static readonly string[][] Levels =
        {
            new[] { "||" }, new[] { "&&" }, new[] { "|" }, new[] { "^" },
            new[] { "&" }, new[] { "==", "!=" },
            new[] { "<", "<=", ">", ">=" }, new[] { "<<", ">>" },
            new[] { "+", "-" }, new[] { "*", "/", "%" },
        };

        Node ParseBinary(int level)
        {
            if (level >= Levels.Length) return ParseUnary();
            var left = ParseBinary(level + 1);
            while (Cur.Kind == TokKind.Sym && Levels[level].Contains(Cur.Text))
            {
                string op = Next().Text;
                var node = new Node(op is "&&" or "||" ? "logic" : "binary",
                    left.Line, op);
                node.Kids.Add(left);
                node.Kids.Add(ParseBinary(level + 1));
                left = node;
            }
            return left;
        }

        Node ParseUnary()
        {
            int line = Cur.Line;
            if (Cur.Kind == TokKind.Sym && Cur.Text is "!" or "-" or "~" or "+")
            {
                string op = Next().Text;
                var node = new Node("unary", line, op);
                node.Kids.Add(ParseUnary());
                return node;
            }
            if (Cur.Kind == TokKind.Sym && Cur.Text is "++" or "--")
            {
                string op = Next().Text;
                var target = ParseUnary();
                if (target.Kind is not ("var" or "index"))
                    throw new ScriptError(op + " needs a variable", line);
                var node = new Node("preinc", line, op);
                node.Kids.Add(target);
                return node;
            }
            var expr = ParsePostfix();
            if (Cur.Kind == TokKind.Sym && Cur.Text is "++" or "--")
            {
                string op = Next().Text;
                if (expr.Kind is not ("var" or "index"))
                    throw new ScriptError(op + " needs a variable", line);
                var node = new Node("postinc", line, op);
                node.Kids.Add(expr);
                return node;
            }
            return expr;
        }

        Node ParsePostfix()
        {
            var expr = ParsePrimary();
            while (IsSym("["))
            {
                Next();
                var node = new Node("index", expr.Line);
                node.Kids.Add(expr);
                node.Kids.Add(ParseExpr());
                ExpectSym("]");
                expr = node;
            }
            return expr;
        }

        Node ParsePrimary()
        {
            int line = Cur.Line;
            if (Cur.Kind == TokKind.Number)
                return new Node("const", line) { Value = Next().Value };
            if (Cur.Kind == TokKind.Str)
                return new Node("const", line) { Value = new LpcString(Next().Text) };
            if (IsSym("(") && Peek().Kind == TokKind.Sym && Peek().Text == "[")
            {
                // mapping literal, LPC shape: ([ key: value, ... ])
                // (empty: ([])). Keys/values are expressions; a
                // ternary key needs its own parentheses.
                Next(); Next();
                var node = new Node("maplit", line);
                if (!IsSym("]"))
                {
                    while (true)
                    {
                        node.Kids.Add(ParseExpr());   // key
                        ExpectSym(":");
                        node.Kids.Add(ParseExpr());   // value
                        if (!EatSym(",")) break;
                        if (IsSym("]")) break;        // trailing comma
                    }
                }
                ExpectSym("]");
                ExpectSym(")");
                return node;
            }
            if (EatSym("("))
            {
                var e = ParseExpr();
                ExpectSym(")");
                return e;
            }
            if (EatSym("{"))
            {
                var node = new Node("arraylit", line);
                if (!IsSym("}"))
                {
                    node.Kids.Add(ParseExpr());
                    while (EatSym(",")) node.Kids.Add(ParseExpr());
                }
                ExpectSym("}");
                return node;
            }
            if (Cur.Kind == TokKind.Ident)
            {
                string name = Next().Text;
                string low = name.ToLowerInvariant();
                if (IsSym("("))
                {
                    Next();
                    var args = new List<Node>();
                    if (!IsSym(")"))
                    {
                        args.Add(ParseExpr());
                        while (EatSym(",")) args.Add(ParseExpr());
                    }
                    ExpectSym(")");
                    switch (low)
                    {
                        case "set":
                        {
                            // set(.@x, value) / set(getvariableofnpc(...), v)
                            if (args.Count != 2)
                                throw new ScriptError("set needs (target, value)", line);
                            var node = new Node("assign", line, "=");
                            node.Kids.Add(args[0]);
                            node.Kids.Add(args[1]);
                            return node;
                        }
                        case "input":
                        {
                            var node = new Node("input", line);
                            node.Kids.AddRange(args.Take(1));
                            return node;
                        }
                        case "setarray": case "deletearray":
                        case "cleararray": case "copyarray":
                        {
                            var node = new Node(low, line);
                            node.Kids.AddRange(args);
                            return node;
                        }
                        case "getarg":
                        {
                            var node = new Node("getarg", line);
                            node.Kids.AddRange(args);
                            return node;
                        }
                        case "getargcount": return new Node("getargcount", line);
                        case "getarraysize": case "getmapsize":
                        {
                            var node = new Node("arraysize", line);
                            node.Kids.AddRange(args);
                            return node;
                        }
                        case "mapkeys":
                        {
                            var node = new Node("mapkeys", line);
                            node.Kids.AddRange(args);
                            return node;
                        }
                        case "mapdelete":
                        {
                            var node = new Node("mapdelete", line);
                            node.Kids.AddRange(args);
                            return node;
                        }
                        case "callsub":
                        {
                            var node = new Node("callsub", line);
                            if (args.Count == 0 ||
                                (args[0].Kind != "const" && args[0].Kind != "var"))
                                throw new ScriptError(
                                    "callsub(Label, ...) needs a label", line);
                            node.Text = args[0].Kind == "var"
                                ? args[0].Text : args[0].Value.ToString();
                            node.Kids.AddRange(args.Skip(1));
                            return node;
                        }
                        case "callfunc":
                        {
                            var node = new Node("callfunc", line);
                            node.Kids.AddRange(args);
                            return node;
                        }
                        case "getd":
                        {
                            var node = new Node("getd", line);
                            node.Kids.AddRange(args);
                            return node;
                        }
                        case "setd":
                        {
                            var node = new Node("setd", line);
                            node.Kids.AddRange(args);
                            return node;
                        }
                        default:
                        {
                            var node = new Node("call", line, name);
                            node.Kids.AddRange(args);
                            return node;
                        }
                    }
                }
                return new Node("var", line, name);
            }
            throw new ScriptError("expected an expression, got '" +
                (Cur.Kind == TokKind.Eof ? "<eof>" : Cur.Text) + "'", line);
        }
    }

    // ---------- compiler (AST -> bytecode) ----------
    sealed class Compiler
    {
        readonly Program _prog = new();
        readonly List<(int Addr, string Label, int Line)> _gotoPatches = new();
        // loop/switch break+continue patch stacks
        readonly Stack<List<int>> _breaks = new();
        readonly Stack<List<int>> _continues = new();

        public static Program Compile(string src, string name)
        {
            var ast = new Parser(Lex(src)).ParseProgram();
            var c = new Compiler();
            c._prog.Name = name;
            c.EmitStmt(ast);
            c.Emit(Op.Const, LpcValue.Zero, 0);
            c.Emit(Op.Return, null, 0);
            foreach (var (addr, label, line) in c._gotoPatches)
            {
                if (!c._prog.Labels.TryGetValue(label, out int target) &&
                    !c._prog.Labels.TryGetValue("function:" + label, out target))
                    throw new ScriptError("goto label \"" + label + "\" not found", line);
                c._prog.Code[addr].Arg = target;
            }
            return c._prog;
        }

        int Emit(Op op, object arg, int line)
        {
            _prog.Code.Add(new Instr(op, arg, line));
            return _prog.Code.Count - 1;
        }
        int Here => _prog.Code.Count;
        void Patch(int addr, int target) => _prog.Code[addr].Arg = target;

        void EmitStmt(Node n)
        {
            switch (n.Kind)
            {
                case "block":
                    foreach (var k in n.Kids) EmitStmt(k);
                    break;
                case "exprstmt":
                    EmitExpr(n.Kids[0]);
                    Emit(Op.Pop, null, n.Line);
                    break;
                case "label":
                    if (_prog.Labels.ContainsKey(n.Text))
                        throw new ScriptError("duplicate label \"" + n.Text + "\"", n.Line);
                    _prog.Labels[n.Text] = Here;
                    break;
                case "funcdef":
                {
                    if (n.Kids.Count == 0) break; // declaration only
                    int skip = Emit(Op.Jump, 0, n.Line);
                    _prog.Labels["function:" + n.Text] = Here;
                    // A repeated definition replaces the earlier
                    // one (last wins, as with recompiled scripts).
                    _prog.Functions[n.Text.ToLowerInvariant()] = Here;
                    EmitStmt(n.Kids[0]);
                    Emit(Op.Const, LpcValue.Zero, n.Line);
                    Emit(Op.Return, null, n.Line);
                    Patch(skip, Here);
                    break;
                }
                case "goto":
                {
                    int addr = Emit(Op.Jump, 0, n.Line);
                    _gotoPatches.Add((addr, n.Text, n.Line));
                    break;
                }
                case "if":
                {
                    EmitExpr(n.Kids[0]);
                    int jf = Emit(Op.JumpIfFalse, 0, n.Line);
                    EmitStmt(n.Kids[1]);
                    if (n.Kids.Count > 2)
                    {
                        int jend = Emit(Op.Jump, 0, n.Line);
                        Patch(jf, Here);
                        EmitStmt(n.Kids[2]);
                        Patch(jend, Here);
                    }
                    else Patch(jf, Here);
                    break;
                }
                case "while":
                {
                    int start = Here;
                    EmitExpr(n.Kids[0]);
                    int jf = Emit(Op.JumpIfFalse, 0, n.Line);
                    _breaks.Push(new List<int>());
                    _continues.Push(new List<int>());
                    EmitStmt(n.Kids[1]);
                    Emit(Op.Jump, start, n.Line);
                    Patch(jf, Here);
                    foreach (int b in _breaks.Pop()) Patch(b, Here);
                    foreach (int c in _continues.Pop()) Patch(c, start);
                    break;
                }
                case "dowhile":
                {
                    int start = Here;
                    _breaks.Push(new List<int>());
                    _continues.Push(new List<int>());
                    EmitStmt(n.Kids[0]);
                    int condAt = Here;
                    EmitExpr(n.Kids[1]);
                    Emit(Op.JumpIfTrue, start, n.Line);
                    foreach (int b in _breaks.Pop()) Patch(b, Here);
                    foreach (int c in _continues.Pop()) Patch(c, condAt);
                    break;
                }
                case "for":
                {
                    EmitStmt(n.Kids[0]);               // init
                    int start = Here;
                    EmitExpr(n.Kids[1]);               // cond
                    int jf = Emit(Op.JumpIfFalse, 0, n.Line);
                    _breaks.Push(new List<int>());
                    _continues.Push(new List<int>());
                    EmitStmt(n.Kids[3]);               // body
                    int incAt = Here;
                    EmitStmt(n.Kids[2]);               // inc
                    Emit(Op.Jump, start, n.Line);
                    Patch(jf, Here);
                    foreach (int b in _breaks.Pop()) Patch(b, Here);
                    foreach (int c in _continues.Pop()) Patch(c, incAt);
                    break;
                }
                case "switch":
                {
                    EmitExpr(n.Kids[0]);
                    var caseJumps = new List<(int Addr, int BodyIndex)>();
                    int defaultIndex = -1;
                    // dispatch: dup, compare each case in order
                    for (int i = 1; i < n.Kids.Count; i++)
                    {
                        if (n.Kids[i].Kind == "case")
                        {
                            Emit(Op.Dup, null, n.Line);
                            EmitExpr(n.Kids[i].Kids[0]);
                            Emit(Op.Binary, "==", n.Line);
                            int jt = Emit(Op.JumpIfTrue, 0, n.Line);
                            caseJumps.Add((jt, i));
                        }
                        else if (n.Kids[i].Kind == "default" && defaultIndex < 0)
                            defaultIndex = i;
                    }
                    int jmiss = Emit(Op.Jump, 0, n.Line);
                    // bodies in source order (fallthrough); switch value
                    // stays on the stack under the body, popped at end.
                    var bodyAddr = new Dictionary<int, int>();
                    _breaks.Push(new List<int>());
                    for (int i = 1; i < n.Kids.Count; i++)
                    {
                        if (n.Kids[i].Kind is "case" or "default")
                            bodyAddr[i] = Here;
                        else EmitStmt(n.Kids[i]);
                    }
                    foreach (int b in _breaks.Pop()) Patch(b, Here);
                    Emit(Op.Pop, null, n.Line); // switch value
                    foreach (var (addr, idx) in caseJumps) Patch(addr, bodyAddr[idx]);
                    Patch(jmiss, defaultIndex >= 0 ? bodyAddr[defaultIndex] : Here - 1);
                    break;
                }
                case "break":
                    if (_breaks.Count == 0)
                        throw new ScriptError("break outside loop/switch", n.Line);
                    _breaks.Peek().Add(Emit(Op.Jump, 0, n.Line));
                    break;
                case "continue":
                    if (_continues.Count == 0)
                        throw new ScriptError("continue outside loop", n.Line);
                    _continues.Peek().Add(Emit(Op.Jump, 0, n.Line));
                    break;
                case "return":
                    if (n.Kids.Count > 0) EmitExpr(n.Kids[0]);
                    else Emit(Op.Const, LpcValue.Zero, n.Line);
                    Emit(Op.Return, null, n.Line);
                    break;
                case "menu":
                {
                    _prog.Commands.Add("menu");
                    var labels = new List<string>();
                    for (int i = 0; i < n.Kids.Count; i += 2)
                    {
                        EmitExpr(n.Kids[i]);
                        labels.Add(n.Kids[i + 1].Kind == "labelref"
                            ? n.Kids[i + 1].Text : null);
                    }
                    Emit(Op.Menu, (labels, labels.Count), n.Line);
                    break;
                }
                default:
                    throw new ScriptError("unsupported statement " + n.Kind, n.Line);
            }
        }

        // Target helpers: (varName, indexNode or null, constIndex or -2)
        static (string, Node) TargetParts(Node target)
        {
            if (target.Kind == "var") return (target.Text, null);
            // index of a var
            if (target.Kids[0].Kind != "var")
                throw new ScriptError("only variable arrays are assignable", target.Line);
            return (target.Kids[0].Text, target.Kids[1]);
        }

        // Index chain target var[k1][k2]... -> (varName, key nodes).
        // The root must be a plain variable (mapping/array values
        // are reference types, so chain writes land in the store).
        static (string, List<Node>) FlattenTarget(Node target)
        {
            var keys = new List<Node>();
            var cur = target;
            while (cur.Kind == "index")
            {
                keys.Add(cur.Kids[1]);
                cur = cur.Kids[0];
            }
            if (cur.Kind != "var")
                throw new ScriptError(
                    "only variable mappings/arrays are assignable", target.Line);
            keys.Reverse();
            return (cur.Text, keys);
        }

        // Emit the container chain for keys[0..^2] so the final
        // StoreKey/IncKey has its container on the stack. Caller
        // then emits the final key expression. Single-key targets
        // use the StoreVarKey/IncVarKey forms instead (no chain).
        void EmitContainerChain(string name, List<Node> keys, int line)
        {
            EmitExpr(keys[0]);
            Emit(Op.EnsureVarKey, name, line);
            for (int i = 1; i < keys.Count - 1; i++)
            {
                EmitExpr(keys[i]);
                Emit(Op.EnsureKey, null, line);
            }
        }

        static int ConstIndex(Node idxNode, int dflt)
        {
            if (idxNode == null) return dflt;
            if (idxNode.Kind == "const" && idxNode.Value is LpcInt i)
                return (int)i.Value;
            return -1; // dynamic: index expression emitted on stack
        }

        void EmitExpr(Node n)
        {
            switch (n.Kind)
            {
                case "const": Emit(Op.Const, n.Value, n.Line); break;
                case "var": Emit(Op.LoadVar, n.Text, n.Line); break;
                case "index":
                    EmitExpr(n.Kids[0]);
                    EmitExpr(n.Kids[1]);
                    Emit(Op.LoadIndex, null, n.Line);
                    break;
                case "arraylit":
                {
                    // build via a scope temp is overkill; array literals
                    // only appear as setarray values in practice, but
                    // support them as call args through a hidden store:
                    // evaluate elements then pack with a synthetic call
                    // is wrong (handler). Use SetArray on a scope var.
                    string tmp = ".@__arraylit" + Here;
                    for (int i = 0; i < n.Kids.Count; i++) EmitExpr(n.Kids[i]);
                    Emit(Op.SetArray, (tmp, 0, n.Kids.Count), n.Line);
                    Emit(Op.Pop, null, n.Line);
                    Emit(Op.LoadVar, tmp, n.Line);
                    break;
                }
                case "maplit":
                    foreach (var k in n.Kids) EmitExpr(k);
                    Emit(Op.MakeMapping, n.Kids.Count / 2, n.Line);
                    break;
                case "mapkeys":
                    if (n.Kids.Count > 0) EmitExpr(n.Kids[0]);
                    else Emit(Op.Const, LpcValue.Zero, n.Line);
                    Emit(Op.MapKeys, null, n.Line);
                    break;
                case "mapdelete":
                    if (n.Kids.Count > 0) EmitExpr(n.Kids[0]);
                    else Emit(Op.Const, LpcValue.Zero, n.Line);
                    if (n.Kids.Count > 1) EmitExpr(n.Kids[1]);
                    else Emit(Op.Const, LpcValue.Zero, n.Line);
                    Emit(Op.MapDelete, null, n.Line);
                    break;
                case "assign":
                {
                    // reference-call target: set getvariableofnpc(.v,"n"), x
                    // compiles to the paired setter call
                    // setvariableofnpc(.v,"n",x) -- generic get->set
                    // convention, handler meaning stays in LPC.
                    if (n.Kids[0].Kind == "getd")
                    {
                        var sd = new Node("setd", n.Line);
                        sd.Kids.Add(n.Kids[0].Kids[0]);
                        sd.Kids.Add(n.Kids[1]);
                        EmitExpr(sd);
                        break;
                    }
                    if (n.Kids[0].Kind == "getarg")
                    {
                        if (n.Kids[0].Kids.Count > 0)
                            EmitExpr(n.Kids[0].Kids[0]);
                        else Emit(Op.Const, LpcValue.Zero, n.Line);
                        EmitExpr(n.Kids[1]);
                        Emit(Op.SetArg, null, n.Line);
                        break;
                    }
                    if (n.Kids[0].Kind == "call")
                    {
                        var call = n.Kids[0];
                        string callee = call.Text;
                        if (!callee.StartsWith("get", StringComparison.OrdinalIgnoreCase))
                            throw new ScriptError(
                                "assignment target call must be a get* reference", n.Line);
                        if (callee.Equals("getd",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            var sd = new Node("setd", n.Line);
                            sd.Kids.AddRange(call.Kids);
                            sd.Kids.Add(n.Kids[1]);
                            EmitExpr(sd);
                            break;
                        }
                        if (callee.Equals("getarg",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            // set getarg(n), v: write caller argument
                            if (call.Kids.Count > 0)
                                EmitExpr(call.Kids[0]);
                            else Emit(Op.Const, LpcValue.Zero, n.Line);
                            EmitExpr(n.Kids[1]);
                            Emit(Op.SetArg, null, n.Line);
                            break;
                        }
                        var node = new Node("call", n.Line,
                            "set" + callee[3..]);
                        node.Kids.AddRange(call.Kids);
                        node.Kids.Add(n.Kids[1]);
                        EmitExpr(node);
                        break;
                    }
                    if (n.Kids[0].Kind == "var" && n.Text == "=")
                    {
                        EmitExpr(n.Kids[1]);
                        Emit(Op.StoreVar, n.Kids[0].Text, n.Line);
                        break;
                    }
                    var (name, keys) = FlattenTarget(n.Kids[0]);
                    if (n.Text != "=")
                    {
                        // compound: load current, binary, store
                        EmitExpr(n.Kids[0]);
                        EmitExpr(n.Kids[1]);
                        string bop = n.Text[..^1];
                        Emit(Op.Binary, bop, n.Line);
                    }
                    else EmitExpr(n.Kids[1]);
                    if (keys.Count == 0) Emit(Op.StoreVar, name, n.Line);
                    else
                    {
                        // stack: value; container/key must sit under
                        // it: park the value in a scope temp first
                        // (key expressions re-evaluate, as before)
                        string tmp = ".@__assign" + Here;
                        Emit(Op.StoreVar, tmp, n.Line);
                        Emit(Op.Pop, null, n.Line);
                        if (keys.Count == 1)
                        {
                            EmitExpr(keys[0]);
                            Emit(Op.LoadVar, tmp, n.Line);
                            Emit(Op.StoreVarKey, name, n.Line);
                        }
                        else
                        {
                            EmitContainerChain(name, keys, n.Line);
                            EmitExpr(keys[^1]);
                            Emit(Op.LoadVar, tmp, n.Line);
                            Emit(Op.StoreKey, null, n.Line);
                        }
                    }
                    break;
                }
                case "preinc": case "postinc":
                {
                    long delta = n.Text == "++" ? 1 : -1;
                    bool pre = n.Kind == "preinc";
                    var (name, keys) = FlattenTarget(n.Kids[0]);
                    if (keys.Count == 0)
                    {
                        Emit(Op.LoadVar, name, n.Line);
                        if (!pre) Emit(Op.Dup, null, n.Line);
                        Emit(Op.Const, new LpcInt(delta), n.Line);
                        Emit(Op.Binary, "+", n.Line);
                        Emit(Op.StoreVar, name, n.Line);
                        if (!pre) Emit(Op.Pop, null, n.Line);
                    }
                    else if (keys.Count == 1)
                    {
                        EmitExpr(keys[0]);
                        Emit(Op.IncVarKey, (name, delta, pre), n.Line);
                    }
                    else
                    {
                        EmitContainerChain(name, keys, n.Line);
                        EmitExpr(keys[^1]);
                        Emit(Op.IncKey, (delta, pre), n.Line);
                    }
                    break;
                }
                case "binary":
                    EmitExpr(n.Kids[0]);
                    EmitExpr(n.Kids[1]);
                    Emit(Op.Binary, n.Text, n.Line);
                    break;
                case "logic":
                {
                    // short-circuit, result 0/1
                    EmitExpr(n.Kids[0]);
                    int j1 = Emit(n.Text == "&&" ? Op.JumpIfFalse : Op.JumpIfTrue, 0, n.Line);
                    EmitExpr(n.Kids[1]);
                    int j2 = Emit(Op.JumpIfFalse, 0, n.Line);
                    Emit(Op.Const, new LpcInt(1), n.Line);
                    int jend = Emit(Op.Jump, 0, n.Line);
                    Patch(j1, Here);
                    if (n.Text == "||")
                    {
                        Emit(Op.Const, new LpcInt(1), n.Line);
                        int jend2 = Emit(Op.Jump, 0, n.Line);
                        Patch(j2, Here);
                        Emit(Op.Const, LpcValue.Zero, n.Line);
                        Patch(jend, Here);
                        Patch(jend2, Here);
                    }
                    else
                    {
                        Patch(j2, Here);
                        Emit(Op.Const, LpcValue.Zero, n.Line);
                        Patch(jend, Here);
                    }
                    break;
                }
                case "unary":
                    EmitExpr(n.Kids[0]);
                    Emit(Op.Unary, n.Text, n.Line);
                    break;
                case "ternary":
                {
                    EmitExpr(n.Kids[0]);
                    int jf = Emit(Op.JumpIfFalse, 0, n.Line);
                    EmitExpr(n.Kids[1]);
                    int jend = Emit(Op.Jump, 0, n.Line);
                    Patch(jf, Here);
                    EmitExpr(n.Kids[2]);
                    Patch(jend, Here);
                    break;
                }
                case "call":
                {
                    _prog.Commands.Add(n.Text.ToLowerInvariant());
                    // Record which arguments were written as variables
                    // (plain or indexed) so the handler can write back
                    // through them; an indexed variable's index
                    // expression is evaluated right after its value
                    // and travels on the stack under the call.
                    var descriptors = new (string, bool)[n.Kids.Count];
                    for (int i = 0; i < n.Kids.Count; i++)
                    {
                        var k = n.Kids[i];
                        EmitExpr(k);
                        if (k.Kind == "var")
                            descriptors[i] = (k.Text, false);
                        else if (k.Kind == "index" &&
                                 k.Kids[0].Kind == "var" &&
                                 !(k.Kids[1].Kind == "const" &&
                                   k.Kids[1].Value is LpcString) &&
                                 k.Kids[1].Kind is not ("maplit" or "arraylit"))
                        {
                            // refs write-back carries a numeric
                            // index only; a mapping entry argument
                            // (string key) passes by value
                            descriptors[i] = (k.Kids[0].Text, true);
                            EmitExpr(k.Kids[1]);
                        }
                        else descriptors[i] = (null, false);
                    }
                    Emit(Op.Call, (n.Text, descriptors), n.Line);
                    break;
                }
                case "callsub":
                    foreach (var k in n.Kids) EmitExpr(k);
                    Emit(Op.CallSub, (n.Text, n.Kids.Count), n.Line);
                    break;
                case "callfunc":
                    if (n.Kids.Count == 0)
                        throw new ScriptError("callfunc needs a function name", n.Line);
                    EmitExpr(n.Kids[0]);
                    for (int i = 1; i < n.Kids.Count; i++) EmitExpr(n.Kids[i]);
                    Emit(Op.CallFunc, n.Kids.Count - 1, n.Line);
                    break;
                case "getarg":
                    // getarg(n) / getarg(n, default): the default
                    // (a constant in practice) is evaluated eagerly
                    // and used when the argument was not passed.
                    if (n.Kids.Count > 0) EmitExpr(n.Kids[0]);
                    else Emit(Op.Const, LpcValue.Zero, n.Line);
                    if (n.Kids.Count > 1) EmitExpr(n.Kids[1]);
                    Emit(Op.GetArg, n.Kids.Count > 1, n.Line);
                    break;
                case "getargcount": Emit(Op.GetArgCount, null, n.Line); break;
                case "arraysize":
                    if (n.Kids.Count > 0) EmitExpr(n.Kids[0]);
                    else Emit(Op.Const, LpcValue.Zero, n.Line);
                    Emit(Op.ArraySize, null, n.Line);
                    break;
                case "getd":
                    EmitExpr(n.Kids[0]);
                    Emit(Op.GetD, null, n.Line);
                    break;
                case "setd":
                    EmitExpr(n.Kids[0]);
                    EmitExpr(n.Kids[1]);
                    Emit(Op.SetD, null, n.Line);
                    break;
                case "input":
                {
                    _prog.Commands.Add("input");
                    var (name, idxNode) = TargetParts(n.Kids[0]);
                    if (idxNode != null)
                        throw new ScriptError("input target must be a plain variable", n.Line);
                    Emit(Op.Input, name, n.Line);
                    break;
                }
                case "setarray":
                {
                    if (n.Kids[0].Kind == "getd")
                    {
                        // setarray getd("$arr[0]"),v,... -> setd
                        // with an array literal value
                        var sd = new Node("setd", n.Line);
                        sd.Kids.Add(n.Kids[0].Kids[0]);
                        var lit = new Node("arraylit", n.Line);
                        for (int i = 1; i < n.Kids.Count; i++)
                            lit.Kids.Add(n.Kids[i]);
                        sd.Kids.Add(lit);
                        EmitExpr(sd);
                        break;
                    }
                    if (n.Kids[0].Kind == "call")
                    {
                        // setarray getelementofarray(arr,idx),v,...
                        var call = n.Kids[0];
                        var node = new Node("call", n.Line,
                            "setelementofarray");
                        node.Kids.AddRange(call.Kids);
                        for (int i = 1; i < n.Kids.Count; i++)
                            node.Kids.Add(n.Kids[i]);
                        EmitExpr(node);
                        break;
                    }
                    var (name, idxNode) = TargetParts(n.Kids[0]);
                    int start = ConstIndex(idxNode, 0);
                    if (start < 0) EmitExpr(idxNode);
                    // a single array-literal argument unpacks
                    if (n.Kids.Count == 2 && n.Kids[1].Kind == "arraylit")
                    {
                        foreach (var k in n.Kids[1].Kids) EmitExpr(k);
                        Emit(Op.SetArray, (name, start, n.Kids[1].Kids.Count), n.Line);
                    }
                    else
                    {
                        for (int i = 1; i < n.Kids.Count; i++) EmitExpr(n.Kids[i]);
                        Emit(Op.SetArray, (name, start, n.Kids.Count - 1), n.Line);
                    }
                    break;
                }
                case "deletearray":
                {
                    if (n.Kids[0].Kind == "getd")
                    {
                        var sd = new Node("setd", n.Line);
                        sd.Kids.Add(n.Kids[0].Kids[0]);
                        sd.Kids.Add(new Node("arraylit", n.Line));
                        EmitExpr(sd);
                        break;
                    }
                    var (name, idxNode) = TargetParts(n.Kids[0]);
                    int start = ConstIndex(idxNode, 0);
                    if (start < 0) EmitExpr(idxNode);
                    for (int i = 1; i < n.Kids.Count; i++) EmitExpr(n.Kids[i]);
                    Emit(Op.DeleteArray, (name, start, n.Kids.Count - 1), n.Line);
                    break;
                }
                case "cleararray":
                {
                    if (n.Kids[0].Kind == "getd")
                    {
                        var sd = new Node("setd", n.Line);
                        sd.Kids.Add(n.Kids[0].Kids[0]);
                        sd.Kids.Add(new Node("arraylit", n.Line));
                        EmitExpr(sd);
                        break;
                    }
                    var (name, idxNode) = TargetParts(n.Kids[0]);
                    int start = ConstIndex(idxNode, 0);
                    if (start < 0) EmitExpr(idxNode);
                    for (int i = 1; i < n.Kids.Count; i++) EmitExpr(n.Kids[i]);
                    Emit(Op.ClearArray, (name, start, n.Kids.Count - 1), n.Line);
                    break;
                }
                case "copyarray":
                {
                    if (n.Kids[0].Kind == "getd")
                    {
                        // copyarray getd(".dst[0]"),.@src[0],size
                        var sd = new Node("setd", n.Line);
                        sd.Kids.Add(n.Kids[0].Kids[0]);
                        var srcVar = n.Kids[1].Kind == "index"
                            ? n.Kids[1].Kids[0] : n.Kids[1];
                        sd.Kids.Add(srcVar);
                        EmitExpr(sd);
                        break;
                    }
                    if (n.Kids[1].Kind == "getd")
                    {
                        // copyarray .@dst[i],getd(".src[0]"),size
                        // -> setarray-shaped assign of the array
                        var assign = new Node("assign", n.Line, "=");
                        assign.Kids.Add(n.Kids[0]);
                        assign.Kids.Add(n.Kids[1]);
                        EmitExpr(assign);
                        break;
                    }
                    var (dst, dstIdx) = TargetParts(n.Kids[0]);
                    var (src, srcIdx) = TargetParts(n.Kids[1]);
                    int dstStart = ConstIndex(dstIdx, 0);
                    int srcStart = ConstIndex(srcIdx, 0);
                    if (dstStart < 0) EmitExpr(dstIdx);
                    if (srcStart < 0) EmitExpr(srcIdx);
                    int argc = 0;
                    if (n.Kids.Count > 2) { EmitExpr(n.Kids[2]); argc = 1; }
                    Emit(Op.CopyArray, (dst, dstStart, src, srcStart, argc), n.Line);
                    break;
                }
                default:
                    throw new ScriptError("unsupported expression " + n.Kind, n.Line);
            }
        }
    }
}
