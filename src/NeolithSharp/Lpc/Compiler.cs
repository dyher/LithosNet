using NeolithSharp.Core;

namespace NeolithSharp.Lpc;

// Bytecode for the Neolith-Sharp VM: a stack machine with locals, globals and
// constants, closely modelled on the MudOS/Neolith opcode set.
public enum Op : byte
{
    Push, PushString, PushZero, PushOne, PushUndefined,
    PushLocal, PushGlobal,
    Pop, Dup, Dup2, Dup3, Swap,
    Add, Sub, Mul, Div, Mod, And, Or, Xor, Not, Neg, LShift, RShift, CompoundAdd,
    Eq, Ne, Lt, Gt, Le, Ge,
    Inc, Dec,
    AssignLocal, AssignGlobal, StoreLocal, StoreGlobal,
    Index, IndexReverse, IndexRange, MemberIndex, MakeClass, CallExprMember, MemberIncDec, IndexIncDec,   // IndexRange A: 1 = <start, 2 = <end
    IndexLvalue, IndexRangeLvalue, IndexRangeLvalueChecked,
    PushArray, PushMapping,
    PushFunction, PushBoundFunction, PushExprFunction,
    Call, CallEfun, CallOther, CallExpr, New,
    Return,
    Jump, JumpIfZero, JumpIfNonZero, AndJump, OrJump, NullishJump, JumpIfUndefined, BranchWhenZero,
    Catch, EndCatch, Acatch, EndAcatch, Await,
    Sscanf,
    ForeachNext, ForeachWriteback,
    ArrayConcat,
    DefaultArg,
    ExpandVarargs,   // pop an array and push its elements (f(arr...) call-site spread)
    ThisObject, ThisPlayer, PreviousObject,
    PushObject,      // operand: object name const -> load object
    AssignGlobalName, StoreGlobalName,   // operand: string const name, resolved after inherit merge
    Deref, DerefStore,   // ref parameter read-through / write-through
    MakeRefLocal, MakeRefGlobal, MakeRefIndex, MakeDeadRef, MakeCellRef, MakeRefIndexOwner,   // build an LpcRef to an lvalue
    ToInt, ToFloat, ToBuffer, ThrowMsg,   // static type coercion for op= / declarations
    Nop, BitNot,
    TimeStart, TimeEnd,   // time_expression: push elapsed microseconds
}

public sealed class Instruction
{
    public Op Op;
    public int A;
    public int B;
    public int C;
    public int D;
    public int E;
    public int F;
    public int Line;
    public override string ToString() => Op + (A != 0 || B != 0 || C != 0 || D != 0 || E != 0 ? " " + A + "," + B + "," + C + "," + D + "," + E : "");
}

public sealed class CompiledFunction
{
    public string Name = "";
    public int ArgCount;
    public int LocalCount;
    public List<Instruction> Code = new();
    public bool IsPrivate, IsProtected, IsNomask, IsStatic, IsVarargs, HasRestParam, IsAsync;
    public bool[] RefParams = Array.Empty<bool>();
    public string ProgramOwner = "";
    public string ReturnType = "mixed";
    public string[] ParamTypes = Array.Empty<string>();
    public int Index;
}

/// <summary>
/// Compiles a parsed LPC file into per-function instruction lists, resolving
/// identifiers to locals, object globals, efuns and mudlib functions.
/// </summary>
public sealed class Compiler
{
    readonly ParsedFile _parsed;
    public static Func<string, string, bool> ValidOverride;   // efun name -> allowed (master valid_override)
    readonly EfunTable _efuns;
    readonly Driver.SimulEfunRegistry _simul;
    readonly List<string> _strings = new();
    readonly Dictionary<string, int> _stringIndex = new(StringComparer.Ordinal);
    readonly List<LpcValue> _constants = new();
    readonly List<CompiledFunction> _functions = new();
    readonly Dictionary<string, int> _functionIndex = new(StringComparer.Ordinal);
    readonly List<string> _globals = new();
    readonly Dictionary<string, int> _globalsIndex = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _globalTypes = new(StringComparer.Ordinal);
    int _awaitForbidden;
    string _awaitForbiddenMsg;
    int _catchDepth;
    readonly List<string[]> _classes = new();
    // Active $(expr) capture slots while compiling a closure body.
    Dictionary<DollarCaptureExpr, int> _captureSlots;

    public Program Program { get; } = new();

    public Compiler(ParsedFile parsed, EfunTable efuns, Driver.SimulEfunRegistry simul)
    {
        _parsed = parsed;
        _efuns = efuns;
        _simul = simul;
    }

    sealed class Scope
    {
        public Dictionary<string, int> Locals = new(StringComparer.Ordinal);
        public HashSet<int> RefSlots = new();   // slots holding an LpcRef (ref parameters)
        public Dictionary<int, string> LocalTypes = new();   // slot -> declared base type
        public int NextSlot, MaxSlot;
        public CompiledFunction Fn;
        public List<Instruction> Code;
    }

    Scope _scope;
    readonly HashSet<string> _closedScopeNames = new(StringComparer.Ordinal);
    HashSet<string> _paramNames = new(StringComparer.Ordinal);
    int _blockDepth;
    int _line;

    // Block scoping: snapshot locals, restore on exit; names declared inside
    // become unusable afterwards (unless redeclared or a global of that name).
    (Dictionary<string, int> Locals, int NextSlot) PushScope()
        => (new Dictionary<string, int>(_scope.Locals, StringComparer.Ordinal), _scope.NextSlot);

    void PopScope((Dictionary<string, int> Locals, int NextSlot) saved)
    {
        foreach (var name in _scope.Locals.Keys)
            if (!saved.Locals.ContainsKey(name) && !name.StartsWith("__"))
                _closedScopeNames.Add(name);
        _scope.Locals = saved.Locals;
        _scope.NextSlot = saved.NextSlot;
    }

    void CheckClosedScope(string name)
    {
        if (_closedScopeNames.Contains(name) && !_scope.Locals.ContainsKey(name) && !_globalsIndex.ContainsKey(name))
            throw new LpcCompileException("Undefined variable " + name + " (declared in a closed scope)", _line);
    }
    int _loopDepth;
    int _anonCount;
    readonly Stack<List<int>> _breakJumps = new();
    readonly Stack<List<int>> _continueJumps = new();

    public List<CompiledFunction> CompileAll()
    {
        foreach (var g in _parsed.Globals)
        {
            if (_globalsIndex.ContainsKey(g.Name)) throw new LpcCompileException("Duplicate global " + g.Name, g.Line);
            _globalsIndex[g.Name] = _globals.Count;
            _globals.Add(g.Name);
            _globalTypes[g.Name] = g.Type;
        }
        foreach (var cls in _parsed.Classes) _classes.Add(cls.Fields.Select(f => f.Name).ToArray());
        foreach (var fn in _parsed.Functions)
        {
            if (fn.Body == null) continue;
            if (_functionIndex.ContainsKey(fn.Name)) throw new LpcCompileException("Duplicate function " + fn.Name, fn.Line);
            _functionIndex[fn.Name] = _functions.Count;
            _functions.Add(new CompiledFunction
            {
                Name = fn.Name, ArgCount = fn.Params.Count, Index = _functions.Count, ReturnType = fn.ReturnType,
                IsPrivate = fn.IsPrivate, IsProtected = fn.IsProtected, IsNomask = fn.IsNomask, IsStatic = fn.IsStatic, IsVarargs = fn.IsVarargs || fn.Params.Any(p => p.Default != null), IsAsync = fn.IsAsync,
                HasRestParam = fn.Params.Count > 0 && fn.Params[^1].IsRest,
                RefParams = fn.Params.Select(p => p.IsRef).ToArray(), ParamTypes = fn.Params.Select(p => p.Type).ToArray(),
            });
        }
        foreach (var fn in _parsed.Functions)
        {
            if (fn.Body != null) CompileFunction(fn);
        }
        Program.Strings = _strings.ToArray();
        Program.Constants = _constants.ToArray();
        Program.Functions = _functions.Select(ToDef).ToArray();
        Program.Variables = _parsed.Globals.Select(g => new VariableDef { Name = g.Name, Type = 0, NoSave = g.IsNosave || g.IsStatic,
            ClassName = g.Type != null && g.Type.StartsWith("class ") ? g.Type.Substring(6).Trim() : null }).ToArray();
        Program.ClassNames = _classes.Select((c, i) => "class" + i).ToArray();
        return _functions;
    }

