using System.Text;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// Generic journal + incremental-snapshot store (see MMORPG.md
/// "效能架構"), borrowing DGD's persistence idea at mudlib scale: state
/// changes append to a journal instead of rewriting a whole save file,
/// and a snapshot compacts the journal when it grows. Crash consistency
/// comes from framing + CRC: a torn final record (kill -9 mid-append)
/// is detected on open, dropped, and reported -- never half-applied.
///
///   mmorpg_store_open(name, dir[, options]) -> info mapping
///   mmorpg_store_put(store, key, value)     journal append, returns seq
///   mmorpg_store_delete(store, key)         journal append, returns seq
///   mmorpg_store_get(store, key)            value or 0
///   mmorpg_store_keys(store) / mmorpg_store_all(store)
///   mmorpg_store_snapshot(store)            compact now, returns seq
///   mmorpg_store_info(store) / mmorpg_store_list() / mmorpg_store_close(store)
///
/// Keys are strings; values are any saveable LPC value (int/float/
/// string/buffer/array/mapping, via the FluffOS save format). dir is a
/// mudlib path; files are &lt;dir&gt;/&lt;name&gt;.journal and
/// &lt;dir&gt;/&lt;name&gt;.snapshot. What keys mean is LPC's business --
/// the driver only knows records.
///
/// options: "fsync" always|batch|never (default batch: appends flush to
/// the OS, snapshot/close fsync; always: fsync every append, safest and
/// slowest; never: rely on the OS), "snapshot_every" (auto-snapshot
/// after N appends since the last snapshot, 0 = manual only).
///
/// On-disk record: u32le payload_len | payload | u32le crc32(payload),
/// payload = i64le seq | u8 op (1=put,2=delete,3=schema marker) |
/// u32le key_len | key | value (save format). Snapshot: "MSNP" |
/// i64le seq | u32le count | records (op=put) -- written to a temp
/// file, fsynced, atomically renamed over the old snapshot, then the
/// journal is truncated. Replay skips journal records with seq &lt;=
/// snapshot seq, so a crash between rename and truncate is harmless.
///
/// Schema version + migration（ModernUO 序列化版本形狀借鑒）：
/// LPC 在 open options 宣告目前 schema 版本與遷移鏈——
///   mmorpg_store_open(name, dir, ([
///       "version": 2,
///       "migrations": ([ 0: (: migrate_0_to_1 :),
///                        1: (: migrate_1_to_2 :) ]) ]))
/// 每步 migration 函式簽名 mapping fn(mapping all, int from_version)，
/// 回傳新版的全部資料 mapping（純轉換，勿在其中操作 store）。
/// 磁碟版本來源：snapshot 新版表頭 "MSN2" | seq | count | i32le
/// version，或 journal 的 op=3 schema marker（尚無 snapshot 時）；
/// 舊格式 "MSNP" 表頭/無 marker 一律視為版本 0。開檔時：
///   磁碟版本 &lt; 宣告版本 -> 依序跑 migration 鏈自動遷移，成功後
///     立刻 snapshot 落盤新版表頭（遷移只跑一次）；缺任一步或
///     migration 回傳非 mapping -> 明確 throw、檔案不動。
///   磁碟版本 &gt; 宣告版本 -> 明確拒絕（未知新版，勿用舊程式
///     猜著讀新存檔）；未知 snapshot 表頭（如未來 MSN9）同樣拒絕。
///   全新 store -> 直接以宣告版本蓋章（marker/snapshot），不跑遷移。
/// 未宣告 version（預設 0）的舊呼叫行為不變、snapshot 維持舊表頭。
/// 查詢：info 的 version/disk_version/migrated_from/
/// migrations_applied，或 mmorpg_store_version(store)。
/// mmorpg_store_set_version(store, v)：LPC 已自行轉換完資料時
/// 手動蓋新版章（只准升版，立刻 snapshot 落盤）。
/// </summary>
public static class StoreEfuns
{
    sealed class Store
    {
        public string Name, Dir, JournalPath, SnapshotPath;
        public Dictionary<string, LpcValue> Data = new(StringComparer.Ordinal);
        public long Seq;
        public long SinceSnapshot;
        public string Fsync = "batch";
        public long SnapshotEvery;
        public FileStream Journal;
        public long RecoveredRecords, DroppedTailBytes;
        public bool SnapshotLoaded;
        public long Version;          // LPC 宣告的目前 schema 版本
        public long DiskVersion;      // 磁碟上讀到的版本（舊格式=0）
        public long MigratedFrom = -1; // 本次 open 遷移起點，-1=未遷移
        public long MigrationsApplied;
    }

