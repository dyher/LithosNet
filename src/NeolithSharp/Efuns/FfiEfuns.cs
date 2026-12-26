using System.Runtime.InteropServices;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>FFI package: native library load/prepare/call via NativeLibrary.</summary>
public static unsafe class FfiEfuns
{
    sealed class Lib { public IntPtr Handle; }
    sealed class Fn { public IntPtr Ptr; public int Ret; public int[] Args; public int LibId; }
    static readonly Dictionary<int, Lib> Libs = new();
    static readonly Dictionary<int, Fn> Fns = new();
    static int _nextLib = 1, _nextFn = 1, _nextCb = 1;
    static string LastError = "";
    static int ActiveCalls;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int CmpDelegate(IntPtr a, IntPtr b);
    static readonly Dictionary<int, CmpDelegate> Callbacks = new();
    static readonly Dictionary<int, int> CallbackDepth = new();
    static readonly Dictionary<LpcBuffer, GCHandle> Pins = new();

    static int SizeOf(int type) => type switch
    {
        1 or 2 => 1, 3 or 4 => 2, 5 or 6 or 9 => 4, 7 or 8 or 10 or 11 => 8, 0 => 0,
        _ => throw new LpcRuntimeException("ffi: unknown type " + type),
    };

    public static void Register(EfunTable t)
    {
        t.Add("ffi_alloc", (i, a) =>
        {
            long n = Values.ToLong(a[0]);
            if (n < 0 || n > 104857600) throw new LpcRuntimeException("ffi_alloc: illegal size");
            return new LpcBuffer((int)n);
        });
        t.Add("ffi_free", (i, a) =>
        {
            if (a[0] is LpcBuffer b)
            {
                if (Pins.TryGetValue(b, out var h)) { h.Free(); Pins.Remove(b); }
                Array.Clear(b.Bytes, 0, b.Bytes.Length);
            }
            return LpcValue.Zero;
        });
        t.Add("ffi_address", (i, a) =>
        {
            if (a[0] is not LpcBuffer b || b.Length == 0) return LpcValue.Zero;
            return new LpcInt((long)Pin(b));
        });
        t.Add("ffi_peek", (i, a) =>
        {
            long addr = Values.ToLong(a[0]);
            long nL = Values.ToLong(a[1]);
            if (nL < -1 || nL > 1048576) throw new LpcRuntimeException("ffi_peek: size out of range");
            int n = (int)nL;
            // valid_ffi gates the read before any memory is touched,
            // including the C-string (-1) form.
            var master = i.Objects.MasterObject;
            if (master != null && i.HasFunction(master, "valid_ffi"))
            {
                var ok = i.CallFunction(master, "valid_ffi", new LpcString("peek"), new LpcInt(addr), i.CurrentObject?.Value ?? LpcValue.Zero);
                if (ok == null || ok is LpcPromise || !ok.IsTrue)
                    throw new LpcRuntimeException("*FFI security violation: 'peek' denied by master::valid_ffi.\n");
            }
            if (addr == 0) throw new LpcRuntimeException("*ffi_peek: NULL address.\n");
            if (n == -1)
            {
                var bytes = new List<byte>();
                for (int k = 0; k < 1048576; k++)
                {
                    byte b = Marshal.ReadByte((IntPtr)(addr + k));
                    if (b == 0) break;
                    bytes.Add(b);
                }
                return new LpcBuffer(bytes.ToArray());
            }
            var buf = new LpcBuffer(n);
            if (n > 0) Marshal.Copy((IntPtr)addr, buf.Bytes, 0, n);
            return buf;
        });
        t.Add("ffi_read", (i, a) =>
        {
            var b = a[0] as LpcBuffer ?? throw new LpcRuntimeException("ffi_read: buffer expected");
            int off = (int)Values.ToLong(a[1]);
            int type = (int)Values.ToLong(a[2]);
            if (off < 0 || off + SizeOf(type) > b.Length) throw new LpcRuntimeException("ffi_read: out of bounds");
            return ReadVal(b.Bytes, off, type);
        });
        t.Add("ffi_write", (i, a) =>
        {
            var b = a[0] as LpcBuffer ?? throw new LpcRuntimeException("ffi_write: buffer expected");
            int off = (int)Values.ToLong(a[1]);
            int type = (int)Values.ToLong(a[2]);
            if (off < 0 || off + SizeOf(type) > b.Length) throw new LpcRuntimeException("ffi_write: out of bounds");
            WriteVal(b.Bytes, off, type, a[3]);
            return LpcValue.Zero;
        });
        t.Add("ffi_sizeof", (i, a) => new LpcInt(SizeOf((int)Values.ToLong(a[0]))));
        t.Add("ffi_load", (i, a) =>
        {
            string name = Values.ToText(a[0]);
            var master0 = i.Objects.MasterObject;
            if (master0 != null && i.HasFunction(master0, "valid_ffi"))
            {
                var ok0 = i.CallFunction(master0, "valid_ffi", new LpcString("load"), new LpcString(name), i.CurrentObject?.Value ?? LpcValue.Zero);
                if (ok0 == null || ok0 is LpcPromise || !ok0.IsTrue)
                    throw new LpcRuntimeException("*FFI security violation: 'load' denied by master::valid_ffi.\n");
            }
            IntPtr h = IntPtr.Zero;
            var candidates = name.Length == 0
                ? new[] { "libm.so.6", "libc.so.6", "libSystem.dylib", "msvcrt.dll", "ucrtbase.dll" }
                : new[] { name };
            foreach (var c in candidates)
                if (NativeLibrary.TryLoad(c, out h)) break;
            if (h == IntPtr.Zero) { LastError = "ffi_load: cannot load " + name; return LpcValue.Zero; }
            int id = _nextLib++;
            Libs[id] = new Lib { Handle = h };
            return new LpcInt(id);
        });
        t.Add("ffi_unload", (i, a) =>
        {
            int id = (int)Values.ToLong(a[0]);
            if (ActiveCalls > 0) throw new LpcRuntimeException("ffi_unload: library in use");
            if (Libs.TryGetValue(id, out var lib)) { NativeLibrary.Free(lib.Handle); Libs.Remove(id); }
            return LpcValue.Zero;
        });
        t.Add("ffi_symbol", (i, a) =>
        {
            var lib = GetLib(a[0]);
            return NativeLibrary.TryGetExport(lib.Handle, Values.ToText(a[1]), out var p)
                ? new LpcInt((long)p) : LpcValue.Zero;
        });
        t.Add("ffi_prepare", (i, a) =>
        {
            var lib = GetLib(a[0]);
            string name = Values.ToText(a[1]);
            if (!NativeLibrary.TryGetExport(lib.Handle, name, out var p))
            {
                // sqrt/pow may live in libm while strlen is in libc: try companions.
                foreach (var c in new[] { "libm.so.6", "libc.so.6" })
                    if (NativeLibrary.TryLoad(c, out var h2) && NativeLibrary.TryGetExport(h2, name, out p)) break;
            }
            if (p == IntPtr.Zero) throw new LpcRuntimeException("ffi_prepare: symbol not found: " + name);
            SizeOf((int)Values.ToLong(a[2]));
            if (a[3] is LpcArray tarr) foreach (var tv in tarr.Items) SizeOf((int)Values.ToLong(tv));
            int id = _nextFn++;
            Fns[id] = new Fn
            {
                Ptr = p,
                Ret = (int)Values.ToLong(a[2]),
                Args = a[3] is LpcArray arr ? arr.Items.Select(v => (int)Values.ToLong(v)).ToArray() : Array.Empty<int>(),
                LibId = (int)Values.ToLong(a[0]),
            };
            return new LpcInt(id);
        });
        t.Add("ffi_call", (i, a) =>
        {
            int id = (int)Values.ToLong(a[0]);
            if (!Fns.TryGetValue(id, out var fn)) throw new LpcRuntimeException("ffi_call: invalid function");
            if (!Libs.ContainsKey(fn.LibId)) throw new LpcRuntimeException("ffi_call: library unloaded");
            var args = a[1] is LpcArray arr ? arr.Items : Array.Empty<LpcValue>();
            if (args.Length != fn.Args.Length) throw new LpcRuntimeException("ffi_call: argument count mismatch");
            var vals = new object[args.Length];
            for (int k = 0; k < args.Length; k++)
                vals[k] = fn.Args[k] switch
                {
                    9 or 10 => Values.ToDouble(args[k]),
                    11 => args[k] is LpcBuffer b ? Pin(b) : (IntPtr)Values.ToLong(args[k]),
                    _ => Values.ToLong(args[k]),
                };
            string sig = Cat(fn.Ret) + ":" + string.Concat(fn.Args.Select(Cat));
            object result;
            ActiveCalls++;
            try { result = Invoke(fn.Ptr, sig, vals); }
            finally { ActiveCalls--; }
            return fn.Ret switch
            {
                0 => LpcValue.Zero,
                9 or 10 => new LpcFloat((double)result),
                11 => new LpcInt((long)(IntPtr)result),
                1 => new LpcInt((sbyte)(long)result),
                2 => new LpcInt((byte)(long)result),
                3 => new LpcInt((short)(long)result),
                4 => new LpcInt((ushort)(long)result),
                5 => new LpcInt((int)(long)result),
                6 => new LpcInt((uint)(long)result),
                _ => new LpcInt((long)result),
            };
        });
        t.Add("ffi_status", (i, a) =>
        {
            var m = new LpcMapping();
            m[new LpcString("libraries")] = new LpcInt(Libs.Count);
            m[new LpcString("functions")] = new LpcInt(Fns.Count);
            m[new LpcString("callbacks")] = new LpcInt(Callbacks.Count);
            return m;
        });
        t.Add("ffi_error", (i, a) => new LpcString(LastError));
        t.Add("ffi_callback", (i, a) =>
        {
            if (a[0] is not LpcFunction fn) throw new LpcRuntimeException("ffi_callback: function expected");
            int id = _nextCb++;
            // qsort-style comparator: int cmp(void*, void*)
            CmpDelegate del = (x, y) =>
            {
                CallbackDepth[id] = CallbackDepth.GetValueOrDefault(id) + 1;
                try
                {
                    var r = i.CallFunctionValue(fn, new LpcValue[] { new LpcInt((long)x), new LpcInt((long)y) });
                    return (int)Values.ToLong(r);
                }
                catch { return 0; }
                finally { CallbackDepth[id]--; }
            };
            Callbacks[id] = del;
            return new LpcInt(id);
        });
        t.Add("ffi_callback_addr", (i, a) =>
        {
            int id = (int)Values.ToLong(a[0]);
            if (!Callbacks.TryGetValue(id, out var del)) throw new LpcRuntimeException("ffi_callback_addr: invalid callback");
            return new LpcInt((long)Marshal.GetFunctionPointerForDelegate(del));
        });
        t.Add("ffi_callback_free", (i, a) =>
        {
            int id = (int)Values.ToLong(a[0]);
            if (CallbackDepth.GetValueOrDefault(id) > 0)
                throw new LpcRuntimeException("*ffi_callback_free: callback is while dispatching and cannot be freed.\n");
            Callbacks.Remove(id);
            CallbackDepth.Remove(id);
            return LpcValue.Zero;
        });
        t.Add("ffi_struct_layout", (i, a) =>
        {
            var fields = a[0] is LpcArray arr
                ? arr.Items.Select(v => v is LpcInt ? (int)Values.ToLong(v) : throw new LpcRuntimeException("ffi_struct_layout: field type must be int")).ToArray()
                : Array.Empty<int>();
            int offset = 0, align = 1;
            var offsets = new List<LpcValue>();
            foreach (var f in fields)
            {
                int sz = SizeOf(f);
                align = Math.Max(align, sz);
                offset = (offset + sz - 1) / sz * sz;
                offsets.Add(new LpcInt(offset));
                offset += sz;
            }
            int total = (offset + align - 1) / align * align;
            return new LpcArray(new LpcValue[] { new LpcInt(total), new LpcArray(offsets.ToArray()) });
        });
    }