    FunctionDef ToDef(CompiledFunction cf) => new()
    {
        Name = cf.Name, Address = 0, ArgCount = cf.ArgCount, LocalCount = cf.LocalCount,
        IsPrivate = cf.IsPrivate, IsProtected = cf.IsProtected, IsNomask = cf.IsNomask, IsStatic = cf.IsStatic, IsVarargs = cf.IsVarargs, IsAsync = cf.IsAsync,
        HasRestParam = cf.HasRestParam,
        RefParams = cf.RefParams, ReturnType = cf.ReturnType, ParamTypes = cf.ParamTypes,
        Code = cf.Code,
    };

    int StrConst(string s)
    {
        if (_stringIndex.TryGetValue(s, out var i)) return i;
        i = _strings.Count;
        _strings.Add(s);
        _stringIndex[s] = i;
        return i;
    }

    int ValConst(LpcValue v)
    {
        for (int i = 0; i < _constants.Count; i++) if (Values.Equal(_constants[i], v)) return i;
        _constants.Add(v);
        return _constants.Count - 1;
    }

    void CompileFunction(FuncDecl fn)
    {
        var cf = _functions[_functionIndex[fn.Name]];
        _scope = new Scope { Fn = cf, Code = cf.Code };
        _paramNames = new HashSet<string>(fn.Params.Select(p => p.Name), StringComparer.Ordinal);
        _blockDepth = 0;
        for (int i = 0; i < fn.Params.Count; i++)
        {
            var p = fn.Params[i];
            int slot = _scope.NextSlot++;
            _scope.Locals[p.Name.Length > 0 ? p.Name : "__arg" + i] = slot;
            if (p.IsRef) _scope.RefSlots.Add(slot);
        }
        _scope.MaxSlot = _scope.NextSlot;
        for (int i = 0; i < fn.Params.Count; i++)
        {
            var p = fn.Params[i];
            if (p.Default == null) continue;
            Emit(Op.DefaultArg, i);
            int skip = EmitJump(Op.JumpIfNonZero);
            // FluffOS default arguments are function literals (: expr :), evaluated
            // at call time; NeolithSharp's `=` defaults are plain expressions.
            if (p.Default is FunctionRefExpr)
            {
                CompileExpr(p.Default);
                Emit(Op.CallExpr, -1);   // default: evaluate in caller's context
            }
            else CompileExpr(p.Default);
            Emit(Op.AssignLocal, _scope.Locals[p.Name.Length > 0 ? p.Name : "__arg" + i]);
            PatchJump(skip);
        }
        CompileStmt(fn.Body);
        Emit(Op.PushZero);
        Emit(Op.Return);
        cf.LocalCount = _scope.MaxSlot;
    }

    void Emit(Op op, int a = 0, int b = 0, int c = 0) => _scope.Code.Add(new Instruction { Op = op, A = a, B = b, C = c, Line = _line });
    void Emit5(Op op, int a, int b, int c, int d) => _scope.Code.Add(new Instruction { Op = op, A = a, B = b, C = c, D = d, Line = _line });

    int EmitJump(Op op)
    {
        _scope.Code.Add(new Instruction { Op = op, Line = _line });
        return _scope.Code.Count - 1;
    }

    void PatchJump(int index, int target = -1) => _scope.Code[index].A = target < 0 ? _scope.Code.Count : target;

    int AllocLocal(string name)
    {
        if (_scope.Locals.TryGetValue(name, out var slot)) return slot;
        slot = _scope.NextSlot++;
        if (slot > 255) throw new LpcCompileException("Too many local variables (max 256)");
        _scope.Locals[name] = slot;
        if (_scope.NextSlot > _scope.MaxSlot) _scope.MaxSlot = _scope.NextSlot;
        return slot;
    }

    bool TryLocal(string name, out int slot) => _scope.Locals.TryGetValue(name, out slot);

    /// <summary>The base type name without array stars ("int *" -> "int").</summary>
    static string BaseTypeOf(string type)
    {
        if (type == null) return "mixed";
        int sp = type.IndexOf(' ');
        return sp < 0 ? type : type.Substring(0, sp);
    }

    string DeclaredBaseType(string name)
    {
        string type = null;
        if (TryLocal(name, out int slot)) _scope.LocalTypes.TryGetValue(slot, out type);
        else _globalTypes.TryGetValue(name, out type);
        return type == null ? null : BaseTypeOf(type);
    }

    /// <summary>Coerce the top of stack to the declared type of a named variable.</summary>
    void CoerceForTarget(string name)
    {
        string type = null;
        if (TryLocal(name, out int slot)) _scope.LocalTypes.TryGetValue(slot, out type);
        else _globalTypes.TryGetValue(name, out type);
        if (type != null) CoerceTo(type);
    }

    /// <summary>Emit the static coercion a declared int/float target applies to a value.</summary>
    void CoerceTo(string type)
    {
        if (type.TrimEnd().EndsWith("*")) return;
        switch (BaseTypeOf(type))
        {
            case "int": Emit(Op.ToInt); break;
            case "float": Emit(Op.ToFloat); break;
            case "buffer": Emit(Op.ToBuffer); break;
        }
    }

    // ---- statements ----

    static bool IsPrunable(Expr e) => e switch
    {
        LiteralExpr => true,
        IdentExpr => true,
        IndexExpr ix => IsPrunable(ix.Target) && (ix.Index == null || IsPrunable(ix.Index)) && (ix.RangeEnd == null || IsPrunable(ix.RangeEnd)),
        BinaryExpr b => IsPrunable(b.Left) && IsPrunable(b.Right),
        UnaryExpr u => u.Op != "await" && IsPrunable(u.Operand),
        CallOtherExpr co => co.Args == null && IsPrunable(co.Target),
        _ => false,
    };