    static readonly Dictionary<string, Store> Stores = new(StringComparer.Ordinal);
    static readonly object Lock = new();

    public static void ClearAll()
    {
        lock (Lock)
        {
            foreach (var s in Stores.Values)
            {
                try { s.Journal?.Flush(true); } catch { }
                try { s.Journal?.Dispose(); } catch { }
            }
            Stores.Clear();
        }
    }

    static Store GetStore(LpcValue v)
    {
        string name = Values.ToText(v);
        lock (Lock) { if (Stores.TryGetValue(name, out var s)) return s; }
        throw new LpcRuntimeException("mmorpg_store: not open: " + name);
    }

    static string ResolveDir(Interpreter i, string dir)
    {
        string canon = Util.CanonicalPathKeepExt(dir.StartsWith('/') ? dir : "/" + dir);
        if (canon == null)
            throw new LpcRuntimeException("mmorpg_store_open: bad directory " + dir);
        return Path.Combine(i.Config.MudlibDirectory, canon.TrimStart('/'));
    }

    // Internal named-store access for other driver subsystems
    // (compat persistence layer); same journal/snapshot machinery.
    public static void OpenNamed(Interpreter i, string name, string dir) =>
        Open(i, new LpcValue[] { new LpcString(name), new LpcString(dir) });

    public static LpcValue GetNamed(string store, string key)
    {
        lock (Lock)
            return Stores.TryGetValue(store, out var s)
                && s.Data.TryGetValue(key, out var v) ? v : null;
    }

    public static void PutNamed(string store, string key, LpcValue v)
    {
        lock (Lock) { if (Stores.TryGetValue(store, out var s)) Append(s, 1, key, v); }
    }

    public static void DeleteNamed(string store, string key)
    {
        lock (Lock) { if (Stores.TryGetValue(store, out var s)) Append(s, 2, key, null); }
    }

