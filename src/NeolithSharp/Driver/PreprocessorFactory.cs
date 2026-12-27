using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver;

/// <summary>
/// Compiles mudlib source files: preprocess (includes) -> parse -> bytecode,
/// then merges inherited programs into the compiled result so that inherited
/// functions and variables are visible from the inheriting object.
/// </summary>
public sealed class PreprocessorFactory
{
    readonly Config _config;
    readonly Action<string> _log;
    public readonly EfunTable Efuns;
    public readonly SimulEfunRegistry Simul;
    public Action<string, string[]> RegisterClass;
    public Action<string, string> OnWarning;   // (file, message) -> master log_error
    public Func<string, string[]> GetIncludePath;   // master get_include_path(file), null = default
    public Func<string, bool> ValidReadInclude;     // master valid_read(candidate, 0, "include")
    public Func<string, string, string, LpcValue> IncludeFileHook;      // master include_file(compiled, from, path)
    public Func<string, string, int, LpcValue> InheritProgramHook;      // master inherit_program(from, path, priv)
    public Func<string, string, Program> MaterializeProgram;
    public Func<string, Program, Program> RegisterInheritedProgram;
    public Func<string, string, string, bool> ValidOverrideHook;   // (file, name, mainfile)            // (name, sourceOrNull) -> program, blueprint materialized
    List<string> _resolvedIncludes;
    readonly Dictionary<string, Program> _inheritCache = new(StringComparer.Ordinal);
    public void InvalidateInherit(string name) => _inheritCache.Remove(name);
    public void InvalidateInheritRecursive(string name)
    {
        if (_inheritCache.TryGetValue(name, out var p))
        {
            _inheritCache.Remove(name);
            foreach (var parent in p.Inherits ?? Array.Empty<string>()) InvalidateInheritRecursive(parent);
        }
    }
    public Program GetCachedProgram(string name) => _inheritCache.TryGetValue(name, out var p) ? p : null;

    public PreprocessorFactory(Config config, EfunTable efuns, SimulEfunRegistry simul, Action<string> log)
    {
        _config = config; Efuns = efuns; Simul = simul; _log = log;
        Preprocessor.MudName = config.MudName;
        Preprocessor.ExtraMacros = new Dictionary<string, string>();
        foreach (var part in (config.PredefinedMacros ?? "")
                     .Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            string name = kv[0].Trim();
            if (name.Length > 0)
                Preprocessor.ExtraMacros[name] =
                    kv.Length > 1 ? kv[1].Trim() : config.MudName;
        }
    }

    /// <summary>Resolve an #include path against mudlib-relative and include-directory search paths.</summary>
    public string ResolveInclude(string fromFile, string path) => ResolveIncludeFull(fromFile, fromFile, path).Content;

    public (string Content, string Resolved) ResolveIncludeFull(string compiled, string fromFile, string path)
    {
        if (IncludeFileHook != null)
        {
            LpcValue r = null;
            try { r = IncludeFileHook(compiled, fromFile, path); } catch (Exception e) { _log("include_file hook error " + path + ": " + e.Message); }
            if (r is LpcArray arr)
            {
                if (arr.Items.Any(x => x is not LpcString)) return (null, path);
                return (string.Join("\n", arr.Items.Select(x => Values.ToText(x))) + "\n", path);
            }
            if (r is LpcString rs)
            {
                string translated = rs.ToString();
                if (translated != path)
                {
                    // Translated path: absolute from mudlib root or relative to includer.
                    string cand = translated.StartsWith('/') ? translated : Util.DirName(fromFile) + translated;
                    return ResolveStock(compiled, cand);
                }
            }
            else if (r != null && !(r is LpcUndefined))
                return (null, path);   // denied
        }
        return ResolveStock(compiled, path, fromFile);
    }