    void CompileStmt(Stmt s)
    {
        if (s == null) return;
        _line = s.Line;
        switch (s)
        {
            case BlockStmt b:
                {
                    var saved = PushScope();
                    _blockDepth++;
                    foreach (var st in b.Body) CompileStmt(st);
                    _blockDepth--;
                    PopScope(saved);
                }
                break;
            case ExprStmt e:
                if (_catchDepth == 0 && IsPrunable(e.Expr)) break;
                CompileExpr(e.Expr);
                Emit(Op.Pop);
                break;
            case DeclStmt d:
                foreach (var (name, init) in d.Decls)
                {
                    if (_blockDepth <= 1 && _paramNames.Contains(name))
                        throw new LpcCompileException("Redeclaration of parameter " + name, d.Line);
                    _closedScopeNames.Remove(name);
                    int slot = AllocLocal(name);
                    _scope.LocalTypes[slot] = BaseTypeOf(d.Type);
                    if (init != null) { CompileExpr(init); CoerceTo(d.Type); Emit(Op.AssignLocal, slot); }
                    else { Emit(Op.PushUndefined); Emit(Op.AssignLocal, slot); }
                }
                break;
            case IfStmt i:
                CompileExpr(i.Cond);
                int elseJump = EmitJump(Op.JumpIfZero);
                CompileStmt(i.Then);
                if (i.Else != null)
                {
                    int endJump = EmitJump(Op.Jump);
                    PatchJump(elseJump);
                    CompileStmt(i.Else);
                    PatchJump(endJump);
                }
                else PatchJump(elseJump);
                break;
            case WhileStmt w:
                {
                    int start = _scope.Code.Count;
                    BeginLoop();
                    CompileExpr(w.Cond);
                    int exit = EmitJump(Op.JumpIfZero);
                    CompileStmt(w.Body);
                    Emit(Op.Jump, start);
                    PatchJump(exit);
                    EndLoop(start);
                    break;
                }
            case DoWhileStmt dw:
                {
                    int start = _scope.Code.Count;
                    BeginLoop();
                    CompileStmt(dw.Body);
                    int cont = _scope.Code.Count;
                    CompileExpr(dw.Cond);
                    Emit(Op.JumpIfNonZero, start);
                    EndLoop(cont);
                    break;
                }
            case ForStmt f:
                {
                    var savedFor = PushScope();
                    if (f.Init != null) CompileStmt(f.Init);
                    int start = _scope.Code.Count;
                    BeginLoop();
                    int exit = -1;
                    if (f.Cond != null) { CompileExpr(f.Cond); exit = EmitJump(Op.JumpIfZero); }
                    CompileStmt(f.Body);
                    int cont = _scope.Code.Count;
                    if (f.Step != null) { CompileExpr(f.Step); Emit(Op.Pop); }
                    Emit(Op.Jump, start);
                    if (exit >= 0) PatchJump(exit);
                    EndLoop(cont);
                    PopScope(savedFor);
                    break;
                }
            case ForeachStmt fe:
                {
                    int iter = AllocLocal("__iter" + _anonCount);
                    int counter = AllocLocal("__count" + _anonCount);
                    int index = fe.IndexVar != null ? AllocLocal(fe.IndexVar) : -1;
                    int value = AllocLocal(fe.Var);
                    _scope.LocalTypes.Remove(value);
                    if (index >= 0) _scope.LocalTypes.Remove(index);
                    _anonCount++;
                    CompileExpr(fe.Container);
                    Emit(Op.AssignLocal, iter);
                    Emit(Op.PushZero);
                    Emit(Op.AssignLocal, counter);
                    BeginLoop();
                    int loopStart = _scope.Code.Count;
                    // ForeachNext: A = end target, B = counter, C = index local (-1 none), D = value local.
                    Emit(Op.ForeachNext, 0, counter, index);
                    _scope.Code[^1].D = value;
                    _scope.Code[^1].E = iter;
                    _scope.Code[^1].F = fe.IsRef ? 1 : 0;
                    var instr = _scope.Code[^1];
                    if (fe.IsRef) _scope.RefSlots.Add(value);
                    bool globalForeach = _globalTypes.ContainsKey(fe.Var);
                    bool forbidAwait = globalForeach || fe.IsRef;
                    string prevAwaitMsg = _awaitForbiddenMsg;
                    if (forbidAwait)
                    {
                        _awaitForbidden++;
                        _awaitForbiddenMsg = globalForeach
                            ? "cannot suspend inside foreach over a GLOBAL loop variable\n"
                            : "cannot suspend inside foreach over a ref loop variable\n";
                    }
                    CompileStmt(fe.Body);
                    if (fe.IsRef) _scope.RefSlots.Remove(value);
                    if (forbidAwait) { _awaitForbidden--; _awaitForbiddenMsg = prevAwaitMsg; }
                    if (fe.IsRef)
                    {
                        Emit(Op.ForeachWriteback, 0, counter, index);
                        _scope.Code[^1].D = value;
                        _scope.Code[^1].E = iter;
                    }
                    int cont = _scope.Code.Count;
                    Emit(Op.Jump, loopStart);
                    int end = _scope.Code.Count;
                    instr.A = end;
                    EndLoop(cont);
                    break;
                }
            case SwitchStmt sw:
                CompileSwitch(sw);
                break;
            case ReturnStmt r:
                if (r.Value != null) CompileExpr(r.Value); else Emit(Op.PushZero);
                if (_scope.Fn != null) CoerceTo(_scope.Fn.ReturnType);
                Emit(Op.Return);
                break;
            case BreakStmt _:
                if (_breakJumps.Count == 0) throw new LpcCompileException("break outside loop/switch", s.Line);
                _breakJumps.Peek().Add(EmitJump(Op.Jump));
                break;
            case ContinueStmt _:
                if (_continueJumps.Count == 0) throw new LpcCompileException("continue outside loop", s.Line);
                _continueJumps.Peek().Add(EmitJump(Op.Jump));
                break;
            case TimeExprStmt te:
                CompileExpr(te.Expr);
                Emit(Op.Pop);
                break;
            case LabelStmt _:
                break;
            case GotoStmt _:
                throw new LpcCompileException("goto is not supported", s.Line);
            default:
                throw new LpcCompileException("statement not supported: " + s.GetType().Name, s.Line);
        }
    }

    void BeginLoop()
    {
        _loopDepth++;
        _breakJumps.Push(new List<int>());
        _continueJumps.Push(new List<int>());
    }

    void EndLoop(int continueTarget)
    {
        int end = _scope.Code.Count;
        foreach (var j in _breakJumps.Pop()) PatchJump(j, end);
        foreach (var j in _continueJumps.Pop()) PatchJump(j, continueTarget);
        _loopDepth--;
    }

    void CompileSwitch(SwitchStmt sw)
    {
        CompileExpr(sw.Value);
        _breakJumps.Push(new List<int>());
        var casePatches = new List<(int Jump, int CaseIndex)>();
        for (int ci = 0; ci < sw.Cases.Count; ci++)
        {
            foreach (var label in sw.Cases[ci].Labels)
            {
                if (label is RangeExpr rng)
                {
                    // FluffOS: case 1..10 / case ..20 / case 21..
                    if (rng.From != null)
                    {
                        Emit(Op.Dup);
                        CompileExpr(rng.From);
                        Emit(Op.Ge);
                        if (rng.To != null)
                        {
                            int jz = EmitJump(Op.JumpIfZero);
                            Emit(Op.Dup);
                            CompileExpr(rng.To);
                            Emit(Op.Le);
                            casePatches.Add((EmitJump(Op.JumpIfNonZero), ci));
                            PatchJump(jz);
                        }
                        else casePatches.Add((EmitJump(Op.JumpIfNonZero), ci));
                    }
                    else
                    {
                        Emit(Op.Dup);
                        CompileExpr(rng.To);
                        Emit(Op.Le);
                        casePatches.Add((EmitJump(Op.JumpIfNonZero), ci));
                    }
                    continue;
                }
                Emit(Op.Dup);
                CompileExpr(label);
                Emit(Op.Eq);
                casePatches.Add((EmitJump(Op.JumpIfNonZero), ci));
            }
        }
        Emit(Op.Pop);
        int defaultJump = EmitJump(Op.Jump);
        var starts = new int[sw.Cases.Count];
        for (int ci = 0; ci < sw.Cases.Count; ci++)
        {
            starts[ci] = _scope.Code.Count;
            foreach (var st in sw.Cases[ci].Body) CompileStmt(st);
        }
        int end = _scope.Code.Count;
        foreach (var (jump, ci) in casePatches) PatchJump(jump, starts[ci]);
        int defIdx = sw.Cases.FindIndex(c => c.IsDefault);
        PatchJump(defaultJump, defIdx >= 0 ? starts[defIdx] : end);
        foreach (var j in _breakJumps.Pop()) PatchJump(j, end);
    }

    // ---- expressions ----

    int _exprDepth;
    void CompileExpr(Expr e)
    {
        if (e == null) { Emit(Op.PushZero); return; }
        if (++_exprDepth > 2000) { _exprDepth--; throw new LpcCompileException("expression nested too deeply", e.Line); }
        try { CompileExprInner(e); } finally { _exprDepth--; }
    }