    public static void Register(EfunTable t)
    {
        t.Add("mmorpg_store_open", (i, a) => Open(i, a));
        t.Add("mmorpg_store_put", (i, a) =>
        {
            var s = GetStore(a[0]);
            lock (Lock) return new LpcInt(Append(s, 1, Values.ToText(a[1]), a[2]));
        });
        t.Add("mmorpg_store_delete", (i, a) =>
        {
            var s = GetStore(a[0]);
            lock (Lock) return new LpcInt(Append(s, 2, Values.ToText(a[1]), null));
        });
        t.Add("mmorpg_store_get", (i, a) =>
        {
            var s = GetStore(a[0]);
            lock (Lock)
                return s.Data.TryGetValue(Values.ToText(a[1]), out var v) ? v : LpcValue.Zero;
        });
        t.Add("mmorpg_store_keys", (i, a) =>
        {
            var s = GetStore(a[0]);
            lock (Lock)
                return new LpcArray(s.Data.Keys.OrderBy(k => k, StringComparer.Ordinal)
                    .Select(k => (LpcValue)new LpcString(k)).ToArray());
        });
        t.Add("mmorpg_store_all", (i, a) =>
        {
            var s = GetStore(a[0]);
            lock (Lock)
            {
                var all = new LpcMapping();
                foreach (var (k, v) in s.Data) all[new LpcString(k)] = v;
                return all;
            }
        });
        t.Add("mmorpg_store_snapshot", (i, a) =>
        {
            var s = GetStore(a[0]);
            lock (Lock) { Snapshot(s); return new LpcInt(s.Seq); }
        });
        t.Add("mmorpg_store_info", (i, a) =>
        {
            var s = GetStore(a[0]);
            lock (Lock) return Info(s);
        });
        t.Add("mmorpg_store_list", (i, a) =>
        {
            lock (Lock)
                return new LpcArray(Stores.Keys.OrderBy(k => k, StringComparer.Ordinal)
                    .Select(k => (LpcValue)new LpcString(k)).ToArray());
        });
        t.Add("mmorpg_store_version", (i, a) =>
        {
            var s = GetStore(a[0]);
            lock (Lock) return new LpcInt(s.Version);
        });
        // LPC 已自行轉換資料後手動蓋新版章（只准升版、立刻落盤）。
        t.Add("mmorpg_store_set_version", (i, a) =>
        {
            var s = GetStore(a[0]);
            long v = Values.ToLong(a[1]);
            lock (Lock)
            {
                if (v < s.Version)
                    throw new LpcRuntimeException(
                        "mmorpg_store_set_version: downgrade " + s.Version +
                        " -> " + v + " refused");
                if (v != s.Version)
                {
                    s.Version = v;
                    s.DiskVersion = v;
                    Snapshot(s);
                }
                return new LpcInt(s.Version);
            }
        });
        t.Add("mmorpg_store_close", (i, a) =>
        {
            string name = Values.ToText(a[0]);
            lock (Lock)
            {
                if (!Stores.TryGetValue(name, out var s)) return LpcValue.Zero;
                Stores.Remove(name);
                try { s.Journal?.Flush(true); } catch { }
                try { s.Journal?.Dispose(); } catch { }
                return new LpcInt(1);
            }
        });
    }

    static LpcMapping Info(Store s)
    {
        var info = new LpcMapping();
        info[new LpcString("name")] = new LpcString(s.Name);
        info[new LpcString("keys")] = new LpcInt(s.Data.Count);
        info[new LpcString("seq")] = new LpcInt(s.Seq);
        info[new LpcString("since_snapshot")] = new LpcInt(s.SinceSnapshot);
        info[new LpcString("fsync")] = new LpcString(s.Fsync);
        info[new LpcString("snapshot_every")] = new LpcInt(s.SnapshotEvery);
        info[new LpcString("snapshot_loaded")] = new LpcInt(s.SnapshotLoaded ? 1 : 0);
        info[new LpcString("recovered_records")] = new LpcInt(s.RecoveredRecords);
        info[new LpcString("dropped_tail_bytes")] = new LpcInt(s.DroppedTailBytes);
        info[new LpcString("journal_bytes")] = new LpcInt(
            s.Journal != null ? s.Journal.Length : 0);
        info[new LpcString("version")] = new LpcInt(s.Version);
        info[new LpcString("disk_version")] = new LpcInt(s.DiskVersion);
        info[new LpcString("migrated_from")] = new LpcInt(s.MigratedFrom);
        info[new LpcString("migrations_applied")] = new LpcInt(s.MigrationsApplied);
        return info;
    }