    (string Content, string Resolved) ResolveStock(string compiled, string path, string fromFile = null)
    {
        fromFile ??= compiled;
        var candidates = new List<string>();
        if (path.StartsWith('/'))
        {
            candidates.Add(path);
        }
        else
        {
            string[] masterDirs = null;
            try { masterDirs = GetIncludePath?.Invoke(compiled); } catch (Exception e) { _log("get_include_path error: " + e.Message); }
            if (masterDirs != null && masterDirs.Length > 0 && !masterDirs.Contains(":DEFAULT:"))
            {
                foreach (var d in masterDirs)
                    candidates.Add(d + (d.EndsWith('/') ? "" : "/") + path);
            }
            else
            {
                string dir = Util.DirName(fromFile);
                candidates.Add(dir + path);
                foreach (var inc in _config.IncludeDirectories.Split(':', ',', StringSplitOptions.RemoveEmptyEntries))
                {
                    string d = inc.StartsWith('/') ? inc : "/" + inc;
                    candidates.Add(d + (d.EndsWith('/') ? "" : "/") + path);
                }
            }
        }
        foreach (var c in candidates)
        {
            if (ValidReadInclude != null)
            {
                bool ok = true;
                try { ok = ValidReadInclude(c); } catch { }
                if (!ok) continue;
            }
            string canon = Util.CanonicalPathKeepExt(c);
            if (canon == null) continue;
            string full = System.IO.Path.Combine(_config.MudlibDirectory, canon.TrimStart('/'));
            if (System.IO.File.Exists(full))
            {
                _resolvedIncludes?.Add(canon);
                try { return (_config.ReadSource(full), canon); }
                catch { return (null, canon); }
            }
        }
        return (null, path);
    }

    static string StripExt(string p)
    {
        int slash = p.LastIndexOf('/');
        int dot = p.LastIndexOf('.');
        return dot > slash ? p.Substring(0, dot) : p;
    }

    public Program CompileFile(string objectName, string source, string sourcePath)
        => CompileFile(objectName, source, sourcePath, new HashSet<string>(StringComparer.Ordinal));