    void CompileExprInner(Expr e)
    {
        _line = e.Line;
        switch (e)
        {
            case LiteralExpr lit:
                switch (lit.Value)
                {
                    case LpcInt i when i.Value == 0: Emit(Op.PushZero); break;
                    case LpcInt i when i.Value == 1: Emit(Op.PushOne); break;
                    default: Emit(Op.Push, ValConst(lit.Value)); break;
                }
                break;
            case IdentExpr id:
                CompileIdent(id.Name);
                break;
            case ArrayExpr arr:
                CompileArrayLiteral(arr);
                break;
            case MappingExpr map:
                foreach (var kv in map.Entries) { CompileExpr(kv.Key); CompileExpr(kv.Value); }
                Emit(Op.PushMapping, map.Entries.Count);
                break;
            case BinaryExpr bin:
                CompileExpr(bin.Left);
                CompileExpr(bin.Right);
                Emit(OpForBinary(bin.Op));
                break;
            case LogicalExpr log:
                CompileExpr(log.Left);
                {
                    // ?? only falls through on undefined, not on falsy values.
                    int j = EmitJump(log.IsNullish ? Op.NullishJump : log.IsAnd ? Op.AndJump : Op.OrJump);
                    CompileExpr(log.Right);
                    PatchJump(j);
                }
                break;
            case UnaryExpr un:
                if (un.Op == "await" && _awaitForbidden > 0)
                {
                    Emit(Op.ThrowMsg, StrConst(_awaitForbiddenMsg ?? "cannot suspend inside foreach\n"));
                    break;
                }
                CompileExpr(un.Operand);
                Emit(un.Op switch { "-" => Op.Neg, "!" => Op.Not, "~" => Op.BitNot, "await" => Op.Await, _ => throw new LpcCompileException("bad unary " + un.Op) });
                break;
            case AssignExpr asg:
                CompileAssign(asg);
                break;
            case IncDecExpr inc:
                CompileIncDec(inc);
                break;
            case IndexExpr idx:
                CompileIndex(idx);
                break;
            case CallExpr call:
                CompileCall(call);
                break;
            case CallOtherExpr co:
                CompileCallOther(co);
                break;
            case OptionalChainExpr oc:
                CompileExpr(oc.Target);
                Emit(Op.Dup);
                int ocJump = EmitJump(Op.JumpIfUndefined);
                if (oc.Index != null)
                {
                    CompileExpr(oc.Index);
                    Emit(Op.Index);
                }
                else if (oc.Args == null)
                {
                    Emit(Op.PushString, StrConst(oc.Name));
                    Emit(Op.MemberIndex, 1);
                }
                else
                {
                    CompileCallOther(new CallOtherExpr { Target = null, Name = oc.Name, Args = oc.Args, Line = oc.Line, TargetOnStack = true });
                }
                PatchJump(ocJump);
                break;
            case FunctionRefExpr fr:
                CompileFunctionRef(fr);
                break;
            case DollarCaptureExpr dc:
                if (_captureSlots == null || !_captureSlots.TryGetValue(dc, out int capSlot))
                    throw new LpcCompileException("$(...) capture outside a function literal", dc.Line);
                Emit(Op.PushLocal, capSlot);
                break;
            case CastExpr cast:
                CompileExpr(cast.Operand);
                break;
            case TernaryExpr ter:
                CompileExpr(ter.Cond);
                {
                    int j = EmitJump(Op.JumpIfZero);
                    CompileExpr(ter.Then);
                    int end = EmitJump(Op.Jump);
                    PatchJump(j);
                    CompileExpr(ter.Else);
                    PatchJump(end);
                }
                break;
            case CatchExpr ce when ce.IsTime:
                {
                    // time_expression runs its operand and yields elapsed microseconds.
                    Emit(Op.TimeStart);
                    if (ce.Operand is BlockExpr blk2 && !blk2.IsComma) CompileExpr(ce.Operand);
                    else { CompileExpr(ce.Operand); Emit(Op.Pop); }
                    Emit(Op.TimeEnd);
                }
                break;
            case CatchExpr ce:
                {
                    int j = EmitJump(ce.IsAsync ? Op.Acatch : Op.Catch);
                    _catchDepth++;
                    CompileExpr(ce.Operand);
                    _catchDepth--;
                    if (ce.Operand is BlockExpr blk && !blk.IsComma) Emit(Op.PushZero);
                    Emit(ce.IsAsync ? Op.EndAcatch : Op.EndCatch);
                    PatchJump(j);
                }
                break;
            case SscanfExpr ss:
                CompileSscanf(ss);
                break;
            case ExprMemberCallExpr emc:
                if (emc.Name == "__call__")
                {
                    // (*f)(args): call through a function value.
                    CompileExpr(emc.Target);
                    foreach (var a in emc.Args) CompileExpr(a);
                    Emit(Op.CallExpr, emc.Args.Count);
                }
                else
                {
                    CompileExpr(emc.Target);
                    if (emc.Args != null)
                    {
                        foreach (var a in emc.Args) CompileExpr(a);
                        Emit(Op.PushString, StrConst(emc.Name));
                        Emit(Op.CallExprMember, emc.Args.Count);
                    }
                    else
                    {
                        Emit(Op.PushString, StrConst(emc.Name));
                        Emit(Op.MemberIndex);
                    }
                }
                break;
            case SpreadExpr sp:
                CompileExpr(sp.Operand);
                break;
            case RefArgExpr ra:
                if (ra.Operand is IdentExpr or IndexExpr or CallOtherExpr or ExprMemberCallExpr) EmitRefValue(ra.Operand, forRefArg: true);
                else { CompileExpr(ra.Operand); Emit(Op.MakeDeadRef); }
                break;
            case LambdaExpr lam:
                CompileLambda(lam);
                break;
            case ClassInitExpr ci:
                {
                    int classIndex = _parsed.Classes.FindIndex(c => c.Name == ci.ClassName);
                    if (classIndex < 0) throw new LpcCompileException("Unknown class " + ci.ClassName, ci.Line);
                    var fieldNames = _classes[classIndex];
                    int fieldCount = fieldNames.Length;
                    foreach (var kv in ci.NamedFields)
                        if (!fieldNames.Contains(kv.Key))
                            throw new LpcCompileException("class " + ci.ClassName + " has no member " + kv.Key, ci.Line);
                    if (ci.NamedFields.Count > 0)
                    {
                        // new(class X, f: v): push values in field order, zero the rest.
                        foreach (var fn in fieldNames)
                        {
                            int idx = ci.NamedFields.FindIndex(kv => kv.Key == fn);
                            if (idx >= 0) CompileExpr(ci.NamedFields[idx].Value);
                            else Emit(Op.PushUndefined);
                        }
                        Emit(Op.MakeClass, classIndex, fieldCount);
                        break;
                    }
                    for (int k = 0; k < fieldCount; k++) Emit(Op.PushUndefined);
                    Emit(Op.MakeClass, classIndex, fieldCount);
                    break;
                }
            case BlockExpr be:
                {
                    var saved = PushScope();
                    for (int bi = 0; bi < be.Body.Count; bi++)
                    {
                        if (be.IsComma && bi == be.Body.Count - 1 && be.Body[bi] is ExprStmt last)
                            CompileExpr(last.Expr);
                        else CompileStmt(be.Body[bi]);
                    }
                    if (be.IsComma && be.Body.Count == 0) Emit(Op.PushUndefined);
                    PopScope(saved);
                }
                break;
            default:
                throw new LpcCompileException("expression not supported: " + e.GetType().Name, e.Line);
        }
    }

    void CompileArrayLiteral(ArrayExpr arr)
    {
        if (!arr.Items.Any(i => i is SpreadExpr))
        {
            foreach (var item in arr.Items) CompileExpr(item);
            Emit(Op.PushArray, arr.Items.Count);
            return;
        }
        // Segments: runs of normal items become arrays; spreads push arrays; concatenate.
        bool first = true;
        var run = new List<Expr>();
        void Flush()
        {
            if (run.Count == 0) return;
            foreach (var item in run) CompileExpr(item);
            Emit(Op.PushArray, run.Count);
            if (!first) Emit(Op.ArrayConcat);
            first = false;
            run.Clear();
        }
        foreach (var item in arr.Items)
        {
            if (item is SpreadExpr sp) { Flush(); CompileExpr(sp.Operand); if (!first) Emit(Op.ArrayConcat); first = false; }
            else run.Add(item);
        }
        Flush();
        if (first) Emit(Op.PushArray, 0);
    }

