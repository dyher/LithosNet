using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>Arithmetic, random and bit efuns.</summary>
public static class MathEfuns
{
    public static void Register(EfunTable t)
    {
        t.Add("random", (i, a) => new LpcInt(i.Loop.Random((int)Values.ToLong(a[0]))));
        t.Add("abs", (i, a) => a[0] switch { LpcInt n => new LpcInt(Math.Abs(n.Value)), LpcFloat f => new LpcFloat(Math.Abs(f.Value)), _ => LpcValue.Zero });
        t.Add("sqrt", (i, a) => { double v = Values.ToDouble(a[0]); if (v < 0) throw new LpcRuntimeException("sqrt: domain error"); return new LpcFloat(Math.Sqrt(v)); });
        t.Add("pow", (i, a) => new LpcFloat(Math.Pow(Values.ToDouble(a[0]), Values.ToDouble(a[1]))));
        t.Add("sin", (i, a) => new LpcFloat(Math.Sin(Values.ToDouble(a[0]))));
        t.Add("cos", (i, a) => new LpcFloat(Math.Cos(Values.ToDouble(a[0]))));
        t.Add("tan", (i, a) => new LpcFloat(Math.Tan(Values.ToDouble(a[0]))));
        t.Add("asin", (i, a) => { double v = Values.ToDouble(a[0]); if (v < -1 || v > 1) throw new LpcRuntimeException("asin: domain error"); return new LpcFloat(Math.Asin(v)); });
        t.Add("acos", (i, a) => { double v = Values.ToDouble(a[0]); if (v < -1 || v > 1) throw new LpcRuntimeException("acos: domain error"); return new LpcFloat(Math.Acos(v)); });
        t.Add("atan", (i, a) => new LpcFloat(a.Length > 1 ? Math.Atan2(Values.ToDouble(a[0]), Values.ToDouble(a[1])) : Math.Atan(Values.ToDouble(a[0]))));
        t.Add("log", (i, a) => { double v = Values.ToDouble(a[0]); if (v <= 0) throw new LpcRuntimeException("log: domain error"); return new LpcFloat(Math.Log(v)); });
        t.Add("log10", (i, a) => { double v = Values.ToDouble(a[0]); if (v <= 0) throw new LpcRuntimeException("log10: domain error"); return new LpcFloat(Math.Log10(v)); });
        t.Add("exp", (i, a) => new LpcFloat(Math.Exp(Values.ToDouble(a[0]))));
        t.Add("floor", (i, a) => new LpcFloat(Math.Floor(Values.ToDouble(a[0]))));
        t.Add("ceil", (i, a) => new LpcFloat(Math.Ceiling(Values.ToDouble(a[0]))));
        t.Add("round", (i, a) => new LpcFloat(Math.Round(Values.ToDouble(a[0]))));
        t.Add("distance", (i, a) => { var (u, v) = VecPair(a); return new LpcFloat(Math.Sqrt(u.Zip(v, (x, y) => (x - y) * (x - y)).Sum())); });
        t.Add("dotprod", (i, a) => { var (u, v) = VecPair(a); return new LpcFloat(u.Zip(v, (x, y) => x * y).Sum()); });
        t.Add("norm", (i, a) => new LpcFloat(Math.Sqrt(Vec(a[0]).Sum(x => x * x))));
        t.Add("angle", (i, a) =>
        {
            var (u, v) = VecPair(a);
            double dot = u.Zip(v, (x, y) => x * y).Sum();
            double nu = Math.Sqrt(u.Sum(x => x * x)), nv = Math.Sqrt(v.Sum(x => x * x));
            if (nu == 0 || nv == 0) throw new LpcRuntimeException("angle: zero vector");
            return new LpcFloat(Math.Acos(Math.Clamp(dot / (nu * nv), -1, 1)));
        });
        t.Add("matrix", (i, a) => Matrix(i, a));
        // FluffOS real_time() is seconds since epoch (like time(), but not
        // subject to any mudlib time offset); perf_counter_ns is the fine clock.
        t.Add("real_time", (i, a) => new LpcInt(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        t.Add("perf_counter_ns", (i, a) => new LpcInt(PerfCounterNs()));
        t.Add("secure_random", (i, a) => new LpcInt(System.Security.Cryptography.RandomNumberGenerator.GetInt32((int)Values.ToLong(a[0]))));
        t.Add("save_variable", (i, a) => new LpcString(LpcSerialize.Serialize(a[0])));
        t.Add("restore_variable", (i, a) => LpcSerialize.Deserialize((a[0] as LpcString)?.ToString() ?? "", i.Config.MaxArraySize, i.Config.MaxMappingSize));
        t.Add("sprintf_number", (i, a) => a[0]);
        t.Add("dump_prog", (i, a) => DumpProg(i, a));
        t.Add("intp", (i, a) => a[0] is LpcInt || a[0] is LpcUndefined || (a[0] is LpcObject io && io.Destructed) ? new LpcInt(1) : LpcValue.Zero);
    }

    static LpcValue DumpProg(Interpreter i, LpcValue[] a)
    {
        var obj = i.Objects.ObjectFromValue(a.Length > 0 ? a[0] : LpcValue.Zero) ?? i.CurrentObject;
        var sb = new System.Text.StringBuilder();
        if (obj != null)
        {
            sb.AppendLine("program: " + obj.Program.FileName);
            foreach (var fn in obj.Program.Functions)
            {
                sb.AppendLine("function: " + fn.Name);
                for (int pc = 0; pc < fn.Code.Count; pc++)
                {
                    var ins = fn.Code[pc];
                    sb.AppendLine(pc + ": " + ins.Op.ToString().ToLowerInvariant() + " " + ins.A + " " + ins.B);
                }
            }
        }
        string text = sb.ToString();
        if (a.Length > 2 && a[2] is LpcString path)
        {
            string full = System.IO.Path.Combine(i.Config.MudlibDirectory, path.ToString().TrimStart('/'));
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            System.IO.File.WriteAllText(full, text);
            return LpcValue.Zero;
        }
        return new LpcString(text);
    }

    static double[] Vec(LpcValue v)
    {
        if (v is not LpcArray arr) throw new LpcRuntimeException("vector argument must be an array");
        return arr.Items.Select(e => e is LpcInt or LpcFloat ? Values.ToDouble(e)
            : throw new LpcRuntimeException("vector element must be a number")).ToArray();
    }

    static (double[], double[]) VecPair(LpcValue[] a)
    {
        var u = Vec(a[0]); var v = Vec(a[1]);
        if (u.Length != v.Length) throw new LpcRuntimeException("vector size mismatch");
        return (u, v);
    }

    static LpcValue Matrix(Interpreter i, LpcValue[] a)
    {
        // matrix(({a,b}), ({c,d})) is not part of the core language; return the
        // array unchanged so calls remain well-typed.
        return a[0] is LpcArray arr ? arr : LpcArray.Empty;
    }

    // Monotonic fine clock (Stopwatch timestamp scaled to ns); arbitrary
    // epoch, only differences are meaningful.
    static long PerfCounterNs()
    {
        long ts = System.Diagnostics.Stopwatch.GetTimestamp();
        long freq = System.Diagnostics.Stopwatch.Frequency;
        return ts / freq * 1_000_000_000L + ts % freq * 1_000_000_000L / freq;
    }
}
