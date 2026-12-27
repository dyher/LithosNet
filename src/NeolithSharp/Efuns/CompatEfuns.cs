using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// Legacy commercial-lib compat efuns (opt-in: config
/// "compat efuns : dhzg"). Shapes inferred from call sites in a
/// GBK-era LPC lib whose driver source is lost. Three groups:
///
/// Scene/AOI -- getoid/get_x/get_y/get_z/add_to_scene/
///   remove_from_scene/get_scene_object(_2)/set_block/remove_block:
///   a generic scene index (scene id z + x/y), same idea as the
///   mmorpg_entity_* spatial index but object-keyed, because that is
///   the shape the old lib calls. Radius/type semantics are a
///   documented guess (Chebyshev radius, type ignored unless the
///   object carries a "compat_type" property).
///
/// Persistence -- get_save_2/set_save_2/add_save_2/delete_save_2:
///   dotted-key field access persisted through the journal store
///   (mmorpg_store_*, store "compat_save" under /data). The record
///   owner defaults to the object name; compat_save_id(obj, id)
///   binds a stable id (account/char id) instead. NOTE: in the
///   original lib these are lib methods over a SaveDbase2 mapping;
///   registering them as efuns only matters for objects that do not
///   inherit that feature -- a local definition always shadows us.
///
/// Protocol -- send_user/write_user/notify: HONEST STUB. The wire
///   protocol of the lost driver cannot be guessed from call sites
///   (format strings like "%c%d%w" hint at byte/word/dword fields,
///   but framing, encryption and client behaviour are unknowable
///   without the client or a packet capture). These record the call
///   shape (target count, format, estimated byte length) and return
///   a plausible value so lib logic can run and be measured; they
///   do NOT send anything. compat_stub_stats()/compat_stub_log()
///   expose the record. Nothing here pretends to be the protocol.
/// </summary>
public static class CompatEfuns
{
    sealed class SceneEntry { public long Oid; public int Z, X, Y, Type; public bool InScene; public bool Invisible; public LpcObjectInstance Obj; public (int,int,int)? Bucket; }
    static readonly Dictionary<LpcObjectInstance, SceneEntry> Scene = new();
    // AOI bucket index: (z, areaX, areaY) with AREA_SIZE=10 cells, so
    // get/have_scene_object touch 1-9 buckets instead of scanning every
    // scene entry (map reset loops call them per cell per map).
    static readonly Dictionary<(int,int,int), HashSet<LpcObjectInstance>> SceneBuckets = new();
    static (int,int,int) BucketOf(int z, int x, int y) => (z, x / 10, y / 10);
    static void IndexRemove(SceneEntry e)
    {
        if (e.Bucket is { } b && SceneBuckets.TryGetValue(b, out var set))
        {
            set.Remove(e.Obj);
            if (set.Count == 0) SceneBuckets.Remove(b);
        }
        e.Bucket = null;
    }
    static void IndexAdd(SceneEntry e)
    {
        IndexRemove(e);
        if (!e.InScene) return;
        var b = BucketOf(e.Z, e.X, e.Y);
        if (!SceneBuckets.TryGetValue(b, out var set))
            SceneBuckets[b] = set = new HashSet<LpcObjectInstance>();
        set.Add(e.Obj);
        e.Bucket = b;
    }
    static readonly Dictionary<string, string> SaveIds = new(StringComparer.Ordinal);
    static readonly HashSet<long> Blocks = new();
    static readonly Dictionary<long, LpcObjectInstance> MapObjects = new();
    static long _nextOid = 1;
    static readonly Dictionary<LpcObjectInstance, long> ExchangeResult = new();
    static readonly Dictionary<(LpcObjectInstance, long), long> Effects = new();
    static readonly Dictionary<LpcObjectInstance, string> ExchangeString = new();
    static readonly Dictionary<int, (int MaxX, int MaxY, Dictionary<int,(int,int,int,int)> Jump)> XyCache = new();
    static readonly object Lock = new();

    // protocol stub record
    static long _sendUser, _writeUser, _notify, _sendBytes;
    static readonly List<string> StubLog = new();

    public static void ClearAll()
    {
        lock (Lock)
        {
            Scene.Clear(); SceneBuckets.Clear(); Effects.Clear(); SaveIds.Clear(); Blocks.Clear(); ExchangeResult.Clear(); ExchangeString.Clear(); XyCache.Clear();
            _nextOid = 1; _sendUser = _writeUser = _notify = _sendBytes = 0;
            StubLog.Clear();
        }
    }

    static LpcObjectInstance ObjOf(Interpreter i, LpcValue[] a, int idx)
    {
        if (a.Length > idx && a[idx] is LpcObject o && o.Runtime is LpcObjectInstance inst)
            return inst;
        return i.CurrentObject;
    }

    static SceneEntry Entry(LpcObjectInstance obj)
    {
        if (obj == null) return null;
        lock (Lock)
        {
            if (!Scene.TryGetValue(obj, out var e))
                Scene[obj] = e = new SceneEntry { Oid = _nextOid++, Obj = obj };
            return e;
        }
    }

    static long BlockKey(int z, int x, int y) =>
        ((long)z << 42) ^ ((long)(x & 0x1FFFFF) << 21) ^ (uint)(y & 0x1FFFFF);

    static void Record(string kind, string detail)
    {
        lock (Lock)
        {
            StubLog.Add(kind + " " + detail);
            if (StubLog.Count > 200) StubLog.RemoveAt(0);
        }
    }

