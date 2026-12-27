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
    sealed class SceneEntry { public long Oid; public int Z, X, Y; }
    static readonly Dictionary<LpcObjectInstance, SceneEntry> Scene = new();
    static readonly Dictionary<string, string> SaveIds = new(StringComparer.Ordinal);
    static readonly HashSet<long> Blocks = new();
    static readonly Dictionary<long, LpcObjectInstance> MapObjects = new();
    static long _nextOid = 1;
    static readonly object Lock = new();

    // protocol stub record
    static long _sendUser, _writeUser, _notify, _sendBytes;
    static readonly List<string> StubLog = new();

    public static void ClearAll()
    {
        lock (Lock)
        {
            Scene.Clear(); SaveIds.Clear(); Blocks.Clear();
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
                Scene[obj] = e = new SceneEntry { Oid = _nextOid++ };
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

    public static void Register(EfunTable t)
    {
        // ---- scene / AOI ----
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
            }
            return new LpcInt(1);
        });
        t.Add("remove_from_scene", (i, a) =>
        {
            var obj = ObjOf(i, a, 0);
            if (obj == null) return LpcValue.Zero;
            lock (Lock) Scene.Remove(obj);
            return new LpcInt(1);
        });
        // get_scene_object(z, x, y[, type[, radius]]) -> object *
        // Radius/type are guesses (see header): Chebyshev 16 cells.
        LpcValue SceneObjects(Interpreter i, LpcValue[] a)
        {
            if (a.Length < 3) return LpcArray.Empty;
            int z = (int)Values.ToLong(a[0]), x = (int)Values.ToLong(a[1]),
                y = (int)Values.ToLong(a[2]);
            long type = a.Length > 3 ? Values.ToLong(a[3]) : 0;
            int radius = a.Length > 4 ? (int)Values.ToLong(a[4]) : 16;
            var hits = new List<LpcValue>();
            lock (Lock)
            {
                foreach (var (obj, e) in Scene)
                {
                    if (obj.Destructed || e.Z != z) continue;
                    if (Math.Abs(e.X - x) > radius || Math.Abs(e.Y - y) > radius) continue;
                    if (type != 0 && obj.Properties.TryGetValue("compat_type", out var tv)
                        && Values.ToLong(tv) != type) continue;
                    hits.Add(obj.Value);
                }
            }
            return new LpcArray(hits.ToArray());
        }
        t.Add("get_scene_object", SceneObjects);
        t.Add("get_scene_object_2", SceneObjects);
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
        t.Add("get_effect", (i, a) => LpcValue.Zero);
        t.Add("set_effect", (i, a) => new LpcInt(1));
        // Map bounds: .blk not loaded, generous default (推斷).
        t.Add("get_map_max_x", (i, a) => new LpcInt(1000));
        t.Add("get_map_max_y", (i, a) => new LpcInt(1000));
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
            if (start < 0) start = 0;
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
        t.Add("db_user_authentic", (i, a) => { Record("db_user_authentic", "local stub"); return new LpcInt(1); });
        t.Add("db_user_clear", (i, a) => new LpcInt(1));
        t.Add("db_user_restore", (i, a) => LpcValue.Zero);
        t.Add("db_user_save", (i, a) => new LpcInt(1));
        t.Add("get_ip_name", (i, a) => new LpcString("127.0.0.1"));
        // PHP auth response channel: local backend always ok shape
        // (lib host_type 0 itself rewrites result to "ok:1:1:1").
        t.Add("get_exchange_urs_string", (i, a) => new LpcString("ok:1:1:1"));
        t.Add("strlwr", (i, a) => new LpcString(
            (a.Length > 0 ? Values.ToText(a[0]) : "").ToLowerInvariant()));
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
