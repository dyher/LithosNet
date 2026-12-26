namespace NeolithSharp.Lpc;

// LPC parse tree. Statements and expressions are plain node records; the
// compiler walks them to emit bytecode.

public abstract class Node
{
    public int Line;
    public string File;
}

public abstract class Expr : Node { }

public abstract class Stmt : Node { }

// ---- expressions ----

/// <summary>Integer / float / string / buffer literal already converted to a value.</summary>
public sealed class LiteralExpr : Expr
{
    public Core.LpcValue Value;
    public LiteralExpr(Core.LpcValue value) { Value = value; }
}

/// <summary>Array literal ({ a, b, c }).</summary>
public sealed class ArrayExpr : Expr
{
    public List<Expr> Items = new();
}

/// <summary>Mapping literal ([ k : v, ... ]).</summary>
public sealed class MappingExpr : Expr
{
    public List<KeyValuePair<Expr, Expr>> Entries = new();
}

/// <summary>Class literal (class_name)({ field... }) is a call; class init X x = ({ ... }).</summary>
public sealed class ClassInitExpr : Expr
{
    public string ClassName;
    public List<Expr> Fields = new();     // legacy positional field list
    public List<KeyValuePair<string, Expr>> NamedFields = new();  // new(class X, f: v)
}

/// <summary>{ ... } block expression whose value is the last expression statement.</summary>
public sealed class BlockExpr : Expr
{
    public List<Stmt> Body = new();
    public bool IsComma;
}

/// <summary>Name lookup; resolved by the compiler to a local, global or function reference.</summary>
public sealed class IdentExpr : Expr
{
    public string Name;
    public IdentExpr(string name) { Name = name; }
}

public sealed class BinaryExpr : Expr
{
    public string Op;      // "+", "-", "*", "/", "%", "==", "!=", "<", ">", "<=", ">=", "&", "|", "^", "<<", ">>"
    public Expr Left, Right;
}

public sealed class LogicalExpr : Expr
{
    public bool IsAnd;     // && or ||
    public bool IsNullish; // ??
    public Expr Left, Right;
}

public sealed class UnaryExpr : Expr
{
    public string Op;      // "-", "!", "~"
    public Expr Operand;
}

public sealed class AssignExpr : Expr
{
    public Expr Target;
    public Expr Value;
    public string Op;      // "=", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "<<=", ">>=", "&&=", "||="
}

public sealed class IncDecExpr : Expr
{
    public Expr Target;
    public bool IsIncrement;
    public bool IsPrefix;
}

/// <summary>a[i], a[i..j], s[&lt;i], mapping lookups.</summary>
public sealed class IndexExpr : Expr
{
    public Expr Target;
    public Expr Index;          // null when IndexRange
    public Expr RangeEnd;       // non-null: range form a[i..j]
    public bool IndexReverse;   // <i
    public bool StartReverse;   // <i.. (range)
    public bool EndReverse;     // ..<j
}

/// <summary>obj->func(args), obj->var.</summary>
public sealed class CallOtherExpr : Expr
{
    public Expr Target;
    public string Name;
    public List<Expr> Args;     // null: plain member access
    public bool TargetOnStack;
}

public sealed class OptionalChainExpr : Expr
{
    public Expr Target;
    public Expr Index;          // ?. [index]
    public string Name;         // ?.name
    public List<Expr> Args;
}

/// <summary>function call f(args) or inherited::f(args).</summary>
public sealed class CallExpr : Expr
{
    public string Name;
    public string InheritTarget;   // non-null for "base::f"
    public List<Expr> Args = new();
}

/// <summary>f->g() / f->g where f is an expression (usually function pointer).</summary>
public sealed class ExprMemberCallExpr : Expr
{
    public Expr Target;
    public string Name;
    public List<Expr> Args;     // null: member access
}

/// <summary>(: name :), (: name, args... :), (: expr :).</summary>
public sealed class FunctionRefExpr : Expr
{
    public string Name;          // null when ExprForm
    public List<Expr> BoundArgs = new();
    public Expr ExprForm;        // (: $1 + 1 :)
}

/// <summary>$(expr): FluffOS closure capture -- value evaluated when the closure is built.</summary>
public sealed class DollarCaptureExpr : Expr
{
    public Expr Inner;
}

/// <summary>Arrow function ((int x) => x + 1) and lambda.</summary>
public sealed class LambdaExpr : Expr
{
    public List<(string Type, string Name)> Params = new();
    public Expr Body;
    public bool IsAsync;
    public bool IsTime;
}

/// <summary>C-style cast: (int)x, (mixed)x, (object)x.</summary>
public sealed class CastExpr : Expr
{
    public string TypeName;
    public Expr Operand;
}

/// <summary>Ternary cond ? a : b.</summary>
public sealed class TernaryExpr : Expr
{
    public Expr Cond, Then, Else;
}

/// <summary>Array/mapping spread inside literals: ({ ...a }).</summary>
public sealed class SpreadExpr : Expr
{
    public Expr Operand;
}

public sealed class RefArgExpr : Expr
{
    public Expr Operand;
}

/// <summary>switch case label constant.</summary>
public sealed class RangeExpr : Expr
{
    public Expr From, To;   // From may be null (..5)
}

/// <summary>catches the error value of an expression: catch(expr).</summary>
public sealed class CatchExpr : Expr
{
    public Expr Operand;
    public bool IsAsync;
    public bool IsTime;
}

public sealed class SscanfExpr : Expr
{
    public Expr Source;
    public Expr Pattern;
    public List<Expr> Targets = new();
}

// ---- statements ----

public sealed class BlockStmt : Stmt
{
    public List<Stmt> Body = new();
}

/// <summary>local or global declaration inside an expression block: type name (= init)?</summary>
public sealed class DeclStmt : Stmt
{
    public string Type;
    public List<(string Name, Expr Init)> Decls = new();
}

public sealed class ExprStmt : Stmt
{
    public Expr Expr;
}

public sealed class IfStmt : Stmt
{
    public Expr Cond;
    public Stmt Then, Else;
}

public sealed class WhileStmt : Stmt
{
    public Expr Cond;
    public Stmt Body;
}

public sealed class DoWhileStmt : Stmt
{
    public Stmt Body;
    public Expr Cond;
}

/// <summary>for (init; cond; step) body. Any part may be null.</summary>
public sealed class ForStmt : Stmt
{
    public Stmt Init;
    public Expr Cond, Step;
    public Stmt Body;
}

/// <summary>foreach (x in container) body, with optional index and key variables.</summary>
public sealed class ForeachStmt : Stmt
{
    public string IndexVar;   // optional
    public string Var;
    public Expr Container;
    public Stmt Body;
    public bool IsRef;
}

public sealed class SwitchCase
{
    public List<Expr> Labels = new();   // empty for default
    public bool IsDefault;
    public List<Stmt> Body = new();
}

public sealed class SwitchStmt : Stmt
{
    public Expr Value;
    public List<SwitchCase> Cases = new();
}

public sealed class ReturnStmt : Stmt
{
    public Expr Value;
}

public sealed class BreakStmt : Stmt { }

public sealed class ContinueStmt : Stmt { }

public sealed class GotoStmt : Stmt
{
    public string Label;
}

public sealed class LabelStmt : Stmt
{
    public string Label;
}

public sealed class DoStmt : Stmt { }

/// <summary>time_expression { ... } / eval limit blocks are plain blocks at AST level.</summary>
public sealed class TimeExprStmt : Stmt
{
    public Expr Expr;
}
