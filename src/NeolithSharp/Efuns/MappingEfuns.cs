using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>Mapping and type-check efuns.</summary>
public static class MappingEfuns
{
    public static void Register(EfunTable t)
    {
        t.Add("typeof", (i, a) => new LpcString(a[0] is LpcUndefined ? "int" : Values.TypeName(a[0])));
        t.Add("undefinedp", (i, a) => a[0] is LpcUndefined ? new LpcInt(1) : LpcValue.Zero);
        t.Add("nullp", (i, a) => a[0] is LpcUndefined ? new LpcInt(1) : LpcValue.Zero);
        t.Add("bufferp", (i, a) => a[0] is LpcBuffer ? new LpcInt(1) : LpcValue.Zero);
        t.Add("classp", (i, a) => a[0] is LpcClass ? new LpcInt(1) : LpcValue.Zero);
        t.Add("functionp", (i, a) => a[0] is LpcFunction ? new LpcInt(1) : LpcValue.Zero);
        t.Add("floatp", (i, a) => a[0] is LpcFloat ? new LpcInt(1) : LpcValue.Zero);
        t.Add("intp", (i, a) => a[0] is LpcInt || a[0] is LpcUndefined || (a[0] is LpcObject io && io.Destructed) ? new LpcInt(1) : LpcValue.Zero);
        t.Add("mapp", (i, a) => a[0] is LpcMapping ? new LpcInt(1) : LpcValue.Zero);
        t.Add("objectp", (i, a) => a[0] is LpcObject o && !o.Destructed ? new LpcInt(1) : LpcValue.Zero);
        t.Add("pointerp", (i, a) => a[0] is LpcArray ? new LpcInt(1) : LpcValue.Zero);
        t.Add("stringp", (i, a) => a[0] is LpcString ? new LpcInt(1) : LpcValue.Zero);
        t.Add("allocate_buffer", (i, a) => { long n = Values.ToLong(a[0]); if (n < 0 || n > 16777216) throw new LpcRuntimeException("Illegal buffer size " + n); return new LpcBuffer((int)n); });
        t.Add("buffer_to_string", (i, a) => a[0] is LpcBuffer b ? new LpcString(b.Bytes) : LpcString.Empty);
        t.add("string_to_buffer", "string_to_buffer", (i, a) => a[0] is LpcString s ? new LpcBuffer(s.Bytes) : new LpcBuffer(0));
        t.Add("to_int", (i, a) => new LpcInt(Values.ConvertToInt(a[0])));
        t.Add("to_float", (i, a) => new LpcFloat(Values.ConvertToFloat(a[0])));
        t.Add("to_string", (i, a) => LpcString.FromString(Values.ToText(a[0])));
        t.Add("to_array", (i, a) => a[0] is LpcArray arr ? arr : new LpcArray(new[] { a[0] }));
        t.Add("to_mapping", (i, a) => a[0] is LpcMapping m ? m : new LpcMapping());
        t.Add("m_sizeof", (i, a) => a[0] is LpcMapping m ? new LpcInt(m.Count) : LpcValue.Zero);
        t.Add("m_values", (i, a) => a[0] is LpcMapping m ? new LpcArray(m.Values().ToArray()) : LpcArray.Empty);
        t.Add("m_indices", (i, a) => a[0] is LpcMapping m ? new LpcArray(m.Keys().ToArray()) : LpcArray.Empty);
    }

    static void add(this EfunTable t, string name, string _, Efun e) => t.Add(name, e);
}