    Program CompileFile(string objectName, string source, string sourcePath, HashSet<string> inProgress)
    {
        if (!inProgress.Add(objectName)) throw new LpcCompileException("Recursive inherit of " + objectName);
        try
        {
            Preprocessor.EfunExists = n => Efuns.IsEfun(n);
        Preprocessor.SaneExplodeString = _config.SaneExplodeString;
        Preprocessor.ReversibleExplodeString = _config.ReversibleExplodeString;
        Preprocessor.MudName = _config.MudName;
            string compiledName = objectName.EndsWith(".lpc") || objectName.EndsWith(".c") ? objectName : objectName + ".lpc";
            var pp = new Preprocessor(compiledName, path => ResolveInclude(objectName, path));
            pp.ResolveInclude2 = (compiled, from, path) => ResolveIncludeFull(compiled, from, path);
            // "global include file" is injected into every object, like MudOS.
            string globalInclude = _config.GlobalIncludeFile;
            if (!string.IsNullOrEmpty(globalInclude))
            {
                string incPath = globalInclude.Trim();
                if (incPath.StartsWith('<') && incPath.EndsWith('>')) incPath = incPath.Substring(1, incPath.Length - 2);
                string incText = ResolveInclude(objectName, incPath);
                if (incText == null) throw new LpcCompileException("Could not find include file: " + incPath);
                source = "#include \"" + incPath + "\"\n#line 1\n" + source;
            }
            var savedResolved = _resolvedIncludes;
            _resolvedIncludes = new List<string>();
            string[] resolvedIncludes;
            List<Token> tokens;
            try { tokens = pp.Process(source); resolvedIncludes = _resolvedIncludes.Distinct().ToArray(); }
            finally { _resolvedIncludes = savedResolved; }
            var parser = new Parser(tokens, objectName);
            var parsed = parser.Parse();
            var compiler = new Compiler(parsed, Efuns, Simul);
            if (ValidOverrideHook != null)
            {
                string mainfile = objectName.EndsWith(".lpc") || objectName.EndsWith(".c") ? objectName
                    : sourcePath != null && sourcePath.EndsWith(".c") ? objectName + ".c" : compiledName;
                string file = mainfile.EndsWith(".lpc") ? mainfile.Substring(0, mainfile.Length - 4)
                    : mainfile.EndsWith(".c") ? mainfile.Substring(0, mainfile.Length - 2) : mainfile;
                Compiler.ValidOverride = (name, srcFile) =>
                {
                    string f = srcFile != null && srcFile != mainfile ? StripExt(srcFile) : file;
                    return ValidOverrideHook(f, name, mainfile);
                };
            }
            try { compiler.CompileAll(); } finally { Compiler.ValidOverride = null; }
            var program = compiler.Program;
            program.FileName = objectName;
            program.SourcePath = sourcePath;
            program.Includes.AddRange(resolvedIncludes);
            var inheritNames = parsed.Inherits.Select(x => Util.CanonicalPath(x.Path) ?? x.Path).ToList();
            program.Inherits = inheritNames.ToArray();
            program.ClassFieldNames = parsed.Classes.SelectMany(c => c.Fields.Select(f => f.Name)).ToArray();
            program.ClassNames = parsed.Classes.Select(c => c.Name).ToArray();
            program.ClassInfo = parsed.Classes.Select(c => (c.Name, c.Fields.Select(f => (f.Name, f.Type ?? "mixed")).ToArray())).ToArray();
            foreach (var c in parsed.Classes) RegisterClass?.Invoke(c.Name, c.Fields.Select(f => f.Name).ToArray());

            // Global initializers: compile each initializer expression in its own
            // anonymous function and remember the variable index it belongs to.
            program.Initializers = new();

            // Merge inherited programs, in declaration order.
            for (int k = 0; k < inheritNames.Count; k++)
            {
                string inheritPath = inheritNames[k];
                Program parent = null;
                if (InheritProgramHook != null)
                {
                    LpcValue r = null;
                    try { r = InheritProgramHook(compiledName, parsed.Inherits[k].Path, parsed.Inherits[k].Private ? 1 : 0); } catch { }
                    if (r is LpcArray arr)
                    {
                        if (arr.Length == 0 || arr.Items.Any(x => x is not LpcString))
                            throw new LpcCompileException("Could not inherit " + inheritPath);
                        string src = string.Join("\n", arr.Items.Select(x => Values.ToText(x))) + "\n";
                        parent = MaterializeProgram != null ? MaterializeProgram(inheritPath, src)
                            : CompileFile(inheritPath, src, null, inProgress);
                    }
                    else if (r is LpcString rs)
                    {
                        string translated = Util.CanonicalPath(rs.ToString()) ?? rs.ToString();
                        if (translated.Length == 0 || translated == objectName || inProgress.Contains(translated))
                            throw new LpcCompileException("Illegal to inherit self");
                        if (translated != inheritPath)
                        {
                            inheritNames[k] = translated;
                            inheritPath = translated;
                            parent = MaterializeProgram != null ? MaterializeProgram(inheritPath, null)
                                : CompileInherited(inheritPath, inProgress);
                        }
                    }
                    else if (r != null && !(r is LpcUndefined))
                        throw new LpcCompileException("Could not inherit " + inheritPath);
                }
                parent ??= CompileInherited(inheritPath, inProgress);
                if (parent == null) throw new LpcCompileException("Could not inherit " + inheritPath);
                MergeInherit(program, parent, k);
            }
            program.Inherits = inheritNames.ToArray();

            foreach (var g in parsed.Globals)
            {
                if (g.Init == null) continue;
                int index = Array.FindIndex(program.Variables, v => v.Name == g.Name);
                if (index < 0) continue;
                var (initFn, initOwner) = compiler.CompileInitializer(g.Init);
                program.Initializers.Add((index, initFn, initOwner));
            }

            // Resolve deferred references to inherited functions and globals.
            ResolveDeferred(program);
            return program;
        }
        finally
        {
            inProgress.Remove(objectName);
        }
    }

    Program CompileInherited(string path, HashSet<string> inProgress)
    {
        if (_inheritCache.TryGetValue(path, out var cached)) return cached;
        string rel = path.TrimStart('/');
        string basePath = System.IO.Path.Combine(_config.MudlibDirectory, rel);
        string sourcePath = null;
        foreach (var ext in new[] { ".lpc", ".c" })
            if (System.IO.File.Exists(basePath + ext)) { sourcePath = basePath + ext; break; }
        if (sourcePath == null) return null;
        var program = CompileFile(path, _config.ReadSource(sourcePath), sourcePath, inProgress);
        // Inheriting loads the parent blueprint: find_object() sees it and
        // its create() runs, as in FluffOS.
        if (RegisterInheritedProgram != null) program = RegisterInheritedProgram(path, program);
        _inheritCache[path] = program;
        return program;
    }

    static readonly Dictionary<string, string[]> _emptyClasses = new();