    static LpcValue Open(Interpreter i, LpcValue[] a)
    {
        string name = Values.ToText(a[0]);
        if (name.Length == 0 || name.Contains('/') || name.Contains('\\') ||
            name.Contains(".."))
            throw new LpcRuntimeException("mmorpg_store_open: bad store name \"" + name + "\"");
        var opts = MmorpgEfuns.OptMap(a, 2, "mmorpg_store_open");
        MmorpgEfuns.CheckKeys(opts, "mmorpg_store_open",
            "fsync", "snapshot_every", "version", "migrations");
        string fsync = MmorpgEfuns.GetStr(opts, "fsync", "batch", "mmorpg_store_open");
        if (fsync != "always" && fsync != "batch" && fsync != "never")
            throw new LpcRuntimeException("mmorpg_store_open: fsync must be always|batch|never");
        long every = MmorpgEfuns.GetInt(opts, "snapshot_every", 0, "mmorpg_store_open");
        if (every < 0)
            throw new LpcRuntimeException("mmorpg_store_open: snapshot_every must be >= 0");
        long version = MmorpgEfuns.GetInt(opts, "version", 0, "mmorpg_store_open");
        if (version < 0 || version > int.MaxValue)
            throw new LpcRuntimeException("mmorpg_store_open: version must be >= 0");
        // migration 鏈：mapping int(來源版本) -> function
        var migrations = new Dictionary<long, LpcFunction>();
        if (MmorpgEfuns.Has(opts, "migrations"))
        {
            if (opts[new LpcString("migrations")] is not LpcMapping mm)
                throw new LpcRuntimeException(
                    "mmorpg_store_open: migrations must be a mapping");
            foreach (var (k, v) in mm.Entries())
            {
                if (k is not LpcInt ki || v is not LpcFunction fn)
                    throw new LpcRuntimeException(
                        "mmorpg_store_open: migrations must map int version -> function");
                migrations[ki.Value] = fn;
            }
        }
        string dir = ResolveDir(i, Values.ToText(a[1]));
        lock (Lock)
        {
            if (Stores.TryGetValue(name, out var existing))
            {
                if (MmorpgEfuns.Has(opts, "version") &&
                    version != existing.Version)
                    throw new LpcRuntimeException(
                        "mmorpg_store_open: " + name + " already open at version " +
                        existing.Version + ", cannot reopen as version " + version);
                return Info(existing);
            }
            Directory.CreateDirectory(dir);
            var s = new Store
            {
                Name = name,
                Dir = dir,
                JournalPath = Path.Combine(dir, name + ".journal"),
                SnapshotPath = Path.Combine(dir, name + ".snapshot"),
                Fsync = fsync,
                SnapshotEvery = every,
                Version = version,
            };
            bool existed = File.Exists(s.SnapshotPath) ||
                (File.Exists(s.JournalPath) &&
                 new FileInfo(s.JournalPath).Length > 0);
            LoadSnapshot(s);
            ReplayJournal(s);
            if (s.DiskVersion > version)
                throw new LpcRuntimeException(
                    "mmorpg_store_open: " + name + " 存檔版本 " + s.DiskVersion +
                    " 比宣告版本 " + version + " 新，拒絕開啟" +
                    "（未知新版勿猜讀，請升級 mudlib/driver）");
            bool migrated = false;
            if (s.DiskVersion < version && existed)
            {
                // 依鏈遷移：任一步缺失/失敗都 throw，此時 journal
                // 尚未開啟、snapshot 未寫，磁碟檔案保持原樣。
                long from = s.DiskVersion;
                for (long v = from; v < version; v++)
                {
                    if (!migrations.TryGetValue(v, out var fn))
                        throw new LpcRuntimeException(
                            "mmorpg_store_open: " + name + " 缺 migration " +
                            v + " -> " + (v + 1) + "，拒絕開啟");
                    var all = new LpcMapping();
                    foreach (var (k, val) in s.Data) all[new LpcString(k)] = val;
                    var result = i.CallFunctionValue(fn,
                        new LpcValue[] { all, new LpcInt(v) });
                    if (result is not LpcMapping nm)
                        throw new LpcRuntimeException(
                            "mmorpg_store_open: migration " + v + " -> " +
                            (v + 1) + " 必須回傳 mapping");
                    var data = new Dictionary<string, LpcValue>(StringComparer.Ordinal);
                    foreach (var (k, val) in nm.Entries())
                    {
                        if (k is not LpcString ks)
                            throw new LpcRuntimeException(
                                "mmorpg_store_open: migration " + v +
                                " 回傳的 key 必須是字串");
                        data[ks.ToString()] = val;
                    }
                    s.Data = data;
                }
                s.MigratedFrom = from;
                s.MigrationsApplied = version - from;
                migrated = true;
            }
            s.DiskVersion = version;
            s.Journal = new FileStream(s.JournalPath, FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.Read);
            s.Journal.Seek(0, SeekOrigin.End);
            Stores[name] = s;
            if (migrated)
                Snapshot(s); // 新版表頭+遷移後資料落盤，遷移只跑一次
            else if (!existed && version > 0)
                AppendMarker(s); // 全新 store 蓋章，journal-only 也認得版本
            return Info(s);
        }
    }