    void CompileFunctionRef(FunctionRefExpr fr)
    {
        int savedCatch = _catchDepth; _catchDepth = 0;
        try { CompileFunctionRefInner(fr); } finally { _catchDepth = savedCatch; }
    }

    void CompileFunctionRefInner(FunctionRefExpr fr)
    {
        if (fr.Name != null && _globalsIndex.ContainsKey(fr.Name) && fr.BoundArgs.Count == 0)
        {
            // (: global :) -- functional returning the global's value.
            var anonG = new CompiledFunction { Name = "__exprnb" + _anonCount++, ArgCount = 0 };
            int anonGIndex = _functions.Count;
            _functions.Add(anonG);
            var savedG = _scope;
            var sG = new Scope { Fn = anonG, Code = anonG.Code, Locals = new Dictionary<string, int>(), NextSlot = 0, MaxSlot = 0 };
            _scope = sG;
            Emit(Op.PushGlobal, _globalsIndex[fr.Name]);
            Emit(Op.Return);
            anonG.LocalCount = sG.MaxSlot;
            _scope = savedG;
            Emit(Op.PushExprFunction, anonGIndex);
            return;
        }
        if (fr.Name != null)
        {
            Emit(Op.PushFunction, StrConst(fr.Name));
            if (fr.BoundArgs.Count > 0)
            {
                foreach (var a in fr.BoundArgs) CompileExpr(a);
                Emit(Op.PushBoundFunction, fr.BoundArgs.Count);
            }
            return;
        }
        // (: expr :) -- compile as an anonymous function, $1..$n become locals.
        var exprText = fr.ExprForm;
        int maxDollar = MaxDollar(exprText);
        // FluffOS $(expr) captures: evaluated when the closure is built and passed
        // as bound arguments, so they occupy the first argument slots.
        var captures = CollectCaptures(exprText);
        int capCount = captures.Count;
        var anon = new CompiledFunction { Name = "__expr" + _anonCount++, ArgCount = capCount + maxDollar };
        int anonIndex = _functions.Count;
        _functions.Add(anon);
        var saved = _scope;
        var savedCaps = _captureSlots;
        // Layout: capture slots 0..capCount-1, then $1..$n.
        var s2 = new Scope { Fn = anon, Code = anon.Code, Locals = new Dictionary<string, int>(), NextSlot = 0, MaxSlot = 0 };
        _scope = s2;
        var capMap = new Dictionary<DollarCaptureExpr, int>();
        for (int i = 0; i < capCount; i++)
        {
            int slot = s2.NextSlot++;
            capMap[captures[i]] = slot;
        }
        _captureSlots = capMap;
        for (int i = 1; i <= maxDollar; i++) AllocLocal("$" + i);
        CompileExpr(exprText);
        Emit(Op.Return);
        if (anon.Code.Any(ins => ins.Op is Op.PushGlobal or Op.AssignGlobal or Op.AssignGlobalName or Op.StoreGlobalName or Op.Call or Op.CallOther))
            anon.Name = "__exprnb" + anon.Name.Substring(6);
        anon.LocalCount = s2.MaxSlot;
        _scope = saved;
        _captureSlots = savedCaps;
        Emit(Op.PushExprFunction, anonIndex);
        if (capCount > 0)
        {
            // Evaluate each $(...) in the ENCLOSING scope, then bind them.
            foreach (var cap in captures) CompileExpr(cap.Inner);
            Emit(Op.PushBoundFunction, capCount);
        }
    }