    /// <summary>
    /// Merge parent functions/variables into child. Parent global variable
    /// indices are shifted by the child's variable count; parent functions are
    /// added under an alias "<name>@<parent file>" so ::name() can find them.
    /// </summary>
    void MergeInherit(Program child, Program parent, int inheritOrder)
    {
        int baseVar = child.Variables.Length;
        var vars = child.Variables.ToList();
        foreach (var v in parent.Variables) vars.Add(new VariableDef { Name = v.Name, Type = v.Type, NoSave = v.NoSave, ClassName = v.ClassName });
        child.Variables = vars.ToArray();

        // Merge the parent constant pool: map each parent constant to its index in
        // the child pool so inherited code keeps resolving its literals.
        var constMap = new int[parent.Constants.Length];
        var childConsts = child.Constants.ToList();
        // Dictionary lookup (first occurrence wins, as FindIndex did):
        // linear scans made merging a large parent into thousands of
        // children quadratic -- a 5.6k-file legacy tree took minutes.
        static string ConstKey(LpcValue v) => v switch
        {
            LpcInt i => "i" + i.Value,
            LpcFloat f => "f" + f.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            LpcString s => "s" + s.ToString(),
            LpcUndefined => "u",
            _ => null,
        };
        var constIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < childConsts.Count; i++)
        {
            string k = ConstKey(childConsts[i]);
            if (k != null) constIndex.TryAdd(k, i);
        }
        for (int ci = 0; ci < parent.Constants.Length; ci++)
        {
            string k = ConstKey(parent.Constants[ci]);
            int found = k != null && constIndex.TryGetValue(k, out int hit) ? hit
                : childConsts.FindIndex(c => Values.Equal(c, parent.Constants[ci]));
            if (found < 0)
            {
                found = childConsts.Count;
                childConsts.Add(parent.Constants[ci]);
                if (k != null) constIndex.TryAdd(k, found);
            }
            constMap[ci] = found;
        }
        child.Constants = childConsts.ToArray();