    // schema marker（op=3）：尚無 snapshot 時把版本寫進 journal。
    static void AppendMarker(Store s)
    {
        long seq = ++s.Seq;
        var framed = RecordBytes(seq, 3, "", new LpcInt(s.Version));
        s.Journal.Write(framed, 0, framed.Length);
        if (s.Fsync == "always") s.Journal.Flush(true);
        else if (s.Fsync == "batch") s.Journal.Flush();
        s.SinceSnapshot++;
    }

    static byte[] RecordBytes(long seq, byte op, string key, LpcValue value)
    {
        var keyBytes = Encoding.UTF8.GetBytes(key);
        var valBytes = op == 1 || op == 3
            ? Encoding.UTF8.GetBytes(LpcSerialize.Serialize(value))
            : Array.Empty<byte>();
        var payload = new byte[8 + 1 + 4 + keyBytes.Length + valBytes.Length];
        BitConverter.TryWriteBytes(payload.AsSpan(0, 8), seq);
        payload[8] = op;
        BitConverter.TryWriteBytes(payload.AsSpan(9, 4), keyBytes.Length);
        keyBytes.CopyTo(payload, 13);
        valBytes.CopyTo(payload, 13 + keyBytes.Length);
        var framed = new byte[4 + payload.Length + 4];
        BitConverter.TryWriteBytes(framed.AsSpan(0, 4), payload.Length);
        payload.CopyTo(framed, 4);
        BitConverter.TryWriteBytes(framed.AsSpan(4 + payload.Length, 4),
            (uint)MmorpgEfuns.Crc32Public(payload));
        return framed;
    }

    // Parse one framed record at pos; returns bytes consumed, or -1 when
    // the tail is torn/corrupt (short read, bad length, CRC mismatch).
    static int TryReadRecord(byte[] data, int pos,
        out long seq, out byte op, out string key, out LpcValue value)
    {
        seq = 0; op = 0; key = null; value = null;
        if (data.Length - pos < 4) return -1;
        int len = BitConverter.ToInt32(data, pos);
        if (len < 13 || data.Length - pos < 4 + len + 4) return -1;
        var payload = data.AsSpan(pos + 4, len);
        uint crc = BitConverter.ToUInt32(data, pos + 4 + len);
        if (crc != (uint)MmorpgEfuns.Crc32Public(payload.ToArray())) return -1;
        seq = BitConverter.ToInt64(payload[..8]);
        op = payload[8];
        int keyLen = BitConverter.ToInt32(payload.Slice(9, 4));
        if (keyLen < 0 || 13 + keyLen > len) return -1;
        key = Encoding.UTF8.GetString(payload.Slice(13, keyLen));
        if (op == 1 || op == 3)
        {
            try
            {
                value = LpcSerialize.Deserialize(
                    Encoding.UTF8.GetString(payload[(13 + keyLen)..]),
                    100000, 100000);
            }
            catch { return -1; }
        }
        else if (op != 2) return -1;
        return 4 + len + 4;
    }