    // Estimated wire length from a send_user format string:
    // %c=1 %w=2 %d=4 %s=arg length %%=1, other %x=1. A guess for
    // measurement only -- the real framing is unknown (see header).
    // Encode send_user format: %c byte, %w u16 LE, %d u32 LE,
    // %s GBK bytes + NUL. Framing unknown: raw payload (documented).
    static byte[] EncodePacket(string fmt, LpcValue[] a, int argStart)
    {
        // send_user(me, fmt, ({...})) packs varargs into one array.
        if (a.Length == argStart + 1 && a[argStart] is LpcArray packed)
        {
            var flat = new LpcValue[argStart + packed.Items.Length];
            Array.Copy(a, flat, argStart);
            Array.Copy(packed.Items, 0, flat, argStart, packed.Items.Length);
            a = flat;
        }
        var buf = new List<byte>(); int ai = argStart;
        for (int k = 0; k < fmt.Length; k++)
        {
            if (fmt[k] != '%' || k + 1 >= fmt.Length) { buf.Add((byte)fmt[k]); continue; }
            char c = fmt[++k];
            var v = ai < a.Length ? a[ai] : LpcValue.Zero; ai++;
            switch (c)
            {
                case 'c': buf.Add((byte)Values.ToLong(v)); break;
                case 'w': buf.AddRange(BitConverter.GetBytes((ushort)Values.ToLong(v))); break;
                case 'd': buf.AddRange(BitConverter.GetBytes((uint)Values.ToLong(v))); break;
                case 's': buf.AddRange(CharsetTables.Encode(Values.ToText(v), "gbk")); buf.Add(0); break;
                case '%': buf.Add((byte)'%'); ai--; break;
                default: buf.Add((byte)Values.ToLong(v)); break;
            }
        }
        return buf.ToArray();
    }
    static int SendToTargets(LpcValue target, byte[] payload)
    {
        int sent = 0;
        void One(LpcValue v)
        {
            if (v is LpcObject o && o.Runtime is LpcObjectInstance inst && inst.Session != null)
            { inst.Session.SendBytes(payload); sent++; }
        }
        if (target is LpcArray arr) foreach (var v in arr.Items) One(v);
        else One(target);
        return sent;
    }
    static long EstimateBytes(string fmt, LpcValue[] a, int argStart)
    {
        long n = 0; int ai = argStart;
        for (int k = 0; k < fmt.Length; k++)
        {
            if (fmt[k] != '%' || k + 1 >= fmt.Length) { n++; continue; }
            char c = fmt[++k];
            n += c switch
            {
                'c' => 1, 'w' => 2, 'd' => 4,
                's' => ai < a.Length ? Values.ToText(a[ai]).Length : 0,
                _ => 1,
            };
            ai++;
        }
        return n;
    }

    static int TargetCount(LpcValue v) =>
        v is LpcArray arr ? arr.Items.Length : v.IsTrue ? 1 : 0;

    // ---- persistence over the journal store ----
    const string StoreName = "compat_save";
    static bool _storeOpened;

    static string OwnerKey(Interpreter i, LpcObjectInstance obj)
    {
        string name = obj?.ObjectName ?? "/";
        lock (Lock) return SaveIds.TryGetValue(name, out var id) ? id : name;
    }

    static void EnsureStore(Interpreter i)
    {
        if (_storeOpened) return;
        try { StoreEfuns.OpenNamed(i, StoreName, "/data"); _storeOpened = true; }
        catch { /* read-only mudlib: fall back to in-memory only */ }
    }

    static readonly Dictionary<string, LpcValue> MemSave = new(StringComparer.Ordinal);

    static LpcValue SaveGet(Interpreter i, string fullKey)
    {
        EnsureStore(i);
        if (_storeOpened)
        {
            var v = StoreEfuns.GetNamed(StoreName, fullKey);
            if (v != null) return v;
        }
        lock (Lock) return MemSave.TryGetValue(fullKey, out var m) ? m : LpcValue.Zero;
    }

    static void SavePut(Interpreter i, string fullKey, LpcValue v)
    {
        EnsureStore(i);
        if (_storeOpened) { StoreEfuns.PutNamed(StoreName, fullKey, v); return; }
        lock (Lock) MemSave[fullKey] = v;
    }

    static void SaveDelete(Interpreter i, string fullKey)
    {
        EnsureStore(i);
        if (_storeOpened) { StoreEfuns.DeleteNamed(StoreName, fullKey); return; }
        lock (Lock) MemSave.Remove(fullKey);
    }


