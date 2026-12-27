using NeolithSharp.Core;

namespace NeolithSharp.Lpc;

/// <summary>
/// A compiled LPC program: bytecode plus the tables the VM needs at runtime.
/// One program is shared by every object cloned from the same file.
/// </summary>
public sealed class Program
{
    public string FileName = "";
    public string[] Strings = Array.Empty<string>();
    public LpcValue[] Constants = Array.Empty<LpcValue>();
    public FunctionDef[] Functions = Array.Empty<FunctionDef>();
    public VariableDef[] Variables = Array.Empty<VariableDef>();
    public string[] Inherits = Array.Empty<string>();
    public byte[] Code = Array.Empty<byte>();
    public string[] ClassNames = Array.Empty<string>();
    public string[] ClassFieldNames = Array.Empty<string>();
    public (string Name, (string Field, string Type)[] Fields)[] ClassInfo = Array.Empty<(string, (string, string)[])>();
    public List<string> Includes = new();
    public string SourcePath = "";
    public List<(int Index, FunctionDef Init, Program Owner)> Initializers = new();
    public Dictionary<string, int> GlobalNameMap = new();   // global name -> slot
    public bool IsMaster;
    public int RefCount;

    public int VariableCount => Variables.Length;

    public int FunctionIndex(string name)
    {
        for (int i = 0; i < Functions.Length; i++)
            if (Functions[i].Name == name) return i;
        return -1;
    }

    public FunctionDef FindFunction(string name) => FunctionIndex(name) is var i and >= 0 ? Functions[i] : null;
}

public sealed class FunctionDef
{
    public string Name = "";
    public int Address;
    public int ArgCount;
    public int LocalCount;
    public bool IsPrivate;
    public bool IsProtected;
    public bool IsNomask;
    public bool IsStatic;
    public bool IsVarargs;
    public bool IsAsync;
    public bool HasRestParam;   // last param declared "type *name...": collects extra args
    public bool[] RefParams = Array.Empty<bool>();   // per-arg: forwarded by reference
    public string ProgramOwner = "";
    public string ReturnType = "mixed";
    public string[] ParamTypes = Array.Empty<string>();
    public List<Instruction> Code = new();
}

public sealed class VariableDef
{
    public string Name = "";
    public int Type;
    public bool NoSave;
    // Declared class type ("class Health HP") for save/restore coercion.
    public string ClassName;
}

/// <summary>
/// One loaded object instance: shared Program + per-object variables,
/// plus the identity the mudlib sees (/d/start etc).
/// </summary>
public sealed class LpcObjectInstance
{
    public Program Program;
    public LpcValue[] Variables = Array.Empty<LpcValue>();
    public string ObjectName = "";
    public bool Destructed;
    public bool Destructing;
    public bool IsClone;
    public bool IsVirtual;
    public bool IsInteractive;
    public int HeartBeat;
    public long Light;
    public LpcObject Value;
    public Dictionary<string, LpcValue> Properties = new();
    public int RefCount = 1;
    public string Uid = "";
    public string Euid = "";
    public string LivingName = "";
    public int TimeOfRefReset;
    public int ResetCount;
    public bool NoShadow;
    public bool IsShadow;
    public LpcObjectInstance Shadowed;
    public LpcObjectInstance Shadowing;
    public List<string> Paths = new();
    public LpcObjectInstance Environment;
    public List<LpcObjectInstance> Inventory = new();   // most recently moved-in first
    public bool Hidden;
    public bool NotifyDestruct;
    public bool CleanUpRequested;
    public bool CommandsEnabled;
    public Program PendingProgram;
    public List<(string Verb, LpcValue Fn, LpcObjectInstance Owner, int Flag)> Actions = new();
    public Driver.InteractiveSession Session;

    public LpcValue GetVar(int index) => index >= 0 && index < Variables.Length ? Variables[index] : LpcValue.Zero;
    public void SetVar(int index, LpcValue v) { if (index >= 0 && index < Variables.Length) Variables[index] = v; }
}