        // Merge string tables similarly (function names are referenced by string).
        var strMap = new int[parent.Strings.Length];
        var childStrs = child.Strings.ToList();
        var strIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < childStrs.Count; i++) strIndex.TryAdd(childStrs[i], i);
        for (int si = 0; si < parent.Strings.Length; si++)
        {
            if (!strIndex.TryGetValue(parent.Strings[si], out int found))
            {
                found = childStrs.Count;
                childStrs.Add(parent.Strings[si]);
                strIndex[parent.Strings[si]] = found;
            }
            strMap[si] = found;
        }
        child.Strings = childStrs.ToArray();

        var functions = child.Functions.ToList();
        var fnByName = new Dictionary<string, FunctionDef>(StringComparer.Ordinal);
        var fnIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < functions.Count; i++)
        {
            fnByName.TryAdd(functions[i].Name, functions[i]);
            fnIndexByName.TryAdd(functions[i].Name, i);
        }
        var pendingCode = new List<(FunctionDef Clone, FunctionDef Parent)>();
        foreach (var pf in parent.Functions)
        {
            var over = fnByName.TryGetValue(pf.Name, out var ov) && !ov.Name.Contains("@") ? ov : null;
            if (over != null && over.ReturnType != pf.ReturnType && over.ReturnType != "mixed" && pf.ReturnType != "mixed")
                OnWarning?.Invoke(child.FileName,
                    "Function " + pf.Name + " inherited from '" + parent.FileName + "' redefined with different return type (" +
                    pf.ReturnType + " vs " + over.ReturnType + ")\n");
            string alias = pf.Name + "@" + parent.FileName;
            // Always register the alias, and the plain name when not overridden.
            // Code is cloned in a second pass once every parent function index
            // has its child-program index (Op.Call operands are program-local).
            if (!fnByName.ContainsKey(alias))
            {
                var clone = CloneFunction(pf, baseVar, constMap, strMap);
                clone.ProgramOwner = parent.FileName;
                clone.Name = alias;
                fnIndexByName[alias] = functions.Count;
                fnByName[alias] = clone;
                functions.Add(clone);
                pendingCode.Add((clone, pf));
            }
            if (!fnByName.ContainsKey(pf.Name))
            {
                var plain = CloneFunction(pf, baseVar, constMap, strMap);
                plain.ProgramOwner = parent.FileName;
                fnIndexByName[pf.Name] = functions.Count;
                fnByName[pf.Name] = plain;
                functions.Add(plain);
                pendingCode.Add((plain, pf));
            }
        }
        // Parent-local Op.Call indices -> child indices. Private functions bind
        // to the parent implementation (alias); others dispatch virtually to
        // the plain name (child override when present).
        var fnMap = new int[parent.Functions.Length];
        for (int pi = 0; pi < parent.Functions.Length; pi++)
        {
            var pf = parent.Functions[pi];
            string want = pf.IsPrivate || pf.Name.StartsWith("__expr") || pf.Name.StartsWith("__lambda") ? pf.Name + "@" + parent.FileName : pf.Name;
            int idx = fnIndexByName.TryGetValue(want, out int wi) ? wi : -1;
            if (idx < 0) idx = fnIndexByName.TryGetValue(pf.Name + "@" + parent.FileName, out int ai) ? ai : -1;
            fnMap[pi] = idx;
        }
        int classOffset = child.ClassNames.Length;
        child.ClassNames = child.ClassNames.Concat(parent.ClassNames).ToArray();
        child.ClassInfo = child.ClassInfo.Concat(parent.ClassInfo).ToArray();
        // PushFunction references to compiler-generated __expr/__lambda
        // functions must bind to the parent alias, not a same-named child one.
        var pushFnMap = new Dictionary<int, int>();
        var childStrList = child.Strings.ToList();
        var childStrIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < childStrList.Count; i++) childStrIndex.TryAdd(childStrList[i], i);
        var privateNames = new HashSet<string>(parent.Functions.Where(f => f.IsPrivate).Select(f => f.Name));
        for (int si = 0; si < parent.Strings.Length; si++)
        {
            string nm = parent.Strings[si];
            if (nm.StartsWith("__expr") || nm.StartsWith("__lambda") || privateNames.Contains(nm))
            {
                string alias = nm + "@" + parent.FileName;
                if (!childStrIndex.TryGetValue(alias, out int idx))
                { idx = childStrList.Count; childStrList.Add(alias); childStrIndex[alias] = idx; }
                pushFnMap[si] = idx;
            }
        }
        child.Strings = childStrList.ToArray();
        foreach (var (clone, pf) in pendingCode)
            clone.Code = CloneCode(pf.Code, baseVar, constMap, strMap, fnMap, classOffset, pushFnMap);
        child.Functions = functions.ToArray();

        // Offset initializer variable indices and code of inherited initializers.
        foreach (var (idx, init, owner) in parent.Initializers)
        {
            // The initializer's code runs against its own owner program (its own
            // constant/string pools), so only global slots need rebasing.
            var code = CloneCode(init.Code, baseVar, null, null);
            var fn = new FunctionDef { Name = init.Name, ArgCount = init.ArgCount, LocalCount = init.LocalCount, Code = code };
            child.Initializers.Add((idx + baseVar, fn, owner));
        }
        child.ClassFieldNames = child.ClassFieldNames.Concat(parent.ClassFieldNames).ToArray();
    }

    static FunctionDef CloneFunction(FunctionDef fn, int varOffset, int[] constMap, int[] strMap)
    {
        return new FunctionDef
        {
            Name = fn.Name, ArgCount = fn.ArgCount, LocalCount = fn.LocalCount,
            IsPrivate = fn.IsPrivate, IsProtected = fn.IsProtected, IsNomask = fn.IsNomask, IsStatic = fn.IsStatic, IsVarargs = fn.IsVarargs, IsAsync = fn.IsAsync,
            ProgramOwner = fn.ProgramOwner, ReturnType = fn.ReturnType, ParamTypes = fn.ParamTypes,
            HasRestParam = fn.HasRestParam, RefParams = fn.RefParams,
            Code = CloneCode(fn.Code, varOffset, constMap, strMap),
        };
    }

    /// <summary>
    /// Copy inherited bytecode, rebasing global-variable slots, constant-pool
    /// indices and string-table indices onto the child program's tables.
    /// </summary>
    static List<Instruction> CloneCode(List<Instruction> code, int varOffset, int[] constMap, int[] strMap, int[] fnMap = null, int classOffset = 0, Dictionary<int, int> pushFnMap = null)
    {
        var result = new List<Instruction>(code.Count);
        foreach (var ins in code)
        {
            var copy = new Instruction { Op = ins.Op, A = ins.A, B = ins.B, C = ins.C, D = ins.D, E = ins.E, F = ins.F, Line = ins.Line };
            if (ins.Op == Op.PushGlobal && ins.A < 0 && strMap != null && -1 - ins.A < strMap.Length)
                copy.A = -1 - strMap[-1 - ins.A];
            else if (varOffset != 0 && (ins.Op == Op.PushGlobal || ins.Op == Op.AssignGlobal || ins.Op == Op.StoreGlobal))
                copy.A = ins.A + varOffset;
            if (constMap != null && constMap.Length > 0 && ins.Op == Op.Push)
            {
                if (ins.A >= 0 && ins.A < constMap.Length) copy.A = constMap[ins.A];
            }
            if (classOffset != 0 && ins.Op == Op.MakeClass) copy.A = ins.A + classOffset;
            if (fnMap != null && (ins.Op == Op.Call || ins.Op == Op.PushExprFunction) && ins.A >= 0 && ins.A < fnMap.Length && fnMap[ins.A] >= 0)
                copy.A = fnMap[ins.A];
            if (strMap != null && ins.Op == Op.Call && ins.A < 0 && ins.B >= 0 && ins.B < strMap.Length)
                copy.B = strMap[ins.B];
            // PushBoundFunction's A is the bound-argument count, not a string index.
            if (strMap != null && ins.A >= 0 && (ins.Op == Op.PushString || ins.Op == Op.CallEfun || ins.Op == Op.CallOther
                || ins.Op == Op.PushFunction
                || ins.Op == Op.AssignGlobalName || ins.Op == Op.StoreGlobalName))
            {
                if (ins.Op == Op.PushFunction && pushFnMap != null && pushFnMap.TryGetValue(ins.A, out int aliasIdx))
                    copy.A = aliasIdx;
                else if (ins.A < strMap.Length) copy.A = strMap[ins.A];
            }
            result.Add(copy);
        }
        return result;
    }

    /// <summary>
    /// After inheritance merging, rewrite deferred references: Call -2 by name,
    /// base:: calls -3 and PushGlobal with a negative string-index operand.
    /// </summary>
    static void ResolveDeferred(Program program)
    {
        for (int si = 0; si < program.Strings.Length; si++)
        {
            int slot = Array.FindIndex(program.Variables, v => v.Name == program.Strings[si]);
            if (slot >= 0) program.GlobalNameMap[program.Strings[si]] = slot;
        }
        foreach (var fn in program.Functions)
        {
            foreach (var ins in fn.Code)
            {
                if (ins.Op == Op.Call && ins.A == -2)
                {
                    // Resolve to a local/inherited function when possible; otherwise
                    // leave the deferred call for runtime lookup (efun/simul_efun),
                    // which is how FluffOS resolves unknown names.
                    int idx = program.FunctionIndex(program.Strings[ins.B]);
                    if (idx >= 0) ins.A = idx;
                }
                else if (ins.Op == Op.Call && ins.A == -3)
                {
                    string name = program.Strings[ins.B];
                    int idx = -1;
                    if (ins.C >= 0 && ins.C < program.Inherits.Length)
                        idx = program.FunctionIndex(name + "@" + program.Inherits[ins.C]);
                    if (idx < 0)
                        foreach (var inh in program.Inherits)
                        {
                            idx = program.FunctionIndex(name + "@" + inh);
                            if (idx >= 0) break;
                        }
                    if (idx < 0)
                        for (int fi = 0; fi < program.Functions.Length; fi++)
                            if (program.Functions[fi].Name.StartsWith(name + "@")) { idx = fi; break; }
                    if (idx < 0) idx = program.FunctionIndex(name);
                    if (idx < 0) throw new LpcCompileException("Undefined inherited function '" + name + "'");
                    ins.A = idx;
                }
                else if (ins.Op == Op.PushGlobal && ins.A < 0)
                {
                    string nm = program.Strings[-1 - ins.A];
                    if (!program.GlobalNameMap.ContainsKey(nm))
                    {
                        // Bare inherited function reference: base_fn as a value.
                        if (program.FunctionIndex(nm) >= 0) { ins.Op = Op.PushFunction; ins.A = -1 - ins.A; }
                        else throw new LpcCompileException("Undefined variable '" + nm + "'");
                    }
                }
            }
        }
    }
}