    // map/xy/%03d.xy: first line "maxX maxY", "@ n = x1,y1,x2,y2"
    // jump-in rects, "> n = ... > z m" jump-out rects.
    static (int, int, Dictionary<int,(int,int,int,int)>) LoadXy(Interpreter i, int z)
    {
        lock (Lock) if (XyCache.TryGetValue(z, out var c)) return c;
        int mx = 1000, my = 1000;
        var jump = new Dictionary<int,(int,int,int,int)>();
        try
        {
            string fp = Path.Combine(i.Config.MudlibDirectory, "map", "xy", z.ToString("D3") + ".xy");
            if (File.Exists(fp))
            {
                foreach (var line in File.ReadAllLines(fp))
                {
                    var s = line.Trim();
                    if (s.Length == 0) continue;
                    if (char.IsDigit(s[0]))
                    {
                        var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2) { int.TryParse(parts[0], out mx); int.TryParse(parts[1], out my); }
                    }
                    else if (s[0] == '@')
                    {
                        var eq = s.Split('=');
                        if (eq.Length != 2) continue;
                        if (!int.TryParse(eq[0].Substring(1).Trim(), out int n)) continue;
                        var nums = eq[1].Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(v => int.TryParse(v.Trim(), out int vv) ? vv : 0).ToArray();
                        if (nums.Length >= 4) jump[n] = (nums[0], nums[1], nums[2], nums[3]);
                    }
                }
            }
        }
        catch { }
        var result = (mx, my, jump);
        lock (Lock) XyCache[z] = result;
        return result;
    }

    static string UserSavePath(Interpreter i, string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length < 3) return null;
        foreach (char ch in id)
            if (!(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '#')) return null;
        return Path.Combine(i.Config.MudlibDirectory, "data",
            id[0].ToString(), id[1].ToString(), id[2].ToString(), id, "user.dat");
    }

    static bool SaveUserObject(LpcObjectInstance obj, string path)
    {
        if (obj == null || path == null) return false;
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.Append('#').Append(obj.Program.FileName).Append('\n');
            for (int v = 0; v < obj.Program.Variables.Length && v < obj.Variables.Length; v++)
            {
                var def = obj.Program.Variables[v];
                if (def.NoSave || obj.Program.Variables.Skip(v + 1).Any(x => x.Name == def.Name)) continue;
                var val = obj.Variables[v];
                if (val is LpcInt zz && zz.Value == 0) continue;
                if (val is LpcUndefined) continue;
                sb.Append(def.Name).Append(' ').Append(LpcSerialize.Serialize(val)).Append('\n');
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, sb.ToString());
            return true;
        }
        catch { return false; }
    }

    static bool RestoreUserObject(LpcObjectInstance obj, string path)
    {
        if (obj == null || path == null || !File.Exists(path)) return false;
        try
        {
            var saved = new Dictionary<string, LpcValue>();
            foreach (var line in File.ReadAllText(path).Split('\n'))
            {
                if (line.Length == 0 || line[0] == '#') continue;
                int sp = line.IndexOf(' ');
                if (sp <= 0) continue;
                saved[line.Substring(0, sp)] = LpcSerialize.Deserialize(line.Substring(sp + 1));
            }
            for (int v = 0; v < obj.Program.Variables.Length && v < obj.Variables.Length; v++)
            {
                var def = obj.Program.Variables[v];
                if (def.NoSave || obj.Program.Variables.Skip(v + 1).Any(x => x.Name == def.Name)) continue;
                if (saved.TryGetValue(def.Name, out var val)) obj.Variables[v] = LpcSerialize.CoerceForClass(def.ClassName, val);
            }
            return true;
        }
        catch { return false; }
    }

    public static void Register(EfunTable t)
    {
        // ---- scene / AOI ----
        // sizeof_inventory(me, from, to): dhzg slot-range count; slots are
        // not modelled, approximate with inventory size capped to range.
        // move_item(who, from, to): move this_object into who, slot in
        // [from,to] recorded via get_d/set_d shape (compat_d:d).
        t.Add("move_item", (i, a) =>
        {
            var item = i.CurrentObject; var who = ObjOf(i, a, 0);
            if (item == null || who == null) return LpcValue.Zero;
            long from = a.Length > 1 ? Values.ToLong(a[1]) : 1;
            long to = a.Length > 2 ? Values.ToLong(a[2]) : from;
            var used = new HashSet<long>(who.Inventory.Where(x => x != item && !x.Destructed)
                .Select(x => x.Properties.TryGetValue("compat_d:d", out var v) ? Values.ToLong(v) : 0));
            long slot = 0;
            for (long s = Math.Max(from, 1); s <= to; s++) if (!used.Contains(s)) { slot = s; break; }
            if (slot == 0 && from > 0) return LpcValue.Zero;
            item.Environment?.Inventory.Remove(item);
            item.Environment = who;
            if (!who.Inventory.Contains(item)) who.Inventory.Add(item);
            item.Properties["compat_d:d"] = new LpcInt(slot);
            return new LpcInt(slot);
        });
        t.Add("remove_item", (i, a) =>
        {
            var item = ObjOf(i, a, 0) ?? i.CurrentObject;
            if (item == null) return LpcValue.Zero;
            item.Environment?.Inventory.Remove(item); item.Environment = null;
            item.Properties["compat_d:d"] = LpcValue.Zero;
            return new LpcInt(1);
        });
        t.Add("sizeof_inventory", (i, a) =>
        {
            var o = ObjOf(i, a, 0);
            if (o == null) return LpcValue.Zero;
            int n = o.Inventory.Count(x => !x.Destructed);
            if (a.Length > 2) n = Math.Min(n, (int)(Values.ToLong(a[2]) - Values.ToLong(a[1]) + 1));
            return new LpcInt(n);
        });
        t.Add("getoid", (i, a) => new LpcInt(Entry(ObjOf(i, a, 0))?.Oid ?? 0));
        t.Add("get_x", (i, a) => new LpcInt(Entry(ObjOf(i, a, 0))?.X ?? 0));
        t.Add("get_y", (i, a) => new LpcInt(Entry(ObjOf(i, a, 0))?.Y ?? 0));
        t.Add("get_z", (i, a) => new LpcInt(Entry(ObjOf(i, a, 0))?.Z ?? 0));
        // add_to_scene(z, x, y[, ...]) on this_object, or
        // add_to_scene(obj, z, x, y) -- both shapes seen in the wild.
        t.Add("add_to_scene", (i, a) =>
        {
            int off = a.Length > 0 && a[0] is LpcObject ? 1 : 0;
            var e = Entry(ObjOf(i, a, 0));
            if (e == null || a.Length < off + 3) return LpcValue.Zero;
            lock (Lock)
            {
                e.Z = (int)Values.ToLong(a[off]);
                e.X = (int)Values.ToLong(a[off + 1]);
                e.Y = (int)Values.ToLong(a[off + 2]);
                e.InScene = true;
                if (e.Type == 0)
                {
                    string prog = e.Obj.Program.FileName ?? "";
                    e.Type = prog.Contains("/user/") ? 1
                        : prog.Contains("/npc/") || prog.StartsWith("/npc") ? 2
                        : prog.Contains("item") ? 4 : 0;
                }
                IndexAdd(e);
            }
            return new LpcInt(1);
        });
        t.Add("remove_from_scene", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj == null) return LpcValue.Zero;
            lock (Lock) { if (Scene.TryGetValue(obj, out var se)) { se.InScene = false; IndexRemove(se); } }
            return new LpcInt(1);
        });
        // get_scene_object(z, x, y[, type[, flag]]) -> object *
        // Type: USER 1 / CHAR 2 / ITEM 4 / SEAL 8 (inc/public.h),
        // recorded by move_object(obj,z,x,y,type). Flag semantics
        // inferred: 1 = the single AREA_SIZE(10) block containing
        // (x,y) (map reset loops step by AREA_SIZE with flag 1);
        // absent/other (direction masks in go.c) = 3x3 areas view.
        List<LpcValue> SceneHits(int z, int x, int y, long type, long flag, bool hasFlag)
        {
            int ax = x / 10 * 10, ay = y / 10 * 10;
            int x0 = hasFlag && flag == 1 ? ax : ax - 10;
            int x1 = hasFlag && flag == 1 ? ax + 9 : ax + 19;
            int y0 = hasFlag && flag == 1 ? ay : ay - 10;
            int y1 = hasFlag && flag == 1 ? ay + 9 : ay + 19;
            var hits = new List<LpcValue>();
            lock (Lock)
            {
                for (int bx = x0 / 10; bx <= x1 / 10; bx++)
                for (int by = y0 / 10; by <= y1 / 10; by++)
                {
                    if (!SceneBuckets.TryGetValue((z, bx, by), out var set)) continue;
                    foreach (var obj in set)
                    {
                        if (!Scene.TryGetValue(obj, out var e)) continue;
                        if (obj.Destructed || !e.InScene || e.Z != z) continue;
                        if (e.X < x0 || e.X > x1 || e.Y < y0 || e.Y > y1) continue;
                        if (type != 0 && (e.Type & type) == 0) continue;
                        hits.Add(obj.Value);
                    }
                }
            }
            return hits;
        }
        LpcValue SceneObjects(Interpreter i, LpcValue[] a)
        {
            // get_scene_object_2(obj, type): view around obj.
            if (a.Length >= 1 && a[0] is LpcObject)
            {
                var e = Entry(ObjOf(i, a, 0));
                if (e == null) return LpcArray.Empty;
                long tp = a.Length > 1 ? Values.ToLong(a[1]) : 0;
                return new LpcArray(SceneHits(e.Z, e.X, e.Y, tp, 0, false).ToArray());
            }
            if (a.Length < 3) return LpcArray.Empty;
            int z = (int)Values.ToLong(a[0]), x = (int)Values.ToLong(a[1]),
                y = (int)Values.ToLong(a[2]);
            long type = a.Length > 3 ? Values.ToLong(a[3]) : 0;
            long flag = a.Length > 4 ? Values.ToLong(a[4]) : 0;
            return new LpcArray(SceneHits(z, x, y, type, flag, a.Length > 4).ToArray());
        }
        t.Add("get_scene_object", SceneObjects);
        t.Add("get_scene_object_2", SceneObjects);
        // have_scene_object(z, x, y, type[, flag]) -> 1/0
        t.Add("have_scene_object", (i, a) =>
        {
            if (a.Length < 4) return LpcValue.Zero;
            var hits = SceneHits((int)Values.ToLong(a[0]), (int)Values.ToLong(a[1]),
                (int)Values.ToLong(a[2]), Values.ToLong(a[3]),
                a.Length > 4 ? Values.ToLong(a[4]) : 0, a.Length > 4);
            return new LpcInt(hits.Count > 0 ? 1 : 0);
        });
        // get_near_object(z, x, y, radius, type) -> nearest object/0
        t.Add("get_near_object", (i, a) =>
        {
            if (a.Length < 5) return LpcValue.Zero;
            int z = (int)Values.ToLong(a[0]), x = (int)Values.ToLong(a[1]),
                y = (int)Values.ToLong(a[2]), radius = (int)Values.ToLong(a[3]);
            long type = Values.ToLong(a[4]);
            LpcObjectInstance best = null; long bestD = long.MaxValue;
            lock (Lock)
            {
                for (int bx = (x - radius) / 10; bx <= (x + radius) / 10; bx++)
                for (int by = (y - radius) / 10; by <= (y + radius) / 10; by++)
                {
                    if (!SceneBuckets.TryGetValue((z, bx, by), out var set)) continue;
                    foreach (var obj in set)
                    {
                        if (!Scene.TryGetValue(obj, out var e)) continue;
                        if (obj.Destructed || !e.InScene || e.Z != z) continue;
                        if (type != 0 && (e.Type & type) == 0) continue;
                        long d = Math.Max(Math.Abs(e.X - x), Math.Abs(e.Y - y));
                        if (d <= radius && d < bestD) { bestD = d; best = obj; }
                    }
                }
            }
            return best != null ? best.Value : LpcValue.Zero;
        });
        // get_range_object(z, x, y, range, type) / _2(obj, range, type):
        // Chebyshev-range AOI query (say/fight/heart call sites).
        List<LpcValue> RangeHits(int z, int x, int y, int range, long type)
        {
            var hits = new List<LpcValue>();
            lock (Lock)
            {
                for (int bx = (x - range) / 10; bx <= (x + range) / 10; bx++)
                for (int by = (y - range) / 10; by <= (y + range) / 10; by++)
                {
                    if (!SceneBuckets.TryGetValue((z, bx, by), out var set)) continue;
                    foreach (var obj in set)
                    {
                        if (!Scene.TryGetValue(obj, out var e)) continue;
                        if (obj.Destructed || !e.InScene || e.Z != z) continue;
                        if (type != 0 && (e.Type & type) == 0) continue;
                        if (Math.Max(Math.Abs(e.X - x), Math.Abs(e.Y - y)) > range) continue;
                        hits.Add(obj.Value);
                    }
                }
            }
            return hits;
        }
        t.Add("get_range_object", (i, a) => a.Length < 5 ? LpcArray.Empty
            : new LpcArray(RangeHits((int)Values.ToLong(a[0]), (int)Values.ToLong(a[1]),
                (int)Values.ToLong(a[2]), (int)Values.ToLong(a[3]), Values.ToLong(a[4])).ToArray()));
        t.Add("get_range_object_2", (i, a) =>
        {
            var e = Entry(ObjOf(i, a, 0));
            if (e == null || a.Length < 3) return LpcArray.Empty;
            return new LpcArray(RangeHits(e.Z, e.X, e.Y,
                (int)Values.ToLong(a[1]), Values.ToLong(a[2])).ToArray());
        });
        // set/get_invisible(obj, flag): scene visibility flag.
        t.Add("set_invisible", (i, a) =>
        {
            var e = Entry(ObjOf(i, a, 0));
            if (e != null && a.Length > 1) lock (Lock) e.Invisible = Values.ToLong(a[1]) != 0;
            return new LpcInt(1);
        });
        t.Add("get_invisible", (i, a) =>
        {
            var e = Entry(ObjOf(i, a, 0));
            return new LpcInt(e != null && e.Invisible ? 1 : 0);
        });
        // record_login(obj, id, flag): driver-side login accounting in
        // the original; locally a no-op success.
        t.Add("record_login", (i, a) => new LpcInt(1));
        // move_object(obj, z, x, y, type): dhzg scene move. Other
        // shapes fall through to the stock FluffOS move_object.
        var stockMove = t.Get("move_object");
        t.Add("move_object", (i, a) =>
        {
            if (a.Length >= 5 && a[0] is LpcObject && a[1] is LpcInt)
            {
                var e = Entry(ObjOf(i, a, 0));
                if (e == null) return LpcValue.Zero;
                lock (Lock)
                {
                    e.Z = (int)Values.ToLong(a[1]);
                    e.X = (int)Values.ToLong(a[2]);
                    e.Y = (int)Values.ToLong(a[3]);
                    e.Type = (int)Values.ToLong(a[4]);
                    e.InScene = true;
                    IndexAdd(e);
                }
                return new LpcInt(1);
            }
            return stockMove != null ? stockMove(i, a) : LpcValue.Zero;
        });
        t.Add("set_block", (i, a) =>
        {
            if (a.Length >= 3) lock (Lock) Blocks.Add(BlockKey(
                (int)Values.ToLong(a[0]), (int)Values.ToLong(a[1]), (int)Values.ToLong(a[2])));
            return new LpcInt(1);
        });
        t.Add("remove_block", (i, a) =>
        {
            if (a.Length >= 3) lock (Lock) Blocks.Remove(BlockKey(
                (int)Values.ToLong(a[0]), (int)Values.ToLong(a[1]), (int)Values.ToLong(a[2])));
            return new LpcInt(1);
        });
        t.Add("get_block", (i, a) => new LpcInt(a.Length >= 3 && Blocks.Contains(BlockKey(
            (int)Values.ToLong(a[0]), (int)Values.ToLong(a[1]), (int)Values.ToLong(a[2]))) ? 1 : 0));

        // ---- persistence (dotted keys, journal store) ----
        t.Add("compat_save_id", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null && a.Length > 1)
                lock (Lock) SaveIds[obj.ObjectName] = Values.ToText(a[1]);
            return new LpcInt(1);
        });
        t.Add("get_save_2", (i, a) => a.Length > 0
            ? SaveGet(i, OwnerKey(i, i.CurrentObject) + "|" + Values.ToText(a[0]))
            : LpcValue.Zero);
        t.Add("set_save_2", (i, a) =>
        {
            if (a.Length < 2) return LpcValue.Zero;
            SavePut(i, OwnerKey(i, i.CurrentObject) + "|" + Values.ToText(a[0]), a[1]);
            return a[1];
        });
        t.Add("add_save_2", (i, a) =>
        {
            if (a.Length < 2) return LpcValue.Zero;
            string key = OwnerKey(i, i.CurrentObject) + "|" + Values.ToText(a[0]);
            var old = SaveGet(i, key);
            var next = old.IsTrue
                ? new LpcInt(Values.ToLong(old) + Values.ToLong(a[1])) : a[1];
            SavePut(i, key, next);
            return next;
        });
        t.Add("delete_save_2", (i, a) =>
        {
            if (a.Length > 0)
                SaveDelete(i, OwnerKey(i, i.CurrentObject) + "|" + Values.ToText(a[0]));
            return new LpcInt(1);
        });

        // ---- protocol: HONEST STUB, records shape, sends nothing ----
        t.Add("send_user", (i, a) =>
        {
            string fmt = a.Length > 1 ? Values.ToText(a[1]) : "";
            byte[] payload = EncodePacket(fmt, a, 2);
            int sent = SendToTargets(a.Length > 0 ? a[0] : LpcValue.Zero, payload);
            lock (Lock) { _sendUser++; _sendBytes += payload.Length; }
            Record("send_user", "targets=" + (a.Length > 0 ? TargetCount(a[0]) : 0)
                + " fmt=" + fmt + " bytes=" + payload.Length + " sent=" + sent);
            return new LpcInt(payload.Length);
        });
        t.Add("write_user", (i, a) =>
        {
            string fmt = a.Length > 1 ? Values.ToText(a[1]) : "";
            byte[] payload = EncodePacket(fmt, a, 2);
            int sent = SendToTargets(a.Length > 0 ? a[0] : LpcValue.Zero, payload);
            lock (Lock) _writeUser++;
            Record("write_user", "fmt=" + fmt + " bytes=" + payload.Length + " sent=" + sent);
            return new LpcInt(1);
        });
        t.Add("notify", (i, a) =>
        {
            lock (Lock) _notify++;
            Record("notify", a.Length > 0 ? Values.ToText(a[0]) : "");
            return new LpcInt(1);
        });
        t.Add("compat_stub_stats", (i, a) =>
        {
            var m = new LpcMapping();
            lock (Lock)
            {
                m[new LpcString("send_user")] = new LpcInt(_sendUser);
                m[new LpcString("write_user")] = new LpcInt(_writeUser);
                m[new LpcString("notify")] = new LpcInt(_notify);
                m[new LpcString("send_est_bytes")] = new LpcInt(_sendBytes);
                m[new LpcString("scene_objects")] = new LpcInt(Scene.Count);
                m[new LpcString("protocol")] = new LpcString("stub: not implemented, shape recorded only");
            }
            return m;
        });
        t.Add("compat_stub_log", (i, a) =>
        {
            lock (Lock)
                return new LpcArray(StubLog.Select(s => (LpcValue)new LpcString(s)).ToArray());
        });

        // ---- small shape guesses ----
        // (to_int already exists in the stock efun set.)
        t.Add("range_value", (i, a) =>
        {
            if (a.Length < 3) return a.Length > 0 ? a[0] : LpcValue.Zero;
            long v = Values.ToLong(a[0]), lo = Values.ToLong(a[1]), hi = Values.ToLong(a[2]);
            return new LpcInt(Math.Clamp(v, Math.Min(lo, hi), Math.Max(lo, hi)));
        });
        // Unknown semantics: return 0 rather than inventing data.
        t.Add("get_char_picid", (i, a) => LpcValue.Zero);
        // Effect flags: per-object id -> value map. get_effect_3 is
        // the remaining-time query shape; set_effect_2 carries an
        // extra flag argument. Values are stored verbatim.
        t.Add("get_effect", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj == null || a.Length < 2) return LpcValue.Zero;
            lock (Lock) return new LpcInt(Effects.TryGetValue((obj, Values.ToLong(a[1])), out var v) ? v : 0);
        });
        t.Add("get_effect_3", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj == null || a.Length < 2) return LpcValue.Zero;
            lock (Lock) return new LpcInt(Effects.TryGetValue((obj, Values.ToLong(a[1])), out var v) ? v : 0);
        });
        t.Add("set_effect", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null && a.Length > 2)
                lock (Lock) Effects[(obj, Values.ToLong(a[1]))] = Values.ToLong(a[2]);
            return new LpcInt(1);
        });
        t.Add("set_effect_2", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null && a.Length > 2)
                lock (Lock) Effects[(obj, Values.ToLong(a[1]))] = Values.ToLong(a[2]);
            return new LpcInt(1);
        });
        // Map bounds from map/xy/%03d.xy first line (fallback 1000).
        t.Add("get_map_max_x", (i, a) => new LpcInt(
            a.Length > 0 ? LoadXy(i, (int)Values.ToLong(a[0])).Item1 : 1000));
        t.Add("get_map_max_y", (i, a) => new LpcInt(
            a.Length > 0 ? LoadXy(i, (int)Values.ToLong(a[0])).Item2 : 1000));
        // get_jumpin(z, n) -> packed x*1000+y (rect centre) or 0.
        t.Add("get_jumpin", (i, a) =>
        {
            if (a.Length < 2) return LpcValue.Zero;
            var xy = LoadXy(i, (int)Values.ToLong(a[0]));
            if (!xy.Item3.TryGetValue((int)Values.ToLong(a[1]), out var r))
                return LpcValue.Zero;
            return new LpcInt((long)((r.Item1 + r.Item3) / 2) * 1000 + (r.Item2 + r.Item4) / 2);
        });
        t.Add("inside_jumpin", (i, a) =>
        {
            if (a.Length < 4) return LpcValue.Zero;
            var xy = LoadXy(i, (int)Values.ToLong(a[0]));
            if (!xy.Item3.TryGetValue((int)Values.ToLong(a[3]), out var r))
                return LpcValue.Zero;
            long x = Values.ToLong(a[1]), y = Values.ToLong(a[2]);
            return new LpcInt(x >= r.Item1 && x <= r.Item3 && y >= r.Item2 && y <= r.Item4 ? 1 : 0);
        });
        t.Add("is_god", (i, a) => LpcValue.Zero);

        // ---- high-frequency shapes from whole-tree measurement ----
        // strchr(s, char[, start]) -> index or -1 (C shape).
        t.Add("strchr", (i, a) =>
        {
            if (a.Length < 2) return new LpcInt(-1);
            string s = Values.ToText(a[0]);
            char c = a[1] is LpcString cs && cs.ToString().Length > 0
                ? cs.ToString()[0] : (char)Values.ToLong(a[1]);
            int start = a.Length > 2 ? (int)Values.ToLong(a[2]) : 0;
            // dhzg shape: start -1 searches the last occurrence (master compile_object).
            if (start < 0) return new LpcInt(s.LastIndexOf(c));
            return new LpcInt(start <= s.Length ? s.IndexOf(c, start) : -1);
        });
        // tell_user is the text sibling of send_user: same stub record.
        t.Add("tell_user", (i, a) =>
        {
            lock (Lock) _writeUser++;
            Record("tell_user", "targets=" + (a.Length > 0 ? TargetCount(a[0]) : 0)
                + " fmt=" + (a.Length > 1 ? Values.ToText(a[1]) : ""));
            return new LpcInt(1);
        });
        t.Add("time2", (i, a) => new LpcInt(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        t.Add("gone_time", (i, a) => new LpcInt(a.Length > 0
            ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Values.ToLong(a[0]) : 0));
        // get_d/set_d: per-object dbase field (properties bag).
        t.Add("get_d", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj == null) return LpcValue.Zero;
            string key = a.Length > 1 ? Values.ToText(a[1]) : "d";
            return obj.Properties.TryGetValue("compat_d:" + key, out var v) ? v : LpcValue.Zero;
        });
        t.Add("set_d", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj == null || a.Length < 2) return LpcValue.Zero;
            // set_d(value) and set_d(key, value) shapes both occur.
            if (a.Length > 2) { obj.Properties["compat_d:" + Values.ToText(a[1])] = a[2]; return a[2]; }
            obj.Properties["compat_d:d"] = a[1];
            return a[1];
        });
        t.Add("set_x", (i, a) => { var e = Entry(ObjOf(i, a, 0));
            if (e != null && a.Length > 0) e.X = (int)Values.ToLong(a[^1]); return new LpcInt(e?.X ?? 0); });
        t.Add("set_y", (i, a) => { var e = Entry(ObjOf(i, a, 0));
            if (e != null && a.Length > 0) e.Y = (int)Values.ToLong(a[^1]); return new LpcInt(e?.Y ?? 0); });
        t.Add("set_z", (i, a) => { var e = Entry(ObjOf(i, a, 0));
            if (e != null && a.Length > 0) e.Z = (int)Values.ToLong(a[^1]); return new LpcInt(e?.Z ?? 0); });
        // ---- dhzg boot/login shapes (2026-12-27, call-site inferred) ----
        // Machine whitelist gate: original driver returned a CPU model
        // string checked against a hardcoded list in master; returning
        // the list's first entry is the documented 放行 (see dhzg 評估).
        t.Add("get_machine_model_number", (i, a) =>
            new LpcString("广州网游数码科技有限公司  版权所有"));
        // set_map_object(map_obj, z) / get_map_object(z) -> map_obj
        t.Add("set_map_object", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null && a.Length > 1)
                lock (Lock) MapObjects[Values.ToLong(a[1])] = obj;
            return new LpcInt(1);
        });
        t.Add("get_map_object", (i, a) =>
        {
            if (a.Length > 0)
                lock (Lock)
                    if (MapObjects.TryGetValue(Values.ToLong(a[0]), out var m) && !m.Destructed)
                        return m.Value;
            return LpcValue.Zero;
        });
        // get_valid_xy(z, x, y, block_mask) -> packed int x*1000+y or 0
        // (call sites: p/1000, p%1000). .blk not loaded: set_block only.
        t.Add("get_valid_xy", (i, a) =>
        {
            if (a.Length < 3) return LpcValue.Zero;
            int z = (int)Values.ToLong(a[0]), x = (int)Values.ToLong(a[1]),
                y = (int)Values.ToLong(a[2]);
            lock (Lock)
                if (Blocks.Contains(BlockKey(z, x, y))) return LpcValue.Zero;
            return new LpcInt((long)x * 1000 + y);
        });
        t.Add("get_xy_point", (i, a) => new LpcInt(100 * 1000 + 100));
        t.Add("sizeof_xy_point", (i, a) => LpcValue.Zero);
        // effect dbase: per-object mapping bag.
        t.Add("get_effect_dbase", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null && obj.Properties.TryGetValue("compat_effect_dbase", out var v))
                return v;
            return new LpcMapping();
        });
        t.Add("set_effect_dbase", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null && a.Length > 1)
                obj.Properties["compat_effect_dbase"] = a[1];
            return new LpcInt(1);
        });
        // Multi-stage heart timers: accept and report success; the
        // lib also calls heart_beat() directly, scheduling is TODO.
        foreach (var n in new[] { "set_heart_timer", "set_heart_timer_2",
            "set_heart_count_2", "set_heart_state", "set_heart_loop" })
            t.Add(n, (i, a) => new LpcInt(a.Length > 1 ? Values.ToLong(a[^1]) : 1));
        // Account backend: external PHP service is gone. Local stub:
        // passwd_decrypt returns the code unchanged (plaintext shape),
        // db_user_authentic records only; login chain wiring is in lib.
        t.Add("passwd_decrypt", (i, a) => a.Length > 1 ? a[1] : LpcValue.Zero);
        // Local account backend (external PHP gone): results are
        // delivered through get_exchange_result/urs_string, the
        // channels the lib callouts poll. User data persists as
        // data/a/b/c/<id>/user.dat in save_object format.
        t.Add("db_user_authentic", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null) lock (Lock) ExchangeString[obj] = "ok:1:1:1";
            Record("db_user_authentic", "local backend ok");
            return new LpcInt(1);
        });
        t.Add("db_user_exist", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            string path = a.Length > 1 ? UserSavePath(i, Values.ToText(a[1])) : null;
            long r = path != null && File.Exists(path) ? 1 : 0;
            if (obj != null) lock (Lock) ExchangeResult[obj] = r;
            return new LpcInt(1);
        });
        t.Add("db_user_check", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null) lock (Lock) ExchangeString[obj] = "ok:1";
            return new LpcInt(1);
        });
        t.Add("db_user_restore", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            string path = a.Length > 1 ? UserSavePath(i, Values.ToText(a[1])) : null;
            bool ok = RestoreUserObject(obj, path);
            if (obj != null) lock (Lock) ExchangeResult[obj] = ok ? 1 : 0;
            return new LpcInt(ok ? 1 : 0);
        });
        t.Add("db_user_save", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            string path = a.Length > 1 ? UserSavePath(i, Values.ToText(a[1])) : null;
            bool ok = SaveUserObject(obj, path);
            if (obj != null) lock (Lock) ExchangeResult[obj] = ok ? 1 : 0;
            return new LpcInt(ok ? 1 : 0);
        });
        // db_user_fee(obj, php-request): billing hook to the dead PHP
        // service; locally succeed immediately.
        t.Add("db_user_fee", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null) lock (Lock) ExchangeResult[obj] = 1;
            return new LpcInt(1);
        });
        // db_user_quit(obj, id): account-service quit notice; local ok.
        t.Add("db_user_quit", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null) lock (Lock) ExchangeResult[obj] = 1;
            return new LpcInt(1);
        });
        t.Add("db_user_clear", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null) lock (Lock) { ExchangeResult.Remove(obj); ExchangeString.Remove(obj); }
            return new LpcInt(1);
        });
        t.Add("get_exchange_result", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null) lock (Lock)
                if (ExchangeResult.TryGetValue(obj, out var r)) return new LpcInt(r);
            return new LpcInt(-1);
        });
        t.Add("get_ip_name", (i, a) => new LpcString("127.0.0.1"));
        t.Add("get_exchange_urs_string", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj != null) lock (Lock)
                if (ExchangeString.TryGetValue(obj, out var s)) return new LpcString(s);
            return new LpcString("ok:1:1:1");
        });
        t.Add("strlwr", (i, a) =>
        {
            string s = a.Length > 0 ? Values.ToText(a[0]) : "";
            return new LpcString(s.ToLowerInvariant());
        });
        t.Add("strupr", (i, a) => new LpcString(
            (a.Length > 0 ? Values.ToText(a[0]) : "").ToUpperInvariant()));
        t.Add("get_heart_timer", (i, a) => LpcValue.Zero);
        t.Add("get_heart_count_2", (i, a) => new LpcInt(1));
        foreach (var n in new[] { "get_heart_timer_2", "get_heart_state",
            "get_heart_loop", "get_heart_count", "get_heart_beat",
            "get_heart_idle", "get_heart_sec" })
            t.Add(n, (i, a) => LpcValue.Zero);
        foreach (var n in new[] { "set_heart_3min", "set_heart_beat_status",
            "set_heart_count", "set_heart_idle", "set_heart_sec" })
            t.Add(n, (i, a) => new LpcInt(1));
        // get_verb(): GSE name for FluffOS query_verb().
        t.Add("get_verb", (i, a) => i.CurrentVerb != null ? new LpcString(i.CurrentVerb) : LpcValue.Zero);
        // random100(): GSE percentage roll, 0..99 (fight/die/pet rates).
        t.Add("random100", (i, a) => new LpcInt(i.Loop.Random(100)));
        t.Add("rawurlencode", (i, a) =>
        {
            var bytes = a.Length > 0 && a[0] is LpcString s ? s.Bytes
                : System.Text.Encoding.UTF8.GetBytes(a.Length > 0 ? Values.ToText(a[0]) : "");
            var sb = new System.Text.StringBuilder();
            foreach (byte b in bytes)
            {
                if ((b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z') ||
                    (b >= '0' && b <= '9') || b == '-' || b == '_' || b == '.' || b == '~')
                    sb.Append((char)b);
                else sb.Append('%').Append(b.ToString("X2"));
            }
            return new LpcString(sb.ToString());
        });
        t.Add("short_time", (i, a) =>
        {
            long ts = a.Length > 0 && Values.ToLong(a[0]) > 0
                ? Values.ToLong(a[0]) : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return new LpcString(DateTimeOffset.FromUnixTimeSeconds(ts)
                .ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss"));
        });
        t.Add("short_time_2", (i, a) => new LpcString(
            DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMddHHmmss")));
        t.Add("db_sys_info", (i, a) => new LpcInt(1));
        t.Add("get_file_name", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            return new LpcString(obj?.ObjectName ?? "");
        });
        t.Add("log_file", (i, a) =>
        {
            // Append to mudlib /log/<name>; name is sanitised to a
            // plain file name so a legacy lib cannot escape the log dir.
            if (a.Length < 2) return LpcValue.Zero;
            string name = Path.GetFileName(Values.ToText(a[0]));
            if (name.Length == 0) return LpcValue.Zero;
            try
            {
                string dir = Path.Combine(i.Config.MudlibDirectory, "log");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, name), Values.ToText(a[1]));
                return new LpcInt(1);
            }
            catch { return LpcValue.Zero; }
        });
    }
}