    static char Cat(int type) => type switch { 0 => 'V', 9 or 10 => 'D', 11 => 'P', _ => 'I' };

    static Lib GetLib(LpcValue v)
    {
        int id = (int)Values.ToLong(v);
        if (!Libs.TryGetValue(id, out var lib)) throw new LpcRuntimeException("ffi: invalid library handle");
        return lib;
    }

    static IntPtr Pin(LpcBuffer b)
    {
        if (!Pins.TryGetValue(b, out var h))
        {
            h = GCHandle.Alloc(b.Bytes, GCHandleType.Pinned);
            Pins[b] = h;
        }
        return h.AddrOfPinnedObject();
    }

    static LpcValue ReadVal(byte[] bytes, int off, int type) => type switch
    {
        1 => new LpcInt((sbyte)bytes[off]),
        2 => new LpcInt(bytes[off]),
        3 => new LpcInt(BitConverter.ToInt16(bytes, off)),
        4 => new LpcInt(BitConverter.ToUInt16(bytes, off)),
        5 => new LpcInt(BitConverter.ToInt32(bytes, off)),
        6 => new LpcInt(BitConverter.ToUInt32(bytes, off)),
        7 or 11 => new LpcInt(BitConverter.ToInt64(bytes, off)),
        8 => new LpcInt(unchecked((long)BitConverter.ToUInt64(bytes, off))),
        9 => new LpcFloat(BitConverter.ToSingle(bytes, off)),
        10 => new LpcFloat(BitConverter.ToDouble(bytes, off)),
        _ => throw new LpcRuntimeException("ffi_read: unknown type"),
    };