    /// <summary>Collect $(...) nodes in evaluation order (pre-order), depth-first.</summary>
    static List<DollarCaptureExpr> CollectCaptures(Expr root)
    {
        var list = new List<DollarCaptureExpr>();
        Walk(root);
        return list;

        void Walk(object node)
        {
            if (node == null) return;
            if (node is DollarCaptureExpr dc)
            {
                list.Add(dc);
                Walk(dc.Inner);
                return;
            }
            if (node is Expr or Stmt or SwitchCase)
            {
                foreach (var f in node.GetType().GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                {
                    var v = f.GetValue(node);
                    if (v == null) continue;
                    if (v is System.Collections.IEnumerable en && !(v is string))
                    {
                        foreach (var item in en)
                        {
                            if (item is ValueTuple<Expr, Expr> kv) { Walk(kv.Item1); Walk(kv.Item2); }
                            else if (item is System.Runtime.CompilerServices.ITuple tup)
                            {
                                for (int i = 0; i < tup.Length; i++) Walk(tup[i]);
                            }
                            else Walk(item);
                        }
                    }
                    else Walk(v);
                }
            }
        }
    }

    int MaxDollar(Expr e) => e switch
    {
        IdentExpr id when id.Name.StartsWith('$') && int.TryParse(id.Name.Substring(1), out var n) => n,
        BinaryExpr b => Math.Max(MaxDollar(b.Left), MaxDollar(b.Right)),
        UnaryExpr u => MaxDollar(u.Operand),
        CallExpr c => c.Args.Count == 0 ? 0 : c.Args.Max(MaxDollar),
        CallOtherExpr co => Math.Max(co.Target == null ? 0 : MaxDollar(co.Target), co.Args == null ? 0 : co.Args.DefaultIfEmpty().Max(a => a == null ? 0 : MaxDollar(a))),
        IndexExpr ix => Math.Max(MaxDollar(ix.Target), Math.Max(ix.Index == null ? 0 : MaxDollar(ix.Index), ix.RangeEnd == null ? 0 : MaxDollar(ix.RangeEnd))),
        TernaryExpr t => Math.Max(MaxDollar(t.Cond), Math.Max(MaxDollar(t.Then), MaxDollar(t.Else))),
        LogicalExpr l => Math.Max(MaxDollar(l.Left), MaxDollar(l.Right)),
        AssignExpr a => Math.Max(MaxDollar(a.Target), MaxDollar(a.Value)),
        IncDecExpr id => MaxDollar(id.Target),
        CastExpr ce => MaxDollar(ce.Operand),
        SpreadExpr sp => MaxDollar(sp.Operand),
        ArrayExpr a => a.Items.Max(MaxDollar),
        MappingExpr m => m.Entries.Count == 0 ? 0 : m.Entries.Max(kv => Math.Max(MaxDollar(kv.Key), MaxDollar(kv.Value))),
        BlockExpr be => be.Body.OfType<ExprStmt>().Select(st => MaxDollar(st.Expr)).DefaultIfEmpty(0).Max(),
        _ => 0,
    };

    void CompileLambda(LambdaExpr lam)
    {
        var anon = new CompiledFunction { Name = "__lambda" + _anonCount++, ArgCount = lam.Params.Count };
        int anonIndex = _functions.Count;
        _functions.Add(anon);
        var saved = _scope;
        var s2 = new Scope { Fn = anon, Code = anon.Code, Locals = new Dictionary<string, int>(), NextSlot = 0, MaxSlot = 0 };
        _scope = s2;
        foreach (var p in lam.Params) AllocLocal(p.Name);
        CompileExpr(lam.Body);
        Emit(Op.Return);
        anon.LocalCount = s2.MaxSlot;
        _scope = saved;
        Emit(Op.PushExprFunction, anonIndex);
    }

    void CompileIdent(string name)
    {
        CheckClosedScope(name);
        if (TryLocal(name, out int slot))
        {
            Emit(Op.PushLocal, slot);
            if (_scope.RefSlots.Contains(slot)) Emit(Op.Deref);   // ref param: read through
            return;
        }
        if (_globalsIndex.TryGetValue(name, out int g)) { Emit(Op.PushGlobal, g); return; }
        if (_efuns.IsEfun(name)) { Emit(Op.PushFunction, StrConst(name)); return; }
        if (_functionIndex.ContainsKey(name) || _simul.Has(name)) { Emit(Op.PushFunction, StrConst(name)); return; }
        // Possibly inherited global: deferred by name (-1 - string index), resolved after merge.
        Emit(Op.PushGlobal, -1 - StrConst(name));
    }

    /// <summary>
    /// Push an index-assign target without the string clone a plain variable
    /// read performs: the in-place mutation must land on the variable's own
    /// string object. (Plain reads clone, so `tmp = s; tmp[0] = 'x'` does
    /// not alias s, matching FluffOS copy-on-write strings.)
    /// </summary>
    void CompileTargetRaw(Expr target)
    {
        if (target is IdentExpr id)
        {
            CheckClosedScope(id.Name);
            if (TryLocal(id.Name, out int slot))
            {
                Emit(Op.PushLocal, slot, 1);
                if (_scope.RefSlots.Contains(slot)) Emit(Op.Deref, 1);
                return;
            }
            if (_globalsIndex.TryGetValue(id.Name, out int g)) { Emit(Op.PushGlobal, g, 1); return; }
            Emit(Op.PushGlobal, -1 - StrConst(id.Name), 1);
            return;
        }
        CompileExpr(target);
    }

    /// <summary>Push arguments for a call whose callee forwards some by reference.</summary>
    int EmitCallArgsRef(List<Expr> args, bool[] refParams)
    {
        for (int i = 0; i < args.Count; i++)
        {
            bool byRef = refParams != null && i < refParams.Length && refParams[i];
            if (args[i] is SpreadExpr sp) { CompileExpr(sp.Operand); Emit(Op.ExpandVarargs); }
            else if (byRef && args[i] is IdentExpr or IndexExpr or CallOtherExpr or ExprMemberCallExpr) EmitRefValue(args[i], forRefArg: true);
            else if (byRef && args[i] is not RefArgExpr) { CompileExpr(args[i]); Emit(Op.MakeDeadRef); }
            else CompileExpr(args[i]);
        }
        return args.Count;
    }

    /// <summary>Push an LpcRef to an lvalue expression (local, global, or indexed element).</summary>
    void EmitRefValue(Expr target, bool forRefArg = false)
    {
        switch (target)
        {
            case IdentExpr id:
                if (TryLocal(id.Name, out int slot))
                {
                    if (_scope.RefSlots.Contains(slot)) { Emit(Op.PushLocal, slot); return; }   // already a ref
                    Emit(Op.MakeRefLocal, slot);
                    return;
                }
                if (_globalsIndex.TryGetValue(id.Name, out int g)) { Emit(Op.MakeRefGlobal, g); return; }
                Emit(Op.MakeRefGlobal, -1 - StrConst(id.Name));
                return;
            case IndexExpr idx when idx.RangeEnd != null && forRefArg:
                throw new LpcCompileException("cannot take a reference to a range", idx.Line);
            case IndexExpr idx when idx.RangeEnd != null:
                // Logical-assign target: evaluate the range as a value; the
                // store path re-evaluates the target (range ||= is a no-op
                // store in FluffOS when the slice is truthy).
                CompileExpr(idx);
                Emit(Op.MakeCellRef);
                return;
            case IndexExpr idx:
                // Capture the owner cell, not the container value: if the
                // owner is reassigned, the ref follows it (and bounds are
                // re-checked against the current container).
                if (idx.Target is IdentExpr or IndexExpr or ExprMemberCallExpr or CallOtherExpr)
                {
                    EmitRefValue(idx.Target);
                    CompileExpr(idx.Index);
                    Emit(Op.MakeRefIndexOwner, idx.IndexReverse ? 1 : 0);
                }
                else
                {
                    CompileExpr(idx.Target);
                    CompileExpr(idx.Index);
                    Emit(Op.MakeRefIndex, idx.IndexReverse ? 1 : 0);
                }
                return;
            case ExprMemberCallExpr em when em.Args == null:
                if (em.Target is IdentExpr or IndexExpr or ExprMemberCallExpr or CallOtherExpr)
                {
                    EmitRefValue(em.Target);
                    Emit(Op.PushString, StrConst(em.Name));
                    Emit(Op.MakeRefIndexOwner);
                }
                else
                {
                    CompileExpr(em.Target);
                    Emit(Op.PushString, StrConst(em.Name));
                    Emit(Op.MakeRefIndex);
                }
                return;
            case CallOtherExpr co when co.Args == null:
                if (co.Target is IdentExpr or IndexExpr or ExprMemberCallExpr or CallOtherExpr)
                {
                    EmitRefValue(co.Target);
                    Emit(Op.PushString, StrConst(co.Name));
                    Emit(Op.MakeRefIndexOwner);
                }
                else
                {
                    CompileExpr(co.Target);
                    Emit(Op.PushString, StrConst(co.Name));
                    Emit(Op.MakeRefIndex);
                }
                return;
            default:
                // Temporary container (e.g. mk()->x): hold it in a cell so
                // the owner ref can re-resolve it.
                CompileExpr(target);
                Emit(Op.MakeCellRef);
                return;
        }
    }

    /// <summary>Push call arguments (spread args expand with Op.ExpandVarargs); returns static count.</summary>
    int EmitCallArgs(List<Expr> args)
    {
        foreach (var a in args)
        {
            if (a is SpreadExpr sp) { CompileExpr(sp.Operand); Emit(Op.ExpandVarargs); }
            else CompileExpr(a);
        }
        return args.Count;
    }

    void CompileCall(CallExpr call)
    {
        if (call.InheritTarget == "efun")
        {
            if (ValidOverride != null && !ValidOverride(call.Name, call.File))
                throw new LpcCompileException("efun::" + call.Name + " override denied by master valid_override", call.Line);
            EmitCallArgs(call.Args);
            Emit(Op.CallEfun, StrConst(call.Name), call.Args.Count);
            return;
        }
        if (call.InheritTarget != null)
        {
            // base::f() / ::f() -- call the inherited implementation, resolved after merge.
            // C holds the inherit index (-1 = direct parent).
            int inheritIndex = call.InheritTarget == "::" ? -1 : _parsed.Inherits.FindIndex(x => (Driver.Util.CanonicalPath(x.Path) ?? x.Path) == call.InheritTarget || x.Path == call.InheritTarget);
            int icount = call.Args != null ? EmitCallArgs(call.Args) : 0;
            Emit5(Op.Call, -3, StrConst(call.Name), inheritIndex, icount);
            return;
        }

        if (call.Name == "__call_expr__")
        {
            CompileExpr(call.Args[0]);
            EmitCallArgs(call.Args.Skip(1).ToList());
            Emit(Op.CallExpr, call.Args.Count - 1);
            return;
        }
        if (call.Name == "new")
        {
            EmitCallArgs(call.Args);
            Emit(Op.New, call.Args.Count);
            return;
        }
        if (_globalsIndex.TryGetValue(call.Name, out int fnGlobal) && !_functionIndex.ContainsKey(call.Name))
        {
            Emit(Op.PushGlobal, fnGlobal);
            EmitCallArgs(call.Args);
            Emit(Op.CallExpr, call.Args.Count);
            return;
        }
        if (_functionIndex.TryGetValue(call.Name, out int localFi))
        {
            int n = EmitCallArgsRef(call.Args, _functions[localFi].RefParams);
            int pushed = n;
            if (!_functions[localFi].IsVarargs)
                for (int i = call.Args.Count; i < _functions[localFi].ArgCount; i++) { Emit(Op.PushUndefined); pushed++; }
            Emit5(Op.Call, localFi, 0, 0, pushed);
            return;
        }
        if (_efuns.IsEfun(call.Name))
        {
            EmitCallArgs(call.Args);
            Emit(Op.CallEfun, StrConst(call.Name), call.Args.Count);
            return;
        }
        if (_simul.Has(call.Name))
        {
            EmitCallArgs(call.Args);
            Emit(Op.CallEfun, StrConst(call.Name), call.Args.Count);
            return;
        }
        // Local function variable f(args): after named functions/efuns,
        // LPC keeps variable and function namespaces separate (dhzg:
        // local int time; time() still calls the efun).
        if (TryLocal(call.Name, out int fnSlot))
        {
            Emit(Op.PushLocal, fnSlot);
            EmitCallArgs(call.Args);
            Emit(Op.CallExpr, call.Args.Count);
            return;
        }
        // Possibly inherited: emit a deferred call resolved after inherit merging.
        int dcount = EmitCallArgs(call.Args);
        Emit5(Op.Call, -2, StrConst(call.Name), 0, dcount);
    }

    /// <summary>Push call arguments, padding missing ones with 0 for non-varargs functions.</summary>
    void CompileCallArgs(List<Expr> args, CompiledFunction fn)
    {
        foreach (var a in args) CompileExpr(a);
        if (!fn.IsVarargs)
            for (int i = args.Count; i < fn.ArgCount; i++) Emit(Op.PushUndefined);
    }

    void CompileCallOther(CallOtherExpr co)
    {
        if (!co.TargetOnStack) CompileExpr(co.Target);
        if (co.Args != null)
        {
            foreach (var a in co.Args) CompileExpr(a);
            Emit(Op.CallOther, StrConst(co.Name), co.Args.Count);
        }
        else
        {
            Emit(Op.PushString, StrConst(co.Name));
            Emit(Op.MemberIndex);
        }
    }

    void CompileIndex(IndexExpr idx)
    {
        CompileExpr(idx.Target);
        if (idx.RangeEnd != null)
        {
            if (idx.Index == null) Emit(Op.PushZero);
            else CompileExpr(idx.Index);
            if (idx.RangeEnd is IdentExpr re && re.Name == "__range_end__") Emit(Op.Push, ValConst(new LpcInt(int.MaxValue)));
            else CompileExpr(idx.RangeEnd);
            Emit(Op.IndexRange, (idx.StartReverse ? 1 : 0) | (idx.EndReverse ? 2 : 0));
        }
        else
        {
            CompileExpr(idx.Index);
            Emit(idx.IndexReverse ? Op.IndexReverse : Op.Index);
        }
    }

    void CompileSscanf(SscanfExpr ss)
    {
        CompileExpr(ss.Source);
        CompileExpr(ss.Pattern);
        bool allIdent = ss.Targets.All(t => t is IdentExpr id && (TryLocal(id.Name, out _) || _globalsIndex.ContainsKey(id.Name)));
        if (!allIdent)
        {
            foreach (var t in ss.Targets) EmitRefValue(t);
            Emit(Op.Sscanf, -ss.Targets.Count - 1);
            return;
        }
        var slots = new List<int>();
        foreach (var t in ss.Targets)
        {
            var id = (IdentExpr)t;
            int slot = TryLocal(id.Name, out int s) ? s + 1 : -(_globalsIndex[id.Name] + 1);
            slots.Add(slot);
        }
        Emit(Op.Sscanf, slots.Count);
        foreach (var slot in slots) Emit(Op.Nop, slot);
    }

    void CompileAssign(AssignExpr asg)
    {
        if (asg.Target is CastExpr castTarget)
            asg = new AssignExpr { Target = castTarget.Operand, Op = asg.Op, Value = asg.Value, Line = asg.Line };
        if (asg.Op == "=")
        {
            CompileStore(asg.Target, asg.Value);
            return;
        }
        if (asg.Op == "&&=" && asg.Target is IndexExpr ridx && ridx.RangeEnd != null)
        {
            CompileTargetRaw(ridx.Target);
            if (ridx.Index == null) Emit(Op.PushZero); else CompileExpr(ridx.Index);
            CompileExpr(ridx.RangeEnd);
            CompileExpr(asg.Value);
            CompileTargetRaw(ridx.Target);
            Emit(Op.IndexRangeLvalueChecked, (ridx.StartReverse ? 1 : 0) | (ridx.EndReverse ? 2 : 0));
            return;
        }
        if ((asg.Op == "??=" || asg.Op == "||=" || asg.Op == "&&=") &&
            (asg.Target is IndexExpr || asg.Target is ExprMemberCallExpr || (asg.Target is CallOtherExpr lco && lco.Args == null)))
        {
            EmitRefValue(asg.Target);
            Emit(Op.Dup);
            Emit(Op.Deref);
            int j = EmitJump(asg.Op == "&&=" ? Op.AndJump : asg.Op == "??=" ? Op.NullishJump : Op.OrJump);
            CompileExpr(asg.Value);
            Emit(Op.DerefStore);
            int done = EmitJump(Op.Jump);
            PatchJump(j);
            Emit(Op.Swap);
            Emit(Op.Pop);
            PatchJump(done);
            return;
        }
        if (asg.Op == "??=" || asg.Op == "||=" || asg.Op == "&&=")
        {
            // a ??= b / ||= b / &&= b: short-circuit compound assignment.
            // Result (the final value of a) is left on the stack.
            CompileExpr(asg.Target);
            int j = EmitJump(asg.Op == "&&=" ? Op.AndJump : asg.Op == "??=" ? Op.NullishJump : Op.OrJump);
            CompileStore(asg.Target, asg.Value, leave: false);
            CompileExpr(asg.Target);          // reload so the result is on the stack
            PatchJump(j);
            return;
        }
        string binOp = asg.Op.Substring(0, asg.Op.Length - 1);
        if (asg.Target is IdentExpr cid && binOp is "%" or "*" or "/" or "-" or "+")
        {
            string ttype = null;
            if (TryLocal(cid.Name, out int cslot)) _scope.LocalTypes.TryGetValue(cslot, out ttype);
            else _globalTypes.TryGetValue(cid.Name, out ttype);
            if (ttype != null && BaseTypeOf(ttype) == "class")
            {
                bool rhsBasic = asg.Value switch
                {
                    LiteralExpr lit => lit.Value is Core.LpcInt or Core.LpcFloat or Core.LpcString,
                    IdentExpr rid => DeclaredBaseType(rid.Name) is "int" or "float" or "string",
                    _ => false,
                };
                if (rhsBasic)
                    throw new LpcCompileException("Incompatible types for " + asg.Op + ": class and basic type", asg.Line);
            }
        }
        if (asg.Target is IdentExpr id)
        {
            CompileIdent(id.Name);
            CompileExpr(asg.Value);
            if (binOp is "+" or "-" or "*" or "/" && RhsStaticallyTyped(asg.Value)) CoerceForTarget(id.Name);
            _line = asg.Line;
            Emit(OpForBinary(binOp));
            StoreIdent(id.Name, leave: true);
            return;
        }
        if (asg.Target is IndexExpr idx)
        {
            CompileTargetRaw(idx.Target);
            if (idx.RangeEnd != null)
            {
                if (idx.Index == null) Emit(Op.PushZero); else CompileExpr(idx.Index);
                CompileExpr(idx.RangeEnd);
                Emit(Op.Dup3);
                Emit(Op.IndexRange, (idx.StartReverse ? 1 : 0) | (idx.EndReverse ? 2 : 0));
                CompileExpr(asg.Value);
                _line = asg.Line;
                Emit(OpForBinary(binOp));
                Emit(Op.IndexRangeLvalue, (idx.StartReverse ? 1 : 0) | (idx.EndReverse ? 2 : 0));
            }
            else
            {
                CompileExpr(idx.Index);
                Emit(Op.Dup2);
                Emit(idx.IndexReverse ? Op.IndexReverse : Op.Index);
                CompileExpr(asg.Value);
                if (binOp is "+" or "-" or "*" or "/" && idx.Target is IdentExpr tid && RhsStaticallyTyped(asg.Value)) CoerceForTarget(tid.Name);
                _line = asg.Line;
                Emit(binOp == "+" ? Op.CompoundAdd : OpForBinary(binOp));
                Emit(Op.IndexLvalue, idx.IndexReverse ? 1 : 0);
            }
            return;
        }
        if (asg.Target is CallOtherExpr co && co.Args == null)
        {
            CompileTargetRaw(co.Target);
            Emit(Op.PushString, StrConst(co.Name));
            Emit(Op.Dup2);
            Emit(Op.Index);
            CompileExpr(asg.Value);
            _line = asg.Line;
            Emit(binOp == "+" ? Op.CompoundAdd : OpForBinary(binOp));
            Emit(Op.IndexLvalue);
            return;
        }
        throw new LpcCompileException("Bad lvalue for " + asg.Op, asg.Line);
    }

    // A mixed variable RHS is dynamically typed: op= promotes instead of
    // truncating. Literals, call_other, index reads etc. are static.
    bool RhsStaticallyTyped(Expr e)
    {
        if (e is IdentExpr id)
        {
            string type = null;
            if (TryLocal(id.Name, out int slot)) _scope.LocalTypes.TryGetValue(slot, out type);
            else _globalTypes.TryGetValue(id.Name, out type);
            return type is "int" or "float";
        }
        return true;
    }

    void CompileStore(Expr target, Expr value, bool leave = true)
    {
        if (target is CastExpr castTarget) target = castTarget.Operand;
        switch (target)
        {
            case IdentExpr id:
                CompileExpr(value);
                CoerceForTarget(id.Name);
                StoreIdent(id.Name, leave: leave);
                break;
            case IndexExpr idx:
                CompileTargetRaw(idx.Target);
                if (idx.RangeEnd != null)
                {
                    if (idx.Index == null) Emit(Op.PushZero); else CompileExpr(idx.Index);
                    CompileExpr(idx.RangeEnd);
                    CompileExpr(value);
                    Emit(Op.IndexRangeLvalue, (idx.StartReverse ? 1 : 0) | (idx.EndReverse ? 2 : 0));
                }
                else
                {
                    CompileExpr(idx.Index);
                    CompileExpr(value);
                    Emit(Op.IndexLvalue, idx.IndexReverse ? 1 : 0);
                }
                break;
            case ExprMemberCallExpr em when em.Args == null:
                CompileTargetRaw(em.Target);
                Emit(Op.PushString, StrConst(em.Name));
                CompileExpr(value);
                Emit(Op.IndexLvalue);
                break;
            case CallOtherExpr co when co.Args == null:
                CompileTargetRaw(co.Target);
                Emit(Op.PushString, StrConst(co.Name));
                CompileExpr(value);
                Emit(Op.IndexLvalue);
                break;
            default:
                throw new LpcCompileException("Bad lvalue", target.Line);
        }
    }

    void StoreIdent(string name, bool leave)
    {
        CheckClosedScope(name);
        if (TryLocal(name, out int slot))
        {
            if (_scope.RefSlots.Contains(slot))
            {
                // ref param: write through the reference. DerefStore keeps the
                // value on the stack (matching StoreLocal) so `leave` holds.
                Emit(Op.PushLocal, slot);
                Emit(Op.Swap);
                Emit(Op.DerefStore);
                if (!leave) Emit(Op.Pop);
                return;
            }
            Emit(leave ? Op.StoreLocal : Op.AssignLocal, slot);
            return;
        }
        else if (_globalsIndex.TryGetValue(name, out int g)) Emit(leave ? Op.StoreGlobal : Op.AssignGlobal, g);
        else
        {
            // Possibly inherited global: deferred by name, resolved after merge.
            Emit(leave ? Op.StoreGlobalName : Op.AssignGlobalName, StrConst(name));
        }
    }

    void CompileIncDec(IncDecExpr inc)
    {
        if (inc.Target is IdentExpr id)
        {
            CompileIdent(id.Name);
            if (inc.IsPrefix)
            {
                Emit(inc.IsIncrement ? Op.Inc : Op.Dec);
                StoreIdent(id.Name, leave: true);
            }
            else
            {
                Emit(Op.Dup);
                Emit(inc.IsIncrement ? Op.Inc : Op.Dec);
                StoreIdent(id.Name, leave: false);
            }
            return;
        }
        if (inc.Target is IndexExpr idx)
        {
            CompileTargetRaw(idx.Target);
            CompileExpr(idx.Index);
            Emit(Op.IndexIncDec, inc.IsIncrement ? 1 : -1, (inc.IsPrefix ? 1 : 0) | (idx.IndexReverse ? 2 : 0));
            return;
        }
        if (inc.Target is CallOtherExpr co && co.Args == null)
        {
            // target name ++/--: [target, name] then a combined op.
            CompileTargetRaw(co.Target);
            Emit(Op.PushString, StrConst(co.Name));
            Emit(Op.MemberIncDec, inc.IsIncrement ? 1 : -1, inc.IsPrefix ? 1 : 0);
            return;
        }
        throw new LpcCompileException("Bad ++/-- target", inc.Line);
    }

    /// <summary>
    /// Compile a global-variable initializer expression into a standalone mini
    /// program. Its global table matches the main program's (same names, same
    /// order) so variable references resolve to the same slots, while its
    /// constant and string pools stay independent of the merged inherit tables.
    /// </summary>
    public (FunctionDef Fn, Program Owner) CompileInitializer(Expr init)
    {
        var mini = new Compiler(_parsed, _efuns, _simul);
        mini._globalsIndex.Clear();
        for (int i = 0; i < _parsed.Globals.Count; i++)
        {
            mini._globalsIndex[_parsed.Globals[i].Name] = i;
            mini._globals.Add(_parsed.Globals[i].Name);
            mini._globalTypes[_parsed.Globals[i].Name] = _parsed.Globals[i].Type;
        }
        foreach (var kv in _functionIndex) mini._functionIndex[kv.Key] = kv.Value;
        // Class definitions too: a global initializer may be
        // new(class X) (common in legacy libs), and MakeClass needs
        // the field table + class names on the mini program.
        mini._classes.AddRange(_classes);
        mini.Program.ClassNames = Program.ClassNames;
        var anon = new CompiledFunction { Name = "__init_global" + _anonCount++, ArgCount = 0 };
        mini._functions.Add(anon);
        mini._scope = new Scope { Fn = anon, Code = anon.Code, Locals = new Dictionary<string, int>(), NextSlot = 0, MaxSlot = 0 };
        mini.CompileExpr(init);
        mini.Emit(Op.Return);
        anon.LocalCount = mini._scope.MaxSlot;
        mini.Program.Functions = mini._functions.Select(mini.ToDef).ToArray();
        mini.Program.Strings = mini._strings.ToArray();
        mini.Program.Constants = mini._constants.ToArray();
        mini.Program.Variables = mini._globals.Select(n => new VariableDef { Name = n, Type = 0 }).ToArray();
        return (ToDef(anon), mini.Program);
    }

    static Op OpForBinary(string op) => op switch
    {
        "+" => Op.Add, "-" => Op.Sub, "*" => Op.Mul, "/" => Op.Div, "%" => Op.Mod,
        "&" => Op.And, "|" => Op.Or, "^" => Op.Xor, "<<" => Op.LShift, ">>" => Op.RShift,
        "==" => Op.Eq, "!=" => Op.Ne, "<" => Op.Lt, ">" => Op.Gt, "<=" => Op.Le, ">=" => Op.Ge,
        _ => throw new LpcCompileException("bad operator " + op),
    };
}

/// <summary>Registry of all efuns available to LPC code.</summary>
public sealed class EfunTable
{
    readonly Dictionary<string, Efun> _table = new(StringComparer.Ordinal);
    public void Add(string name, Efun efun) => _table[name] = efun;
    public bool IsEfun(string name) => _table.ContainsKey(name);
    public Efun Get(string name) => _table.TryGetValue(name, out var e) ? e : null;
    public IEnumerable<string> Names => _table.Keys;
    public int Count => _table.Count;
}

/// <summary>A native efun: receives the interpreter and evaluated arguments.</summary>
public delegate LpcValue Efun(Interpreter interp, LpcValue[] args);