    static void LoadSnapshot(Store s)
    {
        if (!File.Exists(s.SnapshotPath)) return;
        var data = File.ReadAllBytes(s.SnapshotPath);
        if (data.Length < 16 || data[0] != 'M' || data[1] != 'S' ||
            data[2] != 'N')
            throw new LpcRuntimeException("mmorpg_store_open: corrupt snapshot header in " + s.Name);
        int pos;
        if (data[3] == 'P')
        {
            // 舊格式表頭（無版本欄位）= schema 版本 0。
            s.DiskVersion = 0;
            pos = 16;
        }
        else if (data[3] == '2')
        {
            if (data.Length < 20)
                throw new LpcRuntimeException("mmorpg_store_open: corrupt snapshot header in " + s.Name);
            s.DiskVersion = BitConverter.ToInt32(data, 16);
            pos = 20;
        }
        else
            // 未知新版表頭：明確拒絕，不猜讀。
            throw new LpcRuntimeException(
                "mmorpg_store_open: unknown snapshot format \"MSN" +
                (char)data[3] + "\" in " + s.Name + "，拒絕開啟");
        s.Seq = BitConverter.ToInt64(data, 4);
        int count = BitConverter.ToInt32(data, 12);
        for (int n = 0; n < count; n++)
        {
            int used = TryReadRecord(data, pos, out _, out var op, out var key, out var value);
            if (used < 0 || op != 1)
                throw new LpcRuntimeException("mmorpg_store_open: corrupt snapshot record in " + s.Name);
            s.Data[key] = value;
            pos += used;
        }
        s.SnapshotLoaded = true;
    }

    static void ReplayJournal(Store s)
    {
        if (!File.Exists(s.JournalPath)) return;
        var data = File.ReadAllBytes(s.JournalPath);
        int pos = 0;
        while (pos < data.Length)
        {
            int used = TryReadRecord(data, pos, out var seq, out var op, out var key, out var value);
            if (used < 0) break; // torn tail: stop, report, truncate below
            pos += used;
            if (seq <= s.Seq) continue; // already in the snapshot
            if (op == 3)
            {
                // schema marker：只更新磁碟版本，不進資料。
                if (value is LpcInt mv) s.DiskVersion = mv.Value;
            }
            else if (op == 1) s.Data[key] = value;
            else s.Data.Remove(key);
            s.Seq = seq;
            s.RecoveredRecords++;
            s.SinceSnapshot++;
        }
        s.DroppedTailBytes = data.Length - pos;
        if (s.DroppedTailBytes > 0)
        {
            // Truncate the torn tail so future appends start clean.
            using var fs = new FileStream(s.JournalPath, FileMode.Open, FileAccess.Write);
            fs.SetLength(pos);
            fs.Flush(true);
        }
    }

    static long Append(Store s, byte op, string key, LpcValue value)
    {
        long seq = ++s.Seq;
        var framed = RecordBytes(seq, op, key, value);
        s.Journal.Write(framed, 0, framed.Length);
        if (s.Fsync == "always") s.Journal.Flush(true);
        else if (s.Fsync == "batch") s.Journal.Flush();
        if (op == 1) s.Data[key] = value; else s.Data.Remove(key);
        s.SinceSnapshot++;
        if (s.SnapshotEvery > 0 && s.SinceSnapshot >= s.SnapshotEvery)
            Snapshot(s);
        return seq;
    }

    static void Snapshot(Store s)
    {
        string tmp = s.SnapshotPath + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            // 版本 0 維持舊表頭（舊 driver 仍可讀）；>0 用 MSN2
            // 表頭多帶 i32le schema version。
            var header = new byte[s.Version > 0 ? 20 : 16];
            header[0] = (byte)'M'; header[1] = (byte)'S';
            header[2] = (byte)'N';
            header[3] = (byte)(s.Version > 0 ? '2' : 'P');
            BitConverter.TryWriteBytes(header.AsSpan(4, 8), s.Seq);
            BitConverter.TryWriteBytes(header.AsSpan(12, 4), s.Data.Count);
            if (s.Version > 0)
                BitConverter.TryWriteBytes(header.AsSpan(16, 4), (int)s.Version);
            fs.Write(header, 0, header.Length);
            foreach (var (key, value) in s.Data.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                var framed = RecordBytes(s.Seq, 1, key, value);
                fs.Write(framed, 0, framed.Length);
            }
            fs.Flush(true);
        }
        File.Move(tmp, s.SnapshotPath, overwrite: true);
        // Journal is fully covered by the snapshot now; reset it. A crash
        // before this point replays seq <= snapshot seq and skips them.
        s.Journal.SetLength(0);
        s.Journal.Seek(0, SeekOrigin.Begin);
        s.Journal.Flush(true);
        s.SinceSnapshot = 0;
    }
}