    static void WriteVal(byte[] bytes, int off, int type, LpcValue v)
    {
        byte[] src = type switch
        {
            1 or 2 => new[] { (byte)Values.ToLong(v) },
            3 or 4 => BitConverter.GetBytes((short)Values.ToLong(v)),
            5 or 6 => BitConverter.GetBytes((int)Values.ToLong(v)),
            7 or 8 or 11 => BitConverter.GetBytes(Values.ToLong(v)),
            9 => BitConverter.GetBytes((float)Values.ToDouble(v)),
            10 => BitConverter.GetBytes(Values.ToDouble(v)),
            _ => throw new LpcRuntimeException("ffi_write: unknown type"),
        };
        Array.Copy(src, 0, bytes, off, src.Length);
    }

    static object Invoke(IntPtr ptr, string sig, object[] vals)
    {
        switch (sig)
        {
            case "I:": return ((delegate* unmanaged[Cdecl]<long>)ptr)();
            case "D:": return ((delegate* unmanaged[Cdecl]<double>)ptr)();
            case "P:": return ((delegate* unmanaged[Cdecl]<IntPtr>)ptr)();
            case "V:": ((delegate* unmanaged[Cdecl]<void>)ptr)(); return null;
            case "I:I": return ((delegate* unmanaged[Cdecl]<long, long>)ptr)(Convert.ToInt64(vals[0]));
            case "D:I": return ((delegate* unmanaged[Cdecl]<long, double>)ptr)(Convert.ToInt64(vals[0]));
            case "P:I": return ((delegate* unmanaged[Cdecl]<long, IntPtr>)ptr)(Convert.ToInt64(vals[0]));
            case "V:I": ((delegate* unmanaged[Cdecl]<long, void>)ptr)(Convert.ToInt64(vals[0])); return null;
            case "I:D": return ((delegate* unmanaged[Cdecl]<double, long>)ptr)(Convert.ToDouble(vals[0]));
            case "D:D": return ((delegate* unmanaged[Cdecl]<double, double>)ptr)(Convert.ToDouble(vals[0]));
            case "P:D": return ((delegate* unmanaged[Cdecl]<double, IntPtr>)ptr)(Convert.ToDouble(vals[0]));
            case "V:D": ((delegate* unmanaged[Cdecl]<double, void>)ptr)(Convert.ToDouble(vals[0])); return null;
            case "I:P": return ((delegate* unmanaged[Cdecl]<IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]));
            case "D:P": return ((delegate* unmanaged[Cdecl]<IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]));
            case "P:P": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]));
            case "V:P": ((delegate* unmanaged[Cdecl]<IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0])); return null;
            case "I:II": return ((delegate* unmanaged[Cdecl]<long, long, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]));
            case "D:II": return ((delegate* unmanaged[Cdecl]<long, long, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]));
            case "P:II": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]));
            case "V:II": ((delegate* unmanaged[Cdecl]<long, long, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1])); return null;
            case "I:ID": return ((delegate* unmanaged[Cdecl]<long, double, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]));
            case "D:ID": return ((delegate* unmanaged[Cdecl]<long, double, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]));
            case "P:ID": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]));
            case "V:ID": ((delegate* unmanaged[Cdecl]<long, double, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1])); return null;
            case "I:IP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]));
            case "D:IP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]));
            case "P:IP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]));
            case "V:IP": ((delegate* unmanaged[Cdecl]<long, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1])); return null;
            case "I:DI": return ((delegate* unmanaged[Cdecl]<double, long, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]));
            case "D:DI": return ((delegate* unmanaged[Cdecl]<double, long, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]));
            case "P:DI": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]));
            case "V:DI": ((delegate* unmanaged[Cdecl]<double, long, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1])); return null;
            case "I:DD": return ((delegate* unmanaged[Cdecl]<double, double, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]));
            case "D:DD": return ((delegate* unmanaged[Cdecl]<double, double, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]));
            case "P:DD": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]));
            case "V:DD": ((delegate* unmanaged[Cdecl]<double, double, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1])); return null;
            case "I:DP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]));
            case "D:DP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]));
            case "P:DP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]));
            case "V:DP": ((delegate* unmanaged[Cdecl]<double, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1])); return null;
            case "I:PI": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]));
            case "D:PI": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]));
            case "P:PI": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]));
            case "V:PI": ((delegate* unmanaged[Cdecl]<IntPtr, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1])); return null;
            case "I:PD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]));
            case "D:PD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]));
            case "P:PD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]));
            case "V:PD": ((delegate* unmanaged[Cdecl]<IntPtr, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1])); return null;
            case "I:PP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]));
            case "D:PP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]));
            case "P:PP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]));
            case "V:PP": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1])); return null;
            case "I:III": return ((delegate* unmanaged[Cdecl]<long, long, long, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "D:III": return ((delegate* unmanaged[Cdecl]<long, long, long, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "P:III": return ((delegate* unmanaged[Cdecl]<long, long, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "V:III": ((delegate* unmanaged[Cdecl]<long, long, long, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2])); return null;
            case "I:IID": return ((delegate* unmanaged[Cdecl]<long, long, double, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "D:IID": return ((delegate* unmanaged[Cdecl]<long, long, double, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "P:IID": return ((delegate* unmanaged[Cdecl]<long, long, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "V:IID": ((delegate* unmanaged[Cdecl]<long, long, double, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2])); return null;
            case "I:IIP": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "D:IIP": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "P:IIP": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "V:IIP": ((delegate* unmanaged[Cdecl]<long, long, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2])); return null;
            case "I:IDI": return ((delegate* unmanaged[Cdecl]<long, double, long, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]));
            case "D:IDI": return ((delegate* unmanaged[Cdecl]<long, double, long, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]));
            case "P:IDI": return ((delegate* unmanaged[Cdecl]<long, double, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]));
            case "V:IDI": ((delegate* unmanaged[Cdecl]<long, double, long, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2])); return null;
            case "I:IDD": return ((delegate* unmanaged[Cdecl]<long, double, double, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]));
            case "D:IDD": return ((delegate* unmanaged[Cdecl]<long, double, double, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]));
            case "P:IDD": return ((delegate* unmanaged[Cdecl]<long, double, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]));
            case "V:IDD": ((delegate* unmanaged[Cdecl]<long, double, double, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2])); return null;
            case "I:IDP": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "D:IDP": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "P:IDP": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "V:IDP": ((delegate* unmanaged[Cdecl]<long, double, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2])); return null;
            case "I:IPI": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "D:IPI": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "P:IPI": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "V:IPI": ((delegate* unmanaged[Cdecl]<long, IntPtr, long, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2])); return null;
            case "I:IPD": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "D:IPD": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "P:IPD": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "V:IPD": ((delegate* unmanaged[Cdecl]<long, IntPtr, double, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2])); return null;
            case "I:IPP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "D:IPP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "P:IPP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "V:IPP": ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2])); return null;
            case "I:DII": return ((delegate* unmanaged[Cdecl]<double, long, long, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "D:DII": return ((delegate* unmanaged[Cdecl]<double, long, long, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "P:DII": return ((delegate* unmanaged[Cdecl]<double, long, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "V:DII": ((delegate* unmanaged[Cdecl]<double, long, long, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2])); return null;
            case "I:DID": return ((delegate* unmanaged[Cdecl]<double, long, double, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "D:DID": return ((delegate* unmanaged[Cdecl]<double, long, double, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "P:DID": return ((delegate* unmanaged[Cdecl]<double, long, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "V:DID": ((delegate* unmanaged[Cdecl]<double, long, double, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2])); return null;
            case "I:DIP": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "D:DIP": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "P:DIP": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "V:DIP": ((delegate* unmanaged[Cdecl]<double, long, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2])); return null;
            case "I:DDI": return ((delegate* unmanaged[Cdecl]<double, double, long, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]));
            case "D:DDI": return ((delegate* unmanaged[Cdecl]<double, double, long, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]));
            case "P:DDI": return ((delegate* unmanaged[Cdecl]<double, double, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]));
            case "V:DDI": ((delegate* unmanaged[Cdecl]<double, double, long, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2])); return null;
            case "I:DDD": return ((delegate* unmanaged[Cdecl]<double, double, double, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]));
            case "D:DDD": return ((delegate* unmanaged[Cdecl]<double, double, double, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]));
            case "P:DDD": return ((delegate* unmanaged[Cdecl]<double, double, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]));
            case "V:DDD": ((delegate* unmanaged[Cdecl]<double, double, double, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2])); return null;
            case "I:DDP": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "D:DDP": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "P:DDP": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "V:DDP": ((delegate* unmanaged[Cdecl]<double, double, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2])); return null;
            case "I:DPI": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "D:DPI": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "P:DPI": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "V:DPI": ((delegate* unmanaged[Cdecl]<double, IntPtr, long, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2])); return null;
            case "I:DPD": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "D:DPD": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "P:DPD": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "V:DPD": ((delegate* unmanaged[Cdecl]<double, IntPtr, double, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2])); return null;
            case "I:DPP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "D:DPP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "P:DPP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "V:DPP": ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2])); return null;
            case "I:PII": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "D:PII": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "P:PII": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "V:PII": ((delegate* unmanaged[Cdecl]<IntPtr, long, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2])); return null;
            case "I:PID": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "D:PID": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "P:PID": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "V:PID": ((delegate* unmanaged[Cdecl]<IntPtr, long, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2])); return null;
            case "I:PIP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "D:PIP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "P:PIP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "V:PIP": ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2])); return null;
            case "I:PDI": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]));
            case "D:PDI": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]));
            case "P:PDI": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]));
            case "V:PDI": ((delegate* unmanaged[Cdecl]<IntPtr, double, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2])); return null;
            case "I:PDD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]));
            case "D:PDD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]));
            case "P:PDD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]));
            case "V:PDD": ((delegate* unmanaged[Cdecl]<IntPtr, double, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2])); return null;
            case "I:PDP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "D:PDP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "P:PDP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "V:PDP": ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2])); return null;
            case "I:PPI": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "D:PPI": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "P:PPI": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]));
            case "V:PPI": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2])); return null;
            case "I:PPD": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "D:PPD": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "P:PPD": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]));
            case "V:PPD": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2])); return null;
            case "I:PPP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "D:PPP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "P:PPP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]));
            case "V:PPP": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2])); return null;
            case "I:IIII": return ((delegate* unmanaged[Cdecl]<long, long, long, long, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:IIII": return ((delegate* unmanaged[Cdecl]<long, long, long, long, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:IIII": return ((delegate* unmanaged[Cdecl]<long, long, long, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:IIII": ((delegate* unmanaged[Cdecl]<long, long, long, long, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:IIID": return ((delegate* unmanaged[Cdecl]<long, long, long, double, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:IIID": return ((delegate* unmanaged[Cdecl]<long, long, long, double, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:IIID": return ((delegate* unmanaged[Cdecl]<long, long, long, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:IIID": ((delegate* unmanaged[Cdecl]<long, long, long, double, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:IIIP": return ((delegate* unmanaged[Cdecl]<long, long, long, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:IIIP": return ((delegate* unmanaged[Cdecl]<long, long, long, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:IIIP": return ((delegate* unmanaged[Cdecl]<long, long, long, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:IIIP": ((delegate* unmanaged[Cdecl]<long, long, long, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:IIDI": return ((delegate* unmanaged[Cdecl]<long, long, double, long, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "D:IIDI": return ((delegate* unmanaged[Cdecl]<long, long, double, long, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "P:IIDI": return ((delegate* unmanaged[Cdecl]<long, long, double, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "V:IIDI": ((delegate* unmanaged[Cdecl]<long, long, double, long, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:IIDD": return ((delegate* unmanaged[Cdecl]<long, long, double, double, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "D:IIDD": return ((delegate* unmanaged[Cdecl]<long, long, double, double, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "P:IIDD": return ((delegate* unmanaged[Cdecl]<long, long, double, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "V:IIDD": ((delegate* unmanaged[Cdecl]<long, long, double, double, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:IIDP": return ((delegate* unmanaged[Cdecl]<long, long, double, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:IIDP": return ((delegate* unmanaged[Cdecl]<long, long, double, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:IIDP": return ((delegate* unmanaged[Cdecl]<long, long, double, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:IIDP": ((delegate* unmanaged[Cdecl]<long, long, double, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:IIPI": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, long, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:IIPI": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, long, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:IIPI": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:IIPI": ((delegate* unmanaged[Cdecl]<long, long, IntPtr, long, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:IIPD": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, double, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:IIPD": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, double, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:IIPD": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:IIPD": ((delegate* unmanaged[Cdecl]<long, long, IntPtr, double, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:IIPP": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:IIPP": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:IIPP": return ((delegate* unmanaged[Cdecl]<long, long, IntPtr, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:IIPP": ((delegate* unmanaged[Cdecl]<long, long, IntPtr, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:IDII": return ((delegate* unmanaged[Cdecl]<long, double, long, long, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:IDII": return ((delegate* unmanaged[Cdecl]<long, double, long, long, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:IDII": return ((delegate* unmanaged[Cdecl]<long, double, long, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:IDII": ((delegate* unmanaged[Cdecl]<long, double, long, long, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:IDID": return ((delegate* unmanaged[Cdecl]<long, double, long, double, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:IDID": return ((delegate* unmanaged[Cdecl]<long, double, long, double, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:IDID": return ((delegate* unmanaged[Cdecl]<long, double, long, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:IDID": ((delegate* unmanaged[Cdecl]<long, double, long, double, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:IDIP": return ((delegate* unmanaged[Cdecl]<long, double, long, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:IDIP": return ((delegate* unmanaged[Cdecl]<long, double, long, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:IDIP": return ((delegate* unmanaged[Cdecl]<long, double, long, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:IDIP": ((delegate* unmanaged[Cdecl]<long, double, long, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:IDDI": return ((delegate* unmanaged[Cdecl]<long, double, double, long, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "D:IDDI": return ((delegate* unmanaged[Cdecl]<long, double, double, long, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "P:IDDI": return ((delegate* unmanaged[Cdecl]<long, double, double, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "V:IDDI": ((delegate* unmanaged[Cdecl]<long, double, double, long, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:IDDD": return ((delegate* unmanaged[Cdecl]<long, double, double, double, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "D:IDDD": return ((delegate* unmanaged[Cdecl]<long, double, double, double, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "P:IDDD": return ((delegate* unmanaged[Cdecl]<long, double, double, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "V:IDDD": ((delegate* unmanaged[Cdecl]<long, double, double, double, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:IDDP": return ((delegate* unmanaged[Cdecl]<long, double, double, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:IDDP": return ((delegate* unmanaged[Cdecl]<long, double, double, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:IDDP": return ((delegate* unmanaged[Cdecl]<long, double, double, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:IDDP": ((delegate* unmanaged[Cdecl]<long, double, double, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:IDPI": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, long, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:IDPI": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, long, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:IDPI": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:IDPI": ((delegate* unmanaged[Cdecl]<long, double, IntPtr, long, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:IDPD": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, double, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:IDPD": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, double, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:IDPD": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:IDPD": ((delegate* unmanaged[Cdecl]<long, double, IntPtr, double, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:IDPP": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:IDPP": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:IDPP": return ((delegate* unmanaged[Cdecl]<long, double, IntPtr, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:IDPP": ((delegate* unmanaged[Cdecl]<long, double, IntPtr, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:IPII": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, long, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:IPII": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, long, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:IPII": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:IPII": ((delegate* unmanaged[Cdecl]<long, IntPtr, long, long, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:IPID": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, double, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:IPID": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, double, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:IPID": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:IPID": ((delegate* unmanaged[Cdecl]<long, IntPtr, long, double, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:IPIP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:IPIP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:IPIP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, long, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:IPIP": ((delegate* unmanaged[Cdecl]<long, IntPtr, long, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:IPDI": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, long, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "D:IPDI": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, long, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "P:IPDI": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "V:IPDI": ((delegate* unmanaged[Cdecl]<long, IntPtr, double, long, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:IPDD": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, double, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "D:IPDD": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, double, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "P:IPDD": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "V:IPDD": ((delegate* unmanaged[Cdecl]<long, IntPtr, double, double, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:IPDP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:IPDP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:IPDP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, double, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:IPDP": ((delegate* unmanaged[Cdecl]<long, IntPtr, double, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:IPPI": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, long, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:IPPI": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, long, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:IPPI": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, long, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:IPPI": ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, long, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:IPPD": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, double, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:IPPD": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, double, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:IPPD": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, double, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:IPPD": ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, double, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:IPPP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, IntPtr, long>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:IPPP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, IntPtr, double>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:IPPP": return ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, IntPtr, IntPtr>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:IPPP": ((delegate* unmanaged[Cdecl]<long, IntPtr, IntPtr, IntPtr, void>)ptr)(Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:DIII": return ((delegate* unmanaged[Cdecl]<double, long, long, long, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:DIII": return ((delegate* unmanaged[Cdecl]<double, long, long, long, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:DIII": return ((delegate* unmanaged[Cdecl]<double, long, long, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:DIII": ((delegate* unmanaged[Cdecl]<double, long, long, long, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:DIID": return ((delegate* unmanaged[Cdecl]<double, long, long, double, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:DIID": return ((delegate* unmanaged[Cdecl]<double, long, long, double, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:DIID": return ((delegate* unmanaged[Cdecl]<double, long, long, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:DIID": ((delegate* unmanaged[Cdecl]<double, long, long, double, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:DIIP": return ((delegate* unmanaged[Cdecl]<double, long, long, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:DIIP": return ((delegate* unmanaged[Cdecl]<double, long, long, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:DIIP": return ((delegate* unmanaged[Cdecl]<double, long, long, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:DIIP": ((delegate* unmanaged[Cdecl]<double, long, long, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:DIDI": return ((delegate* unmanaged[Cdecl]<double, long, double, long, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "D:DIDI": return ((delegate* unmanaged[Cdecl]<double, long, double, long, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "P:DIDI": return ((delegate* unmanaged[Cdecl]<double, long, double, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "V:DIDI": ((delegate* unmanaged[Cdecl]<double, long, double, long, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:DIDD": return ((delegate* unmanaged[Cdecl]<double, long, double, double, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "D:DIDD": return ((delegate* unmanaged[Cdecl]<double, long, double, double, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "P:DIDD": return ((delegate* unmanaged[Cdecl]<double, long, double, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "V:DIDD": ((delegate* unmanaged[Cdecl]<double, long, double, double, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:DIDP": return ((delegate* unmanaged[Cdecl]<double, long, double, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:DIDP": return ((delegate* unmanaged[Cdecl]<double, long, double, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:DIDP": return ((delegate* unmanaged[Cdecl]<double, long, double, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:DIDP": ((delegate* unmanaged[Cdecl]<double, long, double, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:DIPI": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, long, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:DIPI": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, long, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:DIPI": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:DIPI": ((delegate* unmanaged[Cdecl]<double, long, IntPtr, long, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:DIPD": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, double, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:DIPD": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, double, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:DIPD": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:DIPD": ((delegate* unmanaged[Cdecl]<double, long, IntPtr, double, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:DIPP": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:DIPP": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:DIPP": return ((delegate* unmanaged[Cdecl]<double, long, IntPtr, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:DIPP": ((delegate* unmanaged[Cdecl]<double, long, IntPtr, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:DDII": return ((delegate* unmanaged[Cdecl]<double, double, long, long, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:DDII": return ((delegate* unmanaged[Cdecl]<double, double, long, long, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:DDII": return ((delegate* unmanaged[Cdecl]<double, double, long, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:DDII": ((delegate* unmanaged[Cdecl]<double, double, long, long, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:DDID": return ((delegate* unmanaged[Cdecl]<double, double, long, double, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:DDID": return ((delegate* unmanaged[Cdecl]<double, double, long, double, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:DDID": return ((delegate* unmanaged[Cdecl]<double, double, long, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:DDID": ((delegate* unmanaged[Cdecl]<double, double, long, double, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:DDIP": return ((delegate* unmanaged[Cdecl]<double, double, long, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:DDIP": return ((delegate* unmanaged[Cdecl]<double, double, long, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:DDIP": return ((delegate* unmanaged[Cdecl]<double, double, long, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:DDIP": ((delegate* unmanaged[Cdecl]<double, double, long, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:DDDI": return ((delegate* unmanaged[Cdecl]<double, double, double, long, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "D:DDDI": return ((delegate* unmanaged[Cdecl]<double, double, double, long, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "P:DDDI": return ((delegate* unmanaged[Cdecl]<double, double, double, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "V:DDDI": ((delegate* unmanaged[Cdecl]<double, double, double, long, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:DDDD": return ((delegate* unmanaged[Cdecl]<double, double, double, double, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "D:DDDD": return ((delegate* unmanaged[Cdecl]<double, double, double, double, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "P:DDDD": return ((delegate* unmanaged[Cdecl]<double, double, double, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "V:DDDD": ((delegate* unmanaged[Cdecl]<double, double, double, double, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:DDDP": return ((delegate* unmanaged[Cdecl]<double, double, double, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:DDDP": return ((delegate* unmanaged[Cdecl]<double, double, double, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:DDDP": return ((delegate* unmanaged[Cdecl]<double, double, double, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:DDDP": ((delegate* unmanaged[Cdecl]<double, double, double, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:DDPI": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, long, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:DDPI": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, long, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:DDPI": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:DDPI": ((delegate* unmanaged[Cdecl]<double, double, IntPtr, long, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:DDPD": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, double, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:DDPD": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, double, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:DDPD": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:DDPD": ((delegate* unmanaged[Cdecl]<double, double, IntPtr, double, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:DDPP": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:DDPP": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:DDPP": return ((delegate* unmanaged[Cdecl]<double, double, IntPtr, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:DDPP": ((delegate* unmanaged[Cdecl]<double, double, IntPtr, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:DPII": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, long, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:DPII": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, long, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:DPII": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:DPII": ((delegate* unmanaged[Cdecl]<double, IntPtr, long, long, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:DPID": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, double, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:DPID": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, double, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:DPID": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:DPID": ((delegate* unmanaged[Cdecl]<double, IntPtr, long, double, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:DPIP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:DPIP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:DPIP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, long, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:DPIP": ((delegate* unmanaged[Cdecl]<double, IntPtr, long, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:DPDI": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, long, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "D:DPDI": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, long, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "P:DPDI": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "V:DPDI": ((delegate* unmanaged[Cdecl]<double, IntPtr, double, long, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:DPDD": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, double, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "D:DPDD": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, double, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "P:DPDD": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "V:DPDD": ((delegate* unmanaged[Cdecl]<double, IntPtr, double, double, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:DPDP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:DPDP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:DPDP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, double, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:DPDP": ((delegate* unmanaged[Cdecl]<double, IntPtr, double, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:DPPI": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, long, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:DPPI": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, long, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:DPPI": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, long, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:DPPI": ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, long, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:DPPD": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, double, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:DPPD": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, double, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:DPPD": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, double, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:DPPD": ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, double, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:DPPP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, IntPtr, long>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:DPPP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, IntPtr, double>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:DPPP": return ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, IntPtr, IntPtr>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:DPPP": ((delegate* unmanaged[Cdecl]<double, IntPtr, IntPtr, IntPtr, void>)ptr)(Convert.ToDouble(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:PIII": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:PIII": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:PIII": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:PIII": ((delegate* unmanaged[Cdecl]<IntPtr, long, long, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:PIID": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:PIID": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:PIID": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:PIID": ((delegate* unmanaged[Cdecl]<IntPtr, long, long, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:PIIP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:PIIP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:PIIP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, long, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:PIIP": ((delegate* unmanaged[Cdecl]<IntPtr, long, long, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:PIDI": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "D:PIDI": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "P:PIDI": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "V:PIDI": ((delegate* unmanaged[Cdecl]<IntPtr, long, double, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:PIDD": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "D:PIDD": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "P:PIDD": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "V:PIDD": ((delegate* unmanaged[Cdecl]<IntPtr, long, double, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:PIDP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:PIDP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:PIDP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, double, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:PIDP": ((delegate* unmanaged[Cdecl]<IntPtr, long, double, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:PIPI": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:PIPI": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:PIPI": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:PIPI": ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:PIPD": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:PIPD": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:PIPD": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:PIPD": ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:PIPP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:PIPP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:PIPP": return ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:PIPP": ((delegate* unmanaged[Cdecl]<IntPtr, long, IntPtr, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:PDII": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:PDII": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:PDII": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:PDII": ((delegate* unmanaged[Cdecl]<IntPtr, double, long, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:PDID": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:PDID": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:PDID": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:PDID": ((delegate* unmanaged[Cdecl]<IntPtr, double, long, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:PDIP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:PDIP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:PDIP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, long, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:PDIP": ((delegate* unmanaged[Cdecl]<IntPtr, double, long, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:PDDI": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "D:PDDI": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "P:PDDI": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "V:PDDI": ((delegate* unmanaged[Cdecl]<IntPtr, double, double, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:PDDD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "D:PDDD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "P:PDDD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "V:PDDD": ((delegate* unmanaged[Cdecl]<IntPtr, double, double, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:PDDP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:PDDP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:PDDP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, double, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:PDDP": ((delegate* unmanaged[Cdecl]<IntPtr, double, double, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:PDPI": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:PDPI": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:PDPI": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:PDPI": ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:PDPD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:PDPD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:PDPD": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:PDPD": ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:PDPP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:PDPP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:PDPP": return ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:PDPP": ((delegate* unmanaged[Cdecl]<IntPtr, double, IntPtr, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), Convert.ToDouble(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:PPII": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:PPII": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:PPII": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:PPII": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:PPID": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:PPID": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:PPID": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:PPID": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:PPIP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:PPIP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:PPIP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:PPIP": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, long, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:PPDI": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "D:PPDI": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "P:PPDI": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3]));
            case "V:PPDI": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:PPDD": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "D:PPDD": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "P:PPDD": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3]));
            case "V:PPDD": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:PPDP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:PPDP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:PPDP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:PPDP": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, double, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), Convert.ToDouble(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            case "I:PPPI": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, long, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "D:PPPI": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, long, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "P:PPPI": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, long, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3]));
            case "V:PPPI": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, long, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToInt64(vals[3])); return null;
            case "I:PPPD": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, double, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "D:PPPD": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, double, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "P:PPPD": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, double, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3]));
            case "V:PPPD": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, double, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), Convert.ToDouble(vals[3])); return null;
            case "I:PPPP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, long>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "D:PPPP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, double>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "P:PPPP": return ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3]));
            case "V:PPPP": ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void>)ptr)((IntPtr)Convert.ToInt64(vals[0]), (IntPtr)Convert.ToInt64(vals[1]), (IntPtr)Convert.ToInt64(vals[2]), (IntPtr)Convert.ToInt64(vals[3])); return null;
            default: throw new LpcRuntimeException("ffi_call: unsupported signature " + sig);
        }
    }
}
