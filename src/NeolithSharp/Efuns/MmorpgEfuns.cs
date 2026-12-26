using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// MMORPG native efuns (see MMORPG.md). All managed / cross-platform.
/// Naming: mmorpg_* prefix avoids colliding with FluffOS efuns and with
/// mudlib-defined functions; semantics are a stable public API.
/// Coordinates are integer grid cells. Entity ids are LPC-chosen ints
/// (the driver does not own entity identity; LPC objects map id -> object).
/// </summary>
public static class MmorpgEfuns
{
    sealed class MapState
    {
        public int Width, Height, Cell;
        public HashSet<long> Blocked = new();
        public Dictionary<long, (int X, int Y, long Kind)> Entities = new();
        public Dictionary<long, HashSet<long>> Grid = new(); // cellKey -> ids
        public Dictionary<long, Behavior> Behaviors = new(); // entity id -> behavior
        public long CellKey(int x, int y) => ((long)(y / Cell) << 32) | (uint)(x / Cell);
        public static long PosKey(int x, int y) => ((long)y << 32) | (uint)x;
    }

    // Native entity behavior (see mmorpg_entity_behavior): LPC configures
    // the parameters once, the driver advances every behavior in one
    // native pass per tick and reports only the resulting events, so a
    // 1000-mob patrol tick costs one efun call instead of ~4000.
    sealed class Behavior
    {
        public string Mode = "wander"; // wander | path | expire | ai
        public int HomeX, HomeY, Radius, Step = 1;
        public ulong Rng;
        public long ExpireAtMs;        // 0 = never; checked in every mode
        public List<(int X, int Y)> Path;
        public int PathIndex;
        // Scheduling: a behavior only advances when due, so one fast
        // entity tick can drive chase (500ms) and wander (2s) together.
        public long IntervalMs;
        public long NextDueMs;
        // AI mode (generic guard/chase; game flags are LPC config):
        public long TargetId;
        public long TargetKind = 1;
        public int SightRange = 10, AttackRange = 1, LeashRadius = 24;
        public int AssistRadius = 8;
        public long Group;
        public bool Aggressive, Assist, CanMove = true, CanAttack = true;
        public bool NoRandomWalk, ReturnHome = true, Returning;
        public long WanderIntervalMs = 2000, NextWanderMs;
    }

    // Shared key strings for hot result mappings (avoid re-allocating
    // and re-hashing the same keys thousands of times per tick/batch).
    static readonly LpcString KId = new("id"), KType = new("type"),
        KX = new("x"), KY = new("y"), KOldX = new("old_x"), KOldY = new("old_y"),
        KAttacker = new("attacker"), KTarget = new("target"),
        KReason = new("reason"), KAssist = new("assist"),
        KDamage = new("damage"), KCrit = new("crit"),
        KHpAfter = new("target_hp_after"), KDead = new("dead");

    static readonly Dictionary<string, MapState> Maps = new(StringComparer.Ordinal);
    static readonly object Lock = new();

    static MapState GetMap(LpcValue v)
    {
        string name = Values.ToText(v);
        lock (Lock) { if (Maps.TryGetValue(name, out var m)) return m; }
        throw new LpcRuntimeException("mmorpg: no such map: " + name);
    }

    static void GridAdd(MapState m, long id, int x, int y)
    {
        long k = m.CellKey(x, y);
        if (!m.Grid.TryGetValue(k, out var s)) m.Grid[k] = s = new HashSet<long>();
        s.Add(id);
    }
    static void GridRemove(MapState m, long id, int x, int y)
    {
        long k = m.CellKey(x, y);
        if (m.Grid.TryGetValue(k, out var s)) { s.Remove(id); if (s.Count == 0) m.Grid.Remove(k); }
    }
    static bool InBounds(MapState m, int x, int y) => x >= 0 && y >= 0 && x < m.Width && y < m.Height;

    static List<long> InRange(MapState m, int x, int y, int radius, long kind, bool filterKind)
    {
        var hits = new List<(long Dist2, long Id)>();
        long r2 = (long)radius * radius;
        int cx0 = Math.Max(0, (x - radius) / m.Cell), cx1 = (x + radius) / m.Cell;
        int cy0 = Math.Max(0, (y - radius) / m.Cell), cy1 = (y + radius) / m.Cell;
        for (int cy = cy0; cy <= cy1; cy++)
        for (int cx = cx0; cx <= cx1; cx++)
        {
            long k = ((long)cy << 32) | (uint)cx;
            if (!m.Grid.TryGetValue(k, out var ids)) continue;
            foreach (var id in ids)
            {
                var e = m.Entities[id];
                if (filterKind && e.Kind != kind) continue;
                long dx = e.X - x, dy = e.Y - y, d2 = dx * dx + dy * dy;
                if (d2 <= r2) hits.Add((d2, id));
            }
        }
        hits.Sort((a, b) => a.Dist2 != b.Dist2 ? a.Dist2.CompareTo(b.Dist2) : a.Id.CompareTo(b.Id));
        return hits.Select(h => h.Id).ToList();
    }

    static LpcArray IdArray(IEnumerable<long> ids) =>
        new(ids.Select(id => (LpcValue)new LpcInt(id)).ToArray());

    public static void Register(EfunTable t)
    {
        t.Add("mmorpg_reset", (i, a) => { lock (Lock) { Maps.Clear(); Ticks.Clear(); } TransportEfuns.ClearAll(); ProtocolEfuns.ClearAll(); WorkerEfuns.ClearAll(); StoreEfuns.ClearAll(); return new LpcInt(1); });

        // ---- maps / spatial index / AOI ----
        t.Add("mmorpg_map_create", (i, a) =>
        {
            string name = Values.ToText(a[0]);
            int w = (int)Values.ToLong(a[1]), h = (int)Values.ToLong(a[2]);
            int cell = a.Length > 3 ? (int)Values.ToLong(a[3]) : 16;
            if (w <= 0 || h <= 0 || cell <= 0) throw new LpcRuntimeException("mmorpg_map_create: bad dimensions");
            lock (Lock)
            {
                if (Maps.ContainsKey(name)) return LpcValue.Zero;
                Maps[name] = new MapState { Width = w, Height = h, Cell = cell };
            }
            return new LpcInt(1);
        });
        t.Add("mmorpg_map_destroy", (i, a) =>
        {
            lock (Lock) return Maps.Remove(Values.ToText(a[0])) ? new LpcInt(1) : LpcValue.Zero;
        });
        t.Add("mmorpg_map_set_blocked", (i, a) =>
        {
            var m = GetMap(a[0]); int x = (int)Values.ToLong(a[1]), y = (int)Values.ToLong(a[2]);
            if (!InBounds(m, x, y)) return LpcValue.Zero;
            lock (Lock)
            {
                if (Values.ToLong(a[3]) != 0) m.Blocked.Add(MapState.PosKey(x, y));
                else m.Blocked.Remove(MapState.PosKey(x, y));
            }
            return new LpcInt(1);
        });
        t.Add("mmorpg_map_blocked", (i, a) =>
        {
            var m = GetMap(a[0]); int x = (int)Values.ToLong(a[1]), y = (int)Values.ToLong(a[2]);
            if (!InBounds(m, x, y)) return new LpcInt(1);
            lock (Lock) return m.Blocked.Contains(MapState.PosKey(x, y)) ? new LpcInt(1) : LpcValue.Zero;
        });
        t.Add("mmorpg_entity_add", (i, a) =>
        {
            var m = GetMap(a[0]); long id = Values.ToLong(a[1]);
            int x = (int)Values.ToLong(a[2]), y = (int)Values.ToLong(a[3]);
            long kind = a.Length > 4 ? Values.ToLong(a[4]) : 0;
            if (!InBounds(m, x, y)) return LpcValue.Zero;
            lock (Lock)
            {
                if (m.Entities.TryGetValue(id, out var old)) GridRemove(m, id, old.X, old.Y);
                m.Entities[id] = (x, y, kind);
                GridAdd(m, id, x, y);
            }
            return new LpcInt(1);
        });
        t.Add("mmorpg_entity_remove", (i, a) =>
        {
            var m = GetMap(a[0]); long id = Values.ToLong(a[1]);
            lock (Lock)
            {
                if (!m.Entities.TryGetValue(id, out var e)) return LpcValue.Zero;
                GridRemove(m, id, e.X, e.Y);
                m.Entities.Remove(id);
                m.Behaviors.Remove(id);
            }
            return new LpcInt(1);
        });
        t.Add("mmorpg_entity_move", (i, a) =>
        {
            var m = GetMap(a[0]); long id = Values.ToLong(a[1]);
            int x = (int)Values.ToLong(a[2]), y = (int)Values.ToLong(a[3]);
            if (!InBounds(m, x, y)) return LpcValue.Zero;
            lock (Lock)
            {
                if (!m.Entities.TryGetValue(id, out var e)) return LpcValue.Zero;
                if (m.CellKey(e.X, e.Y) != m.CellKey(x, y))
                {
                    GridRemove(m, id, e.X, e.Y);
                    GridAdd(m, id, x, y);
                }
                m.Entities[id] = (x, y, e.Kind);
            }
            return new LpcInt(1);
        });
        t.Add("mmorpg_entity_pos", (i, a) =>
        {
            var m = GetMap(a[0]); long id = Values.ToLong(a[1]);
            lock (Lock)
            {
                if (!m.Entities.TryGetValue(id, out var e)) return LpcValue.Zero;
                return new LpcArray(new LpcValue[] { new LpcInt(e.X), new LpcInt(e.Y), new LpcInt(e.Kind) });
            }
        });
        t.Add("mmorpg_entity_behavior", (i, a) => EntityBehavior(a));
        t.Add("mmorpg_entity_behavior_target", (i, a) =>
        {
            var m = GetMap(a[0]); long id = Values.ToLong(a[1]);
            lock (Lock)
            {
                if (!m.Behaviors.TryGetValue(id, out var b)) return LpcValue.Zero;
                b.TargetId = a.Length > 2 ? Values.ToLong(a[2]) : 0;
                b.Returning = false;
                b.NextDueMs = 0;
                return new LpcInt(1);
            }
        });
        t.Add("mmorpg_entity_behavior_info", (i, a) =>
        {
            var m = GetMap(a[0]); long id = Values.ToLong(a[1]);
            lock (Lock)
            {
                if (!m.Behaviors.TryGetValue(id, out var b)) return LpcValue.Zero;
                var info = new LpcMapping();
                info[new LpcString("mode")] = new LpcString(b.Mode);
                info[new LpcString("target_id")] = new LpcInt(b.TargetId);
                info[new LpcString("returning")] = new LpcInt(b.Returning ? 1 : 0);
                info[new LpcString("home_x")] = new LpcInt(b.HomeX);
                info[new LpcString("home_y")] = new LpcInt(b.HomeY);
                info[new LpcString("aggressive")] = new LpcInt(b.Aggressive ? 1 : 0);
                info[new LpcString("assist")] = new LpcInt(b.Assist ? 1 : 0);
                return info;
            }
        });
        // Deployment configuration for LPC boot code (node role, ports,
        // peer address). The mudlib is trusted code; only names the
        // boot code asks for are read, nothing is enumerated.
        t.Add("mmorpg_env", (i, a) =>
        {
            string name = Values.ToText(a[0]);
            string value = Environment.GetEnvironmentVariable(name);
            if (value == null)
                return a.Length > 1 ? a[1] : LpcValue.Zero;
            return new LpcString(value);
        });
        t.Add("mmorpg_entity_tick", (i, a) => EntityTick(a));
        t.Add("mmorpg_entity_behaviors", (i, a) =>
        {
            var m = GetMap(a[0]);
            lock (Lock)
            {
                var info = new LpcMapping();
                foreach (var (id, b) in m.Behaviors.OrderBy(x => x.Key))
                    info[new LpcInt(id)] = new LpcString(b.Mode);
                return info;
            }
        });
        t.Add("mmorpg_entities_in_range", (i, a) =>
        {
            var m = GetMap(a[0]);
            int x = (int)Values.ToLong(a[1]), y = (int)Values.ToLong(a[2]), r = (int)Values.ToLong(a[3]);
            bool fk = a.Length > 4;
            long kind = fk ? Values.ToLong(a[4]) : 0;
            lock (Lock) return IdArray(InRange(m, x, y, r, kind, fk));
        });
        t.Add("mmorpg_aoi", (i, a) =>
        {
            var m = GetMap(a[0]); long id = Values.ToLong(a[1]); int r = (int)Values.ToLong(a[2]);
            lock (Lock)
            {
                if (!m.Entities.TryGetValue(id, out var e)) return LpcArray.Empty;
                return IdArray(InRange(m, e.X, e.Y, r, 0, false).Where(x => x != id));
            }
        });
        t.Add("mmorpg_aoi_diff", (i, a) =>
        {
            var oldIds = (a[0] as LpcArray)?.Items.Select(Values.ToLong).ToHashSet() ?? new HashSet<long>();
            var newIds = (a[1] as LpcArray)?.Items.Select(Values.ToLong).ToHashSet() ?? new HashSet<long>();
            var map = new LpcMapping();
            map[new LpcString("enter")] = IdArray(newIds.Except(oldIds).OrderBy(x => x));
            map[new LpcString("leave")] = IdArray(oldIds.Except(newIds).OrderBy(x => x));
            map[new LpcString("stay")] = IdArray(newIds.Intersect(oldIds).OrderBy(x => x));
            return map;
        });
        t.Add("mmorpg_distance2", (i, a) =>
        {
            long dx = Values.ToLong(a[0]) - Values.ToLong(a[2]);
            long dy = Values.ToLong(a[1]) - Values.ToLong(a[3]);
            return new LpcInt(dx * dx + dy * dy);
        });
        t.Add("mmorpg_line_of_sight", (i, a) =>
        {
            var m = GetMap(a[0]);
            int x0 = (int)Values.ToLong(a[1]), y0 = (int)Values.ToLong(a[2]);
            int x1 = (int)Values.ToLong(a[3]), y1 = (int)Values.ToLong(a[4]);
            lock (Lock)
            {
                int dx = Math.Abs(x1 - x0), dy = Math.Abs(y1 - y0);
                int sx = x0 < x1 ? 1 : -1, sy = y0 < y1 ? 1 : -1, err = dx - dy, x = x0, y = y0;
                while (true)
                {
                    if ((x != x0 || y != y0) && m.Blocked.Contains(MapState.PosKey(x, y)))
                        return LpcValue.Zero;
                    if (x == x1 && y == y1) break;
                    int e2 = 2 * err;
                    if (e2 > -dy) { err -= dy; x += sx; }
                    if (e2 < dx) { err += dx; y += sy; }
                }
            }
            return new LpcInt(1);
        });
        t.Add("mmorpg_path", (i, a) => Path(a));
        t.Add("mmorpg_map_load", (i, a) => MapLoad(a));
        t.Add("mmorpg_map_info", (i, a) =>
        {
            var m = GetMap(a[0]);
            lock (Lock) return MapInfo(m);
        });

        // ---- combat batch ----
        t.Add("mmorpg_combat_batch", (i, a) => CombatBatch(a));

        // ---- ticks (poll-driven; see TickPoll) ----
        t.Add("mmorpg_tick_register", (i, a) => TickRegister(i, a));
        t.Add("mmorpg_tick_unregister", (i, a) =>
        {
            lock (Lock) return Ticks.Remove(Values.ToText(a[0])) ? new LpcInt(1) : LpcValue.Zero;
        });
        t.Add("mmorpg_ticks", (i, a) =>
        {
            long now = NowMs();
            lock (Lock)
                return new LpcArray(Ticks.Values.OrderBy(x => x.Name, StringComparer.Ordinal)
                    .Select(x =>
                    {
                        var info = new LpcMapping();
                        info[new LpcString("name")] = new LpcString(x.Name);
                        info[new LpcString("interval_ms")] = new LpcInt(x.IntervalMs);
                        info[new LpcString("count")] = new LpcInt(x.Count);
                        info[new LpcString("next_in_ms")] = new LpcInt(Math.Max(0, x.NextDueMs - now));
                        info[new LpcString("object")] = x.Handler.Value;
                        info[new LpcString("function")] = x.FunctionValue != null
                            ? x.FunctionValue : new LpcString(x.Function);
                        return (LpcValue)info;
                    }).ToArray());
        });
        t.Add("mmorpg_tick_poll", (i, a) => new LpcInt(TickPoll(i)));

        // ---- packet codec / crypto ----
        t.Add("mmorpg_pack", (i, a) => Pack(a));
        t.Add("mmorpg_unpack", (i, a) => Unpack(a));
        t.Add("mmorpg_xor", (i, a) =>
        {
            var data = BytesOf(a[0]); var key = BytesOf(a[1]);
            if (key.Length == 0) throw new LpcRuntimeException("mmorpg_xor: empty key");
            long off = a.Length > 2 ? Values.ToLong(a[2]) : 0;
            var outB = new byte[data.Length];
            for (int k = 0; k < data.Length; k++)
                outB[k] = (byte)(data[k] ^ key[(int)((off + k) % key.Length)]);
            return new LpcBuffer(outB);
        });
        t.Add("mmorpg_crc32", (i, a) => new LpcInt(Crc32(BytesOf(a[0]))));
        t.Add("mmorpg_checksum", (i, a) =>
        {
            string algo = a.Length > 1 ? Values.ToText(a[1]).ToLowerInvariant() : "crc32";
            var data = BytesOf(a[0]);
            return algo switch
            {
                "crc32" => new LpcInt(Crc32(data)),
                "adler32" => new LpcInt(Adler32(data)),
                "fnv1a32" => new LpcInt(Fnv1a32(data)),
                _ => throw new LpcRuntimeException("mmorpg_checksum: unknown algo " + algo),
            };
        });
        // Convenience framing: u16le cmd + u16le total length + payload.
        // General protocols should use mmorpg_proto_define (ProtocolEfuns).
        t.Add("mmorpg_frame", (i, a) =>
        {
            long cmd = Values.ToLong(a[0]); var payload = BytesOf(a[1]);
            int len = 4 + payload.Length;
            if (len > 0xFFFF) throw new LpcRuntimeException("mmorpg_frame: packet too large");
            var outB = new byte[len];
            outB[0] = (byte)cmd; outB[1] = (byte)(cmd >> 8);
            outB[2] = (byte)len; outB[3] = (byte)(len >> 8);
            payload.CopyTo(outB, 4);
            return new LpcBuffer(outB);
        });
        t.Add("mmorpg_unframe", (i, a) =>
        {
            var data = BytesOf(a[0]);
            if (data.Length < 4) return LpcValue.Zero;
            int cmd = data[0] | (data[1] << 8);
            int len = data[2] | (data[3] << 8);
            if (len < 4) throw new LpcRuntimeException("mmorpg_unframe: bad length");
            if (data.Length < len) return LpcValue.Zero;
            return new LpcArray(new LpcValue[]
            {
                new LpcInt(cmd),
                new LpcBuffer(data[4..len]),
                new LpcBuffer(data[len..]),
            });
        });

        // ---- password hashing (PBKDF2, see PasswordHash below) ----
        // mmorpg_password_hash(password[, ([ "algo": "sha256",
        //   "iterations": 100000, "salt_bytes": 16, "key_bytes": 32 ])])
        //   -> "$pbkdf2-sha256$i=...$salt$hash" (fresh random salt)
        // mmorpg_password_verify(password, stored) -> 1/0, timing-safe;
        //   0 for wrong password and for non-hash (legacy plaintext)
        //   stored values, so LPC migration checks the prefix itself.
        // mmorpg_password_info(stored) -> ([ "algo":, "iterations": ])
        //   or 0 when stored is not a hash (e.g. legacy plaintext).
        t.Add("mmorpg_password_hash",
            (i, a) => new LpcString(PasswordHash(a)));
        t.Add("mmorpg_password_verify",
            (i, a) => new LpcInt(PasswordVerify(a)));
        t.Add("mmorpg_password_info", (i, a) =>
        {
            var parsed = ParsePasswordHash(Values.ToText(a[0]));
            if (parsed == null) return LpcValue.Zero;
            var info = new LpcMapping();
            info[new LpcString("algo")] = new LpcString(parsed.Value.Algo);
            info[new LpcString("iterations")] = new LpcInt(parsed.Value.Iterations);
            return info;
        });
    }

    // ---- password hashing ----
    // PBKDF2 (BCL, managed, cross-platform; Argon2 is not in the BCL
    // and a native dependency would break the all-platform rule).
    // Stored format is PHC-flavoured and self-describing so parameters
    // can be raised later without invalidating old hashes:
    //   $pbkdf2-sha256$i=<iterations>$<base64 salt>$<base64 hash>
    // algo: sha256 (default) | sha512 | sha1 (legacy verify only in
    // practice; hashing with it is allowed but not recommended).
    static System.Security.Cryptography.HashAlgorithmName Pbkdf2Algo(string algo) =>
        algo switch
        {
            "sha256" => System.Security.Cryptography.HashAlgorithmName.SHA256,
            "sha512" => System.Security.Cryptography.HashAlgorithmName.SHA512,
            "sha1" => System.Security.Cryptography.HashAlgorithmName.SHA1,
            _ => throw new LpcRuntimeException("mmorpg_password: unknown algo " + algo),
        };

    static string PasswordHash(LpcValue[] a)
    {
        var password = BytesOf(a[0]);
        var opts = OptMap(a, 1, "mmorpg_password_hash");
        string algo = GetStr(opts, "algo", "sha256", "mmorpg_password_hash")
            .ToLowerInvariant();
        long iterations = GetInt(opts, "iterations", 100000, "mmorpg_password_hash");
        long saltBytes = GetInt(opts, "salt_bytes", 16, "mmorpg_password_hash");
        long keyBytes = GetInt(opts, "key_bytes", 32, "mmorpg_password_hash");
        if (iterations < 1 || iterations > 10000000)
            throw new LpcRuntimeException("mmorpg_password_hash: iterations out of range");
        if (saltBytes < 8 || saltBytes > 64)
            throw new LpcRuntimeException("mmorpg_password_hash: salt_bytes must be 8..64");
        if (keyBytes < 16 || keyBytes > 64)
            throw new LpcRuntimeException("mmorpg_password_hash: key_bytes must be 16..64");
        // A fixed salt may be supplied for tests/migrations; production
        // callers should omit it and get a fresh random salt per hash.
        byte[] salt = Has(opts, "salt")
            ? BytesOf(Get(opts, "salt"))
            : System.Security.Cryptography.RandomNumberGenerator.GetBytes((int)saltBytes);
        if (salt.Length < 8)
            throw new LpcRuntimeException("mmorpg_password_hash: salt too short");
        byte[] hash = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
            password, salt, (int)iterations, Pbkdf2Algo(algo), (int)keyBytes);
        return "$pbkdf2-" + algo + "$i=" + iterations + "$" +
               Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(hash);
    }

    // Parse a stored hash; null when it is not one of ours (plaintext
    // legacy values included), so LPC can drive migration off this.
    static (string Algo, int Iterations, byte[] Salt, byte[] Hash)?
        ParsePasswordHash(string stored)
    {
        if (stored == null) return null;
        var parts = stored.Split('$');
        // ["", "pbkdf2-sha256", "i=100000", salt, hash]
        if (parts.Length != 5 || parts[0].Length != 0 ||
            !parts[1].StartsWith("pbkdf2-") ||
            !parts[2].StartsWith("i=") ||
            !int.TryParse(parts[2][2..], out int iterations) ||
            iterations < 1 || iterations > 10000000)
            return null;
        string algo = parts[1]["pbkdf2-".Length..].ToLowerInvariant();
        if (algo is not ("sha256" or "sha512" or "sha1")) return null;
        try
        {
            byte[] salt = Convert.FromBase64String(parts[3]);
            byte[] hash = Convert.FromBase64String(parts[4]);
            if (salt.Length < 8 || hash.Length < 16 || hash.Length > 64)
                return null;
            return (algo, iterations, salt, hash);
        }
        catch (FormatException) { return null; }
    }

    static int PasswordVerify(LpcValue[] a)
    {
        var parsed = ParsePasswordHash(Values.ToText(a[1]));
        if (parsed == null) return 0;
        var (algo, iterations, salt, expected) = parsed.Value;
        byte[] actual = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
            BytesOf(a[0]), salt, iterations, Pbkdf2Algo(algo), expected.Length);
        return System.Security.Cryptography.CryptographicOperations
            .FixedTimeEquals(actual, expected) ? 1 : 0;
    }

    internal static byte[] BytesOf(LpcValue v) => v switch
    {
        LpcBuffer b => b.Bytes,
        LpcString s => s.Bytes,
        _ => throw new LpcRuntimeException("mmorpg: expected buffer or string"),
    };

    // A* over the grid; 4-dir by default, 8-dir when diag (no corner
    // cutting). Array-indexed scores (no per-cell dictionary) and a bool
    // blocked grid: this is a hot path (mob pathing, worker jobs).
    // Returns the steps after the start cell, or null when unreachable.
    internal static List<(int X, int Y)> FindPath(int w, int h,
        HashSet<long> blocked, int x0, int y0, int x1, int y1, bool diag)
    {
        if (x0 < 0 || y0 < 0 || x0 >= w || y0 >= h ||
            x1 < 0 || y1 < 0 || x1 >= w || y1 >= h) return null;
        var wall = new bool[w * h];
        foreach (var k in blocked)
        {
            int bx = (int)(uint)k, by = (int)(k >> 32);
            if (bx >= 0 && by >= 0 && bx < w && by < h) wall[by * w + bx] = true;
        }
        if (wall[y1 * w + x1]) return null;
        var g = new int[w * h];
        Array.Fill(g, int.MaxValue);
        var came = new int[w * h];
        Array.Fill(came, -1);
        int H(int x, int y) => diag
            ? Math.Max(Math.Abs(x - x1), Math.Abs(y - y1)) * 10
            : (Math.Abs(x - x1) + Math.Abs(y - y1)) * 10;
        var open = new PriorityQueue<int, int>();
        int start = y0 * w + x0, goal = y1 * w + x1;
        g[start] = 0;
        open.Enqueue(start, H(x0, y0));
        ReadOnlySpan<(int dx, int dy, int cost)> dirs = diag
            ? new[] { (1, 0, 10), (-1, 0, 10), (0, 1, 10), (0, -1, 10),
                      (1, 1, 14), (1, -1, 14), (-1, 1, 14), (-1, -1, 14) }
            : new[] { (1, 0, 10), (-1, 0, 10), (0, 1, 10), (0, -1, 10) };
        while (open.Count > 0)
        {
            int cur = open.Dequeue();
            if (cur == goal)
            {
                var rev = new List<(int, int)>();
                for (int c = goal; c != start; c = came[c])
                    rev.Add((c % w, c / w));
                rev.Reverse();
                return rev;
            }
            int x = cur % w, y = cur / w, gc = g[cur];
            foreach (var (dx, dy, cost) in dirs)
            {
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                int nk = ny * w + nx;
                if (wall[nk]) continue;
                if (dx != 0 && dy != 0 && (wall[y * w + nx] || wall[ny * w + x]))
                    continue;
                int ng = gc + cost;
                if (g[nk] <= ng) continue;
                g[nk] = ng;
                came[nk] = cur;
                open.Enqueue(nk, ng + H(nx, ny));
            }
        }
        return null;
    }

    static LpcValue Path(LpcValue[] a)
    {
        var m = GetMap(a[0]);
        int x0 = (int)Values.ToLong(a[1]), y0 = (int)Values.ToLong(a[2]);
        int x1 = (int)Values.ToLong(a[3]), y1 = (int)Values.ToLong(a[4]);
        bool diag = a.Length > 5 && Values.ToLong(a[5]) != 0;
        List<(int X, int Y)> steps;
        lock (Lock) steps = FindPath(m.Width, m.Height, m.Blocked, x0, y0, x1, y1, diag);
        if (steps == null) return LpcValue.Zero;
        return new LpcArray(steps.Select(p => (LpcValue)new LpcArray(
            new LpcValue[] { new LpcInt(p.X), new LpcInt(p.Y) })).ToArray());
    }

    /// <summary>Snapshot a map for off-thread pathfinding (worker jobs):
    /// the blocked set is copied under the lock, the search itself runs
    /// unlocked on the copy.</summary>
    internal static List<(int X, int Y)> PathSnapshot(string map,
        int x0, int y0, int x1, int y1, bool diag)
    {
        int w, h;
        HashSet<long> blocked;
        lock (Lock)
        {
            if (!Maps.TryGetValue(map, out var m))
                throw new LpcRuntimeException("mmorpg: no such map: " + map);
            w = m.Width; h = m.Height;
            blocked = new HashSet<long>(m.Blocked);
        }
        return FindPath(w, h, blocked, x0, y0, x1, y1, diag);
    }

    // ---------- entity behaviors / batch tick ----------
    // mmorpg_entity_behavior(map, id, behavior) registers (or, with 0,
    // clears) a native behavior for an entity already on the map.
    // behavior keys: "mode" wander|path|expire|ai (default wander),
    // "home_x"/"home_y" (default: current pos), "radius" (wander stays
    // within home +/- radius; 0/absent = unbounded), "step" (default 1),
    // "seed" (wander PRNG, default derived from id; same seed + same
    // start = same patrol, on every platform), "ttl_ms" (expire this
    // many ms from now; honoured in every mode), "target_x"/"target_y"/
    // "diag" (path mode; the route is computed natively at registration,
    // registration returns 0 when unreachable), "interval_ms" (minimum
    // ms between advances; 0 = every tick).
    //
    // AI mode is a generic guard/chase state machine; every game flag
    // is LPC configuration: "aggressive" (acquire nearest "target_kind"
    // entity within "sight_range"), "assist" + "group" +
    // "assist_radius" (same-group allies acquire the same target),
    // "target_id" (initial/forced target, e.g. whoever dealt damage),
    // "attack_range" (Chebyshev cells; in range emits "in_range"
    // instead of moving), "leash_radius" (give up + return home past
    // it), "can_move"/"can_attack"/"no_random_walk"/"return_home",
    // "wander_interval_ms" (idle patrol cadence). LPC sets a forced
    // target with mmorpg_entity_behavior_target and reads state with
    // mmorpg_entity_behavior_info; damage, threat tables and rewards
    // stay in LPC -- the driver only moves entities and reports events.
    //
    // mmorpg_entity_tick(map[, options]) advances every due behavior
    // one step in id order and returns the events: mappings with "id",
    // "type" move|expire|arrive|acquire|in_range|lost|returned,
    // "x"/"y" (and "old_x"/"old_y" on move), "target" on AI events,
    // "reason" on lost (gone|leash), "assist" on assist acquires.
    // Expired entities are removed from the map; arrived path behaviors
    // unregister themselves. options: "max_events" (0 = all; the tick
    // stops once that many events fired, later ids wait for the next
    // tick), "now_ms" (override the clock, for tests/simulation).
    static LpcValue EntityBehavior(LpcValue[] a)
    {
        var m = GetMap(a[0]);
        long id = Values.ToLong(a[1]);
        if (a.Length < 3 || a[2] is LpcUndefined ||
            (a[2] is LpcInt z && z.Value == 0))
        {
            lock (Lock) return m.Behaviors.Remove(id) ? new LpcInt(1) : LpcValue.Zero;
        }
        var opts = a[2] as LpcMapping
            ?? throw new LpcRuntimeException("mmorpg_entity_behavior: behavior must be a mapping or 0");
        CheckKeys(opts, "mmorpg_entity_behavior", "mode", "home_x", "home_y",
            "radius", "step", "seed", "ttl_ms", "target_x", "target_y", "diag",
            "interval_ms", "target_id", "target_kind", "sight_range",
            "attack_range", "leash_radius", "assist_radius", "group",
            "aggressive", "assist", "can_move", "can_attack",
            "no_random_walk", "return_home", "wander_interval_ms");
        string mode = GetStr(opts, "mode", "wander", "mmorpg_entity_behavior");
        if (mode != "wander" && mode != "path" && mode != "expire" && mode != "ai")
            throw new LpcRuntimeException("mmorpg_entity_behavior: unknown mode " + mode);
        lock (Lock)
        {
            if (!m.Entities.TryGetValue(id, out var e)) return LpcValue.Zero;
            var b = new Behavior
            {
                Mode = mode,
                HomeX = (int)GetInt(opts, "home_x", e.X, "mmorpg_entity_behavior"),
                HomeY = (int)GetInt(opts, "home_y", e.Y, "mmorpg_entity_behavior"),
                Radius = (int)GetInt(opts, "radius", 0, "mmorpg_entity_behavior"),
                Step = (int)GetInt(opts, "step", 1, "mmorpg_entity_behavior"),
                IntervalMs = GetInt(opts, "interval_ms", 0, "mmorpg_entity_behavior"),
                TargetId = GetInt(opts, "target_id", 0, "mmorpg_entity_behavior"),
                TargetKind = GetInt(opts, "target_kind", 1, "mmorpg_entity_behavior"),
                SightRange = (int)GetInt(opts, "sight_range", 10, "mmorpg_entity_behavior"),
                AttackRange = (int)GetInt(opts, "attack_range", 1, "mmorpg_entity_behavior"),
                LeashRadius = (int)GetInt(opts, "leash_radius", 24, "mmorpg_entity_behavior"),
                AssistRadius = (int)GetInt(opts, "assist_radius", 8, "mmorpg_entity_behavior"),
                Group = GetInt(opts, "group", 0, "mmorpg_entity_behavior"),
                Aggressive = GetInt(opts, "aggressive", 0, "mmorpg_entity_behavior") != 0,
                Assist = GetInt(opts, "assist", 0, "mmorpg_entity_behavior") != 0,
                CanMove = GetInt(opts, "can_move", 1, "mmorpg_entity_behavior") != 0,
                CanAttack = GetInt(opts, "can_attack", 1, "mmorpg_entity_behavior") != 0,
                NoRandomWalk = GetInt(opts, "no_random_walk", 0, "mmorpg_entity_behavior") != 0,
                ReturnHome = GetInt(opts, "return_home", 1, "mmorpg_entity_behavior") != 0,
                WanderIntervalMs = GetInt(opts, "wander_interval_ms", 2000, "mmorpg_entity_behavior"),
            };
            if (b.Radius < 0 || b.Step <= 0 || b.IntervalMs < 0 ||
                b.SightRange < 0 || b.AttackRange < 0 || b.LeashRadius < 0 ||
                b.AssistRadius < 0 || b.WanderIntervalMs < 0)
                throw new LpcRuntimeException("mmorpg_entity_behavior: negative range/interval or step <= 0");
            long seed = GetInt(opts, "seed", 0, "mmorpg_entity_behavior");
            b.Rng = seed != 0 ? (ulong)seed
                : (ulong)(id * 2654435761L + 0x9E3779B9L) | 1UL;
            long ttl = GetInt(opts, "ttl_ms", 0, "mmorpg_entity_behavior");
            if (ttl < 0)
                throw new LpcRuntimeException("mmorpg_entity_behavior: ttl_ms must be >= 0");
            if (mode == "expire" && ttl <= 0)
                throw new LpcRuntimeException("mmorpg_entity_behavior: expire mode needs ttl_ms > 0");
            if (ttl > 0) b.ExpireAtMs = NowMs() + ttl;
            if (mode == "path")
            {
                if (!Has(opts, "target_x") || !Has(opts, "target_y"))
                    throw new LpcRuntimeException("mmorpg_entity_behavior: path mode needs target_x/target_y");
                b.Path = FindPath(m.Width, m.Height, m.Blocked, e.X, e.Y,
                    (int)GetInt(opts, "target_x", 0, "mmorpg_entity_behavior"),
                    (int)GetInt(opts, "target_y", 0, "mmorpg_entity_behavior"),
                    GetInt(opts, "diag", 0, "mmorpg_entity_behavior") != 0);
                if (b.Path == null) return LpcValue.Zero;
            }
            m.Behaviors[id] = b;
            return new LpcInt(1);
        }
    }

    static ulong NextRand(Behavior b)
    {
        ulong x = b.Rng;
        x ^= x >> 12; x ^= x << 25; x ^= x >> 27;
        b.Rng = x;
        return x * 2685821657736338717UL; // xorshift64*
    }

    static int Chebyshev(int x0, int y0, int x1, int y1) =>
        Math.Max(Math.Abs(x0 - x1), Math.Abs(y0 - y1));

    // One greedy step toward (tx,ty) that stays in bounds and off
    // blocked cells; when every greedy cell is blocked, fall back to
    // the first A* step. Returns false when no step exists.
    static bool StepToward(MapState m, int x, int y, int tx, int ty,
                           out int nx, out int ny)
    {
        nx = x; ny = y;
        int best = Chebyshev(x, y, tx, ty);
        for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            int cx = x + dx, cy = y + dy;
            if (!InBounds(m, cx, cy) ||
                m.Blocked.Contains(MapState.PosKey(cx, cy))) continue;
            int d = Chebyshev(cx, cy, tx, ty);
            if (d < best) { best = d; nx = cx; ny = cy; }
        }
        if (nx != x || ny != y) return true;
        var path = FindPath(m.Width, m.Height, m.Blocked, x, y, tx, ty, true);
        if (path == null || path.Count == 0) return false;
        (nx, ny) = path[0];
        return true;
    }

    static LpcValue EntityTick(LpcValue[] a)
    {
        var m = GetMap(a[0]);
        var opts = OptMap(a, 1, "mmorpg_entity_tick");
        CheckKeys(opts, "mmorpg_entity_tick", "max_events", "now_ms");
        long maxEvents = GetInt(opts, "max_events", 0, "mmorpg_entity_tick");
        long now = Has(opts, "now_ms")
            ? GetInt(opts, "now_ms", 0, "mmorpg_entity_tick") : NowMs();
        var events = new List<LpcValue>();
        lock (Lock)
        {
            foreach (var id in m.Behaviors.Keys.OrderBy(x => x).ToArray())
            {
                if (maxEvents > 0 && events.Count >= maxEvents) break;
                if (!m.Behaviors.TryGetValue(id, out var b)) continue;
                if (!m.Entities.TryGetValue(id, out var e))
                {
                    m.Behaviors.Remove(id);
                    continue;
                }
                int startX = e.X, startY = e.Y;
                LpcMapping Event(string type, int x, int y)
                {
                    var ev = new LpcMapping();
                    ev[KId] = new LpcInt(id);
                    ev[KType] = new LpcString(type);
                    ev[KX] = new LpcInt(x);
                    ev[KY] = new LpcInt(y);
                    ev[KOldX] = new LpcInt(startX);
                    ev[KOldY] = new LpcInt(startY);
                    return ev;
                }
                void MoveTo(int nx, int ny)
                {
                    if (m.CellKey(e.X, e.Y) != m.CellKey(nx, ny))
                    {
                        GridRemove(m, id, e.X, e.Y);
                        GridAdd(m, id, nx, ny);
                    }
                    m.Entities[id] = (nx, ny, e.Kind);
                    e = m.Entities[id];
                }
                if (b.ExpireAtMs > 0 && now >= b.ExpireAtMs)
                {
                    GridRemove(m, id, e.X, e.Y);
                    m.Entities.Remove(id);
                    m.Behaviors.Remove(id);
                    events.Add(Event("expire", e.X, e.Y));
                    continue;
                }
                if (b.IntervalMs > 0 && now < b.NextDueMs) continue;
                if (b.IntervalMs > 0) b.NextDueMs = now + b.IntervalMs;

                if (b.Mode == "ai")
                {
                    // Returning home after losing a target.
                    if (b.Returning)
                    {
                        if (e.X == b.HomeX && e.Y == b.HomeY)
                        {
                            b.Returning = false;
                            events.Add(Event("returned", e.X, e.Y));
                            continue;
                        }
                        if (b.CanMove)
                            for (int s = 0; s < b.Step; s++)
                            {
                                if (!StepToward(m, e.X, e.Y, b.HomeX, b.HomeY,
                                                out int rx, out int ry)) break;
                                MoveTo(rx, ry);
                                if (e.X == b.HomeX && e.Y == b.HomeY) break;
                            }
                        var rev = Event(
                            e.X == b.HomeX && e.Y == b.HomeY ? "returned" : "move",
                            e.X, e.Y);
                        if (e.X == b.HomeX && e.Y == b.HomeY) b.Returning = false;
                        events.Add(rev);
                        continue;
                    }
                    // Acquire: nearest target-kind entity in sight.
                    if (b.TargetId == 0 && b.Aggressive && b.CanAttack)
                    {
                        long bestId = 0;
                        int bestDist = int.MaxValue;
                        foreach (var cand in InRange(m, e.X, e.Y,
                                                     b.SightRange,
                                                     b.TargetKind, true))
                        {
                            if (cand == id) continue;
                            var ce = m.Entities[cand];
                            int d = Chebyshev(e.X, e.Y, ce.X, ce.Y);
                            if (d < bestDist) { bestDist = d; bestId = cand; }
                        }
                        if (bestId != 0)
                        {
                            b.TargetId = bestId;
                            var acq = Event("acquire", e.X, e.Y);
                            acq[KTarget] = new LpcInt(bestId);
                            events.Add(acq);
                            // Assist: same-group allies in radius join in.
                            if (b.Group != 0)
                                foreach (var (allyId, ally) in m.Behaviors)
                                {
                                    if (allyId == id || ally.Mode != "ai" ||
                                        !ally.Assist || ally.Group != b.Group ||
                                        ally.TargetId != 0 || ally.Returning)
                                        continue;
                                    if (!m.Entities.TryGetValue(allyId, out var ae))
                                        continue;
                                    if (Chebyshev(e.X, e.Y, ae.X, ae.Y) >
                                        b.AssistRadius) continue;
                                    ally.TargetId = bestId;
                                    var aev = new LpcMapping();
                                    aev[KId] = new LpcInt(allyId);
                                    aev[KType] = new LpcString("acquire");
                                    aev[KX] = new LpcInt(ae.X);
                                    aev[KY] = new LpcInt(ae.Y);
                                    aev[KOldX] = new LpcInt(ae.X);
                                    aev[KOldY] = new LpcInt(ae.Y);
                                    aev[KTarget] = new LpcInt(bestId);
                                    aev[KAssist] = new LpcInt(1);
                                    events.Add(aev);
                                }
                        }
                    }
                    if (b.TargetId != 0)
                    {
                        long target = b.TargetId;
                        if (!m.Entities.TryGetValue(target, out var te))
                        {
                            b.TargetId = 0;
                            if (b.ReturnHome) b.Returning = true;
                            var lost = Event("lost", e.X, e.Y);
                            lost[KTarget] = new LpcInt(target);
                            lost[KReason] = new LpcString("gone");
                            events.Add(lost);
                            continue;
                        }
                        int dist = Chebyshev(e.X, e.Y, te.X, te.Y);
                        int homeDist = Chebyshev(e.X, e.Y, b.HomeX, b.HomeY);
                        if ((b.LeashRadius > 0 && homeDist > b.LeashRadius) ||
                            dist > Math.Max(b.SightRange, b.LeashRadius))
                        {
                            b.TargetId = 0;
                            if (b.ReturnHome) b.Returning = true;
                            var lost = Event("lost", e.X, e.Y);
                            lost[KTarget] = new LpcInt(target);
                            lost[KReason] = new LpcString("leash");
                            events.Add(lost);
                            continue;
                        }
                        if (dist <= b.AttackRange)
                        {
                            if (b.CanAttack)
                            {
                                var inRange = Event("in_range", e.X, e.Y);
                                inRange[KTarget] = new LpcInt(target);
                                events.Add(inRange);
                            }
                            continue;
                        }
                        if (!b.CanMove) continue;
                        int ox = e.X, oy = e.Y;
                        for (int s = 0; s < b.Step; s++)
                        {
                            if (Chebyshev(e.X, e.Y, te.X, te.Y) <=
                                b.AttackRange) break;
                            if (!StepToward(m, e.X, e.Y, te.X, te.Y,
                                            out int cx, out int cy)) break;
                            MoveTo(cx, cy);
                        }
                        if (e.X != ox || e.Y != oy)
                        {
                            var mv = Event("move", e.X, e.Y);
                            mv[KOldX] = new LpcInt(ox);
                            mv[KOldY] = new LpcInt(oy);
                            mv[KTarget] = new LpcInt(target);
                            events.Add(mv);
                        }
                        continue;
                    }
                    // Idle: patrol like wander, on its own cadence.
                    if (!b.CanMove || b.NoRandomWalk) continue;
                    if (now < b.NextWanderMs) continue;
                    b.NextWanderMs = now + b.WanderIntervalMs;
                    {
                        int span = 2 * b.Step + 1;
                        int nx = e.X + (int)(NextRand(b) % (ulong)span) - b.Step;
                        int ny = e.Y + (int)(NextRand(b) % (ulong)span) - b.Step;
                        if (b.Radius > 0 &&
                            (Math.Abs(nx - b.HomeX) > b.Radius ||
                             Math.Abs(ny - b.HomeY) > b.Radius))
                            continue;
                        if (!InBounds(m, nx, ny) ||
                            m.Blocked.Contains(MapState.PosKey(nx, ny)) ||
                            (nx == e.X && ny == e.Y))
                            continue;
                        int ox = e.X, oy = e.Y;
                        MoveTo(nx, ny);
                        var mv = Event("move", nx, ny);
                        mv[KOldX] = new LpcInt(ox);
                        mv[KOldY] = new LpcInt(oy);
                        events.Add(mv);
                    }
                    continue;
                }

                int px = e.X, py = e.Y;
                bool arrive = false;
                if (b.Mode == "wander")
                {
                    int span = 2 * b.Step + 1;
                    px = e.X + (int)(NextRand(b) % (ulong)span) - b.Step;
                    py = e.Y + (int)(NextRand(b) % (ulong)span) - b.Step;
                    if (b.Radius > 0 &&
                        (Math.Abs(px - b.HomeX) > b.Radius ||
                         Math.Abs(py - b.HomeY) > b.Radius))
                        continue;
                }
                else if (b.Mode == "path")
                {
                    if (b.PathIndex >= b.Path.Count)
                    {
                        m.Behaviors.Remove(id);
                        events.Add(Event("arrive", e.X, e.Y));
                        continue;
                    }
                    (px, py) = b.Path[b.PathIndex++];
                    arrive = b.PathIndex >= b.Path.Count;
                }
                else continue; // expire-only, not due yet
                if (!InBounds(m, px, py) ||
                    m.Blocked.Contains(MapState.PosKey(px, py)))
                    continue;
                if (px == e.X && py == e.Y && !arrive) continue;
                MoveTo(px, py);
                events.Add(Event(arrive ? "arrive" : "move", px, py));
                if (arrive) m.Behaviors.Remove(id);
            }
        }
        return new LpcArray(events.ToArray());
    }

    // Format: optional endian prefix '<' (default) or '>', then codes
    // b B h H i I q Q (1/1/2/2/4/4/8/8 bytes), z (NUL-terminated string),
    // x (pad byte, pack only). Unsigned values return as LPC int (int64).
    static int CodeSize(char c) => c switch
    {
        'b' or 'B' or 'x' => 1, 'h' or 'H' => 2, 'i' or 'I' => 4, 'q' or 'Q' => 8,
        _ => throw new LpcRuntimeException("mmorpg_pack: bad format code " + c),
    };

    static LpcValue Pack(LpcValue[] a)
    {
        string fmt = Values.ToText(a[0]);
        bool big = fmt.StartsWith(">");
        if (fmt.StartsWith("<") || big) fmt = fmt[1..];
        var outB = new List<byte>();
        int arg = 1;
        foreach (char c in fmt)
        {
            if (c == 'x') { outB.Add(0); continue; }
            if (arg >= a.Length) throw new LpcRuntimeException("mmorpg_pack: not enough arguments");
            if (c == 'z')
            {
                outB.AddRange(BytesOf(a[arg++]));
                outB.Add(0);
                continue;
            }
            ulong v = (ulong)Values.ToLong(a[arg++]);
            int size = CodeSize(c);
            for (int k = 0; k < size; k++)
                outB.Add((byte)(v >> (8 * (big ? size - 1 - k : k))));
        }
        return new LpcBuffer(outB.ToArray());
    }

    static LpcValue Unpack(LpcValue[] a)
    {
        string fmt = Values.ToText(a[0]);
        bool big = fmt.StartsWith(">");
        if (fmt.StartsWith("<") || big) fmt = fmt[1..];
        var data = BytesOf(a[1]);
        int pos = a.Length > 2 ? (int)Values.ToLong(a[2]) : 0;
        var vals = new List<LpcValue>();
        foreach (char c in fmt)
        {
            if (c == 'x') { pos++; continue; }
            if (c == 'z')
            {
                int end = Array.IndexOf(data, (byte)0, pos);
                if (end < 0) throw new LpcRuntimeException("mmorpg_unpack: unterminated string");
                vals.Add(new LpcString(data[pos..end]));
                pos = end + 1;
                continue;
            }
            int size = CodeSize(c);
            if (pos + size > data.Length) throw new LpcRuntimeException("mmorpg_unpack: buffer too short");
            ulong v = 0;
            for (int k = 0; k < size; k++)
                v |= (ulong)data[pos + k] << (8 * (big ? size - 1 - k : k));
            pos += size;
            long sv = c switch
            {
                'b' => (sbyte)v, 'h' => (short)v, 'i' => (int)v,
                _ => (long)v,
            };
            vals.Add(new LpcInt(sv));
        }
        return new LpcArray(vals.ToArray());
    }

    // ---------- generic mapping-option helpers ----------
    // A missing key (undefined) falls back to the default; a present key of
    // the wrong type is an error naming the key. Unknown keys in option /
    // formula mappings are errors too, so LPC typos fail loudly instead of
    // silently using defaults.
    internal static LpcValue Get(LpcMapping m, string key) =>
        m == null ? LpcUndefined.Instance : m[new LpcString(key)];
    internal static bool Has(LpcMapping m, string key) => Get(m, key) is not LpcUndefined;
    internal static long GetInt(LpcMapping m, string key, long dflt, string what)
    {
        if (!Has(m, key)) return dflt;
        try { return Values.ToLong(Get(m, key)); }
        catch (LpcRuntimeException) { throw new LpcRuntimeException(what + ": \"" + key + "\" must be a number"); }
    }
    static double GetDouble(LpcMapping m, string key, double dflt, string what)
    {
        if (!Has(m, key)) return dflt;
        double v;
        try { v = Values.ToDouble(Get(m, key)); }
        catch (LpcRuntimeException) { throw new LpcRuntimeException(what + ": \"" + key + "\" must be a number"); }
        if (double.IsNaN(v) || double.IsInfinity(v))
            throw new LpcRuntimeException(what + ": \"" + key + "\" must be finite");
        return v;
    }
    internal static string GetStr(LpcMapping m, string key, string dflt, string what)
    {
        if (!Has(m, key)) return dflt;
        if (Get(m, key) is not LpcString)
            throw new LpcRuntimeException(what + ": \"" + key + "\" must be a string");
        return Values.ToText(Get(m, key));
    }
    internal static LpcMapping OptMap(LpcValue[] a, int idx, string what)
    {
        if (a.Length <= idx || a[idx] is LpcUndefined || (a[idx] is LpcInt z && z.Value == 0))
            return null;
        return a[idx] as LpcMapping
            ?? throw new LpcRuntimeException(what + ": options must be a mapping");
    }
    internal static void CheckKeys(LpcMapping m, string what, params string[] allowed)
    {
        if (m == null) return;
        foreach (var k in m.Keys())
        {
            string name = k is LpcString ? Values.ToText(k) : null;
            if (name == null || !allowed.Contains(name))
                throw new LpcRuntimeException(what + ": unknown option \"" + Values.ToText(k) + "\"");
        }
    }

    // ---------- map loading ----------
    // mmorpg_map_load(name, data[, options]) -> ([ width, height, blocked, entities ])
    // Creates the map, or replaces it wholesale: entities are cleared unless
    // options["keep_entities"] is nonzero (survivors must fit the new bounds).
    // options["cell"] sets the spatial grid cell size (default: the replaced
    // map's cell, else 16). Format is options["format"]
    // ("text"/"binary"/"grid") or auto-detected: data starting with the
    // "MMAP" magic is binary, else text. "grid" is never auto-detected.
    //   text:   one row per line ('\n', optional '\r'); width = longest row,
    //           short rows are padded walkable; trailing empty lines ignored.
    //           Cells whose byte is in options["blocked_chars"] (default "#~")
    //           are blocked; every other byte ('.', ' ', ...) is walkable.
    //   binary: "MMAP" + u16le width + u16le height + width*height bytes,
    //           row-major, exactly (truncation/trailing bytes are errors).
    //           Nonzero bytes are blocked, or only the byte values listed in
    //           options["blocked_values"] (array of ints 0..255) when given.
    //   grid:   generic binary cell map (see ResourceEfuns.ParseGrid):
    //           header_bytes/width_offset/height_offset/dim_type/
    //           cell_bytes/type_offset/blocked_values (default ({1}))/
    //           flip_y describe the layout, so GAT-like formats are pure
    //           LPC configuration. mmorpg_parse_grid exposes the same
    //           parse without building a map.
    // Format errors throw; a failed load leaves any existing map untouched.
    static LpcValue MapLoad(LpcValue[] a)
    {
        string name = Values.ToText(a[0]);
        var data = BytesOf(a[1]);
        var opts = OptMap(a, 2, "mmorpg_map_load");
        CheckKeys(opts, "mmorpg_map_load",
            new[] { "format", "blocked_chars", "cell", "keep_entities" }
                .Concat(ResourceEfuns.GridOptionKeys).ToArray());
        string format = GetStr(opts, "format", null, "mmorpg_map_load")?.ToLowerInvariant();
        if (format != null && format != "text" && format != "binary" && format != "grid")
            throw new LpcRuntimeException("mmorpg_map_load: unknown format \"" + format + "\"");
        bool grid = format == "grid";
        bool binary = format == "binary" ||
            (format == null && data.Length >= 4 &&
             data[0] == 'M' && data[1] == 'M' && data[2] == 'A' && data[3] == 'P');
        if ((binary || grid) && Has(opts, "blocked_chars"))
            throw new LpcRuntimeException("mmorpg_map_load: \"blocked_chars\" is text-only");
        if (!binary && !grid && Has(opts, "blocked_values"))
            throw new LpcRuntimeException("mmorpg_map_load: \"blocked_values\" is binary/grid-only");
        if (!grid)
            foreach (string key in ResourceEfuns.GridOptionKeys)
                if (key != "blocked_values" && Has(opts, key))
                    throw new LpcRuntimeException("mmorpg_map_load: \"" + key +
                        "\" needs format \"grid\"");
        long cellOpt = GetInt(opts, "cell", 0, "mmorpg_map_load");
        if (Has(opts, "cell") && cellOpt <= 0)
            throw new LpcRuntimeException("mmorpg_map_load: \"cell\" must be positive");
        bool keep = GetInt(opts, "keep_entities", 0, "mmorpg_map_load") != 0;

        (int w, int h, HashSet<long> blocked) parsed;
        if (grid)
        {
            var g = ResourceEfuns.ParseGrid(data, opts, "mmorpg_map_load");
            parsed = (g.Width, g.Height, g.Blocked);
        }
        else
            parsed = binary ? ParseBinaryMap(data, opts) : ParseTextMap(data, opts);
        var (w, h, blocked) = parsed;
        lock (Lock)
        {
            Maps.TryGetValue(name, out var old);
            var m = new MapState
            {
                Width = w,
                Height = h,
                Cell = Has(opts, "cell") ? (int)cellOpt : old?.Cell ?? 16,
                Blocked = blocked,
            };
            if (keep && old != null)
                foreach (var (id, e) in old.Entities)
                    if (InBounds(m, e.X, e.Y))
                    {
                        m.Entities[id] = e;
                        GridAdd(m, id, e.X, e.Y);
                    }
            Maps[name] = m;
            return MapInfo(m);
        }
    }

    static LpcMapping MapInfo(MapState m)
    {
        var info = new LpcMapping();
        info[new LpcString("width")] = new LpcInt(m.Width);
        info[new LpcString("height")] = new LpcInt(m.Height);
        info[new LpcString("blocked")] = new LpcInt(m.Blocked.Count);
        info[new LpcString("entities")] = new LpcInt(m.Entities.Count);
        info[new LpcString("cell")] = new LpcInt(m.Cell);
        return info;
    }

    static (int, int, HashSet<long>) ParseTextMap(byte[] data, LpcMapping opts)
    {
        var blockedBytes = new HashSet<byte>(
            Has(opts, "blocked_chars") ? BytesOf(Get(opts, "blocked_chars")) : "#~"u8.ToArray());
        var rows = new List<(int Start, int Len)>();
        int start = 0;
        for (int k = 0; k <= data.Length; k++)
        {
            if (k < data.Length && data[k] != '\n') continue;
            int len = k - start;
            if (len > 0 && data[start + len - 1] == '\r') len--;
            rows.Add((start, len));
            start = k + 1;
        }
        while (rows.Count > 0 && rows[^1].Len == 0) rows.RemoveAt(rows.Count - 1);
        if (rows.Count == 0)
            throw new LpcRuntimeException("mmorpg_map_load: empty text map");
        int w = rows.Max(r => r.Len), h = rows.Count;
        if (w == 0)
            throw new LpcRuntimeException("mmorpg_map_load: empty text map");
        var blocked = new HashSet<long>();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < rows[y].Len; x++)
                if (blockedBytes.Contains(data[rows[y].Start + x]))
                    blocked.Add(MapState.PosKey(x, y));
        return (w, h, blocked);
    }

    static (int, int, HashSet<long>) ParseBinaryMap(byte[] data, LpcMapping opts)
    {
        if (data.Length < 8 || data[0] != 'M' || data[1] != 'M' || data[2] != 'A' || data[3] != 'P')
            throw new LpcRuntimeException("mmorpg_map_load: bad binary header (want \"MMAP\" + u16le width + u16le height)");
        int w = data[4] | (data[5] << 8), h = data[6] | (data[7] << 8);
        if (w == 0 || h == 0)
            throw new LpcRuntimeException("mmorpg_map_load: binary map has zero dimension");
        long need = 8L + (long)w * h;
        if (data.Length != need)
            throw new LpcRuntimeException("mmorpg_map_load: binary map size mismatch (want " +
                need + " bytes, got " + data.Length + ")");
        HashSet<int> blockedValues = null;
        if (Has(opts, "blocked_values"))
        {
            if (Get(opts, "blocked_values") is not LpcArray arr)
                throw new LpcRuntimeException("mmorpg_map_load: \"blocked_values\" must be an array");
            blockedValues = new HashSet<int>();
            foreach (var v in arr.Items)
            {
                long n;
                try { n = Values.ToLong(v); }
                catch (LpcRuntimeException) { throw new LpcRuntimeException("mmorpg_map_load: \"blocked_values\" must hold ints 0..255"); }
                if (n < 0 || n > 255)
                    throw new LpcRuntimeException("mmorpg_map_load: \"blocked_values\" must hold ints 0..255");
                blockedValues.Add((int)n);
            }
        }
        var blocked = new HashSet<long>();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int v = data[8 + y * w + x];
                if (blockedValues != null ? blockedValues.Contains(v) : v != 0)
                    blocked.Add(MapState.PosKey(x, y));
            }
        return (w, h, blocked);
    }

    // ---------- combat batch ----------
    // mmorpg_combat_batch(attacks[, formula]) -> array of result mappings.
    // Each attack is a mapping; recognised keys: "attacker" / "target" (any
    // value, echoed back; target identity groups sequential hp), "atk" and
    // "def" (numbers, default 0), "hp" (target hp, read only the first time
    // a target appears in the batch, default 0). Extra keys are ignored, so
    // LPC may carry its own metadata in the same mapping.
    // formula keys (all optional): "base" 0, "atk_factor" 1.0,
    // "def_factor" 1.0, "variance_pct" 0 (damage scaled by a uniform random
    // factor in [1-pct/100, 1+pct/100]), "crit_chance" 0 (percent, 0..100),
    // "crit_factor" 1.5, "min_damage" 1, "max_damage" 0 = no cap,
    // "seed" 1. Per attack, in order:
    //   raw = (base + atk*atk_factor - def*def_factor) * variance * crit
    //   damage = clamp(round-half-away-from-zero(raw), min_damage, max_damage)
    // Randomness is a local xorshift64* PRNG seeded from "seed" (0 remaps to
    // a fixed nonzero constant): the same seed and inputs always produce the
    // same results, on every platform. Each attack draws exactly two values
    // (variance, then crit) even when those parameters are 0, so toggling a
    // parameter does not reshuffle later attacks' rolls.
    // Results, in input order: ([ "attacker":, "target":, "damage":,
    // "crit": 0/1, "target_hp_after": clamped at 0, "dead": 0/1 ]).
    // Attacks on an already-dead target still settle (hp stays 0).
    static LpcValue CombatBatch(LpcValue[] a)
    {
        if (a[0] is not LpcArray attacks)
            throw new LpcRuntimeException("mmorpg_combat_batch: attacks must be an array of mappings");
        var f = OptMap(a, 1, "mmorpg_combat_batch");
        CheckKeys(f, "mmorpg_combat_batch", "base", "atk_factor", "def_factor",
            "variance_pct", "crit_chance", "crit_factor", "min_damage", "max_damage", "seed");
        double baseD = GetDouble(f, "base", 0, "mmorpg_combat_batch");
        double atkF = GetDouble(f, "atk_factor", 1.0, "mmorpg_combat_batch");
        double defF = GetDouble(f, "def_factor", 1.0, "mmorpg_combat_batch");
        double varPct = GetDouble(f, "variance_pct", 0, "mmorpg_combat_batch");
        double critChance = GetDouble(f, "crit_chance", 0, "mmorpg_combat_batch");
        double critF = GetDouble(f, "crit_factor", 1.5, "mmorpg_combat_batch");
        long minD = GetInt(f, "min_damage", 1, "mmorpg_combat_batch");
        long maxD = GetInt(f, "max_damage", 0, "mmorpg_combat_batch");
        long seed = GetInt(f, "seed", 1, "mmorpg_combat_batch");
        if (varPct < 0)
            throw new LpcRuntimeException("mmorpg_combat_batch: \"variance_pct\" must be >= 0");
        if (critChance < 0 || critChance > 100)
            throw new LpcRuntimeException("mmorpg_combat_batch: \"crit_chance\" must be 0..100 (percent)");
        if (critF < 0)
            throw new LpcRuntimeException("mmorpg_combat_batch: \"crit_factor\" must be >= 0");
        if (minD < 0)
            throw new LpcRuntimeException("mmorpg_combat_batch: \"min_damage\" must be >= 0");
        if (maxD < 0 || (maxD > 0 && maxD < minD))
            throw new LpcRuntimeException("mmorpg_combat_batch: \"max_damage\" must be 0 (no cap) or >= min_damage");

        ulong state = (ulong)seed;
        if (state == 0) state = 0x9E3779B97F4A7C15UL;
        double Rand01()
        {
            state ^= state >> 12;
            state ^= state << 25;
            state ^= state >> 27;
            ulong v = state * 2685821657736338717UL; // xorshift64*
            return (v >> 11) * (1.0 / 9007199254740992.0);
        }

        var hpByTarget = new Dictionary<LpcValue, long>(ValueComparer.Instance);
        var results = new LpcValue[attacks.Length];
        for (int idx = 0; idx < attacks.Length; idx++)
        {
            if (attacks.Items[idx] is not LpcMapping atk)
                throw new LpcRuntimeException("mmorpg_combat_batch: attack " + idx + " must be a mapping");
            var attacker = Has(atk, "attacker") ? Get(atk, "attacker") : LpcValue.Zero;
            var target = Has(atk, "target") ? Get(atk, "target") : LpcValue.Zero;
            double atkV = GetDouble(atk, "atk", 0, "mmorpg_combat_batch");
            double defV = GetDouble(atk, "def", 0, "mmorpg_combat_batch");
            if (!hpByTarget.TryGetValue(target, out long hp))
                hp = GetInt(atk, "hp", 0, "mmorpg_combat_batch");
            double uVar = Rand01(), uCrit = Rand01();
            bool crit = uCrit * 100.0 < critChance;
            double raw = (baseD + atkV * atkF - defV * defF)
                * (1.0 + (2.0 * uVar - 1.0) * varPct / 100.0)
                * (crit ? critF : 1.0);
            double dmgD = Math.Round(raw, MidpointRounding.AwayFromZero);
            if (dmgD < minD) dmgD = minD;
            if (maxD > 0 && dmgD > maxD) dmgD = maxD;
            if (dmgD > long.MaxValue / 2) dmgD = long.MaxValue / 2;
            long damage = (long)dmgD;
            long hpAfter = hp > damage ? hp - damage : 0;
            hpByTarget[target] = hpAfter;
            var r = new LpcMapping();
            r[KAttacker] = attacker;
            r[KTarget] = target;
            r[KDamage] = new LpcInt(damage);
            r[KCrit] = new LpcInt(crit ? 1 : 0);
            r[KHpAfter] = new LpcInt(hpAfter);
            r[KDead] = new LpcInt(hpAfter <= 0 ? 1 : 0);
            results[idx] = r;
        }
        return new LpcArray(results);
    }

    // ---------- ticks ----------
    // Named periodic callbacks, driven by the driver event loop (one
    // TickPoll per iteration, next to TransportEfuns.Poll) rather than a
    // driver thread: the driver stays single-threaded and deterministic.
    // Precision is one event-loop iteration (the server loop sleeps
    // ~10ms when idle, so tick jitter is ~10-20ms plus callback time;
    // intervals below ~50ms are not meaningful). Budget: each callback
    // runs with a fresh eval-cost allowance, due ticks fire in due-time
    // order, and missed intervals are skipped, never replayed -- a slow
    // callback delays later ticks in the same iteration but cannot make
    // the loop burst to catch up. LPC may still call mmorpg_tick_poll()
    // explicitly (tests, custom loops); it is the same code path.
    //   mmorpg_tick_register(name, interval_ms, object, function[, delay_ms])
    //   mmorpg_tick_register(name, interval_ms, function_pointer[, delay_ms])
    // Re-registering a name replaces it (count resets). delay_ms defaults to
    // interval_ms; 0 makes the tick due at the next poll. The callback is
    // called as function(name, count) with count starting at 1 (bound args of
    // a function pointer come first). A tick whose handler is destructed or
    // whose function no longer exists is removed silently at poll time.
    // Polling fires each due tick at most once: missed intervals are skipped,
    // never replayed as a burst. Callbacks may register/unregister ticks
    // (including themselves); a re-entrant mmorpg_tick_poll() returns 0.
    sealed class Tick
    {
        public string Name;
        public long IntervalMs;
        public LpcObjectInstance Handler;
        public string Function;          // name form
        public LpcFunction FunctionValue; // pointer form, when non-null
        public long NextDueMs;
        public long Count;
    }
    static readonly Dictionary<string, Tick> Ticks = new(StringComparer.Ordinal);
    static bool _tickPolling;
    static long NowMs() => Environment.TickCount64;

    static LpcValue TickRegister(Interpreter i, LpcValue[] a)
    {
        string name = Values.ToText(a[0]);
        if (name.Length == 0)
            throw new LpcRuntimeException("mmorpg_tick_register: empty name");
        long interval = Values.ToLong(a[1]);
        if (interval <= 0)
            throw new LpcRuntimeException("mmorpg_tick_register: interval_ms must be positive");
        var tick = new Tick { Name = name, IntervalMs = interval };
        int delayIdx;
        if (a[2] is LpcFunction fn)
        {
            tick.FunctionValue = fn;
            tick.Handler = i.Objects.ObjectFromValue(fn.Target)
                ?? throw new LpcRuntimeException("mmorpg_tick_register: function target is gone");
            delayIdx = 3;
        }
        else
        {
            tick.Handler = i.Objects.ObjectFromValue(a[2])
                ?? throw new LpcRuntimeException("mmorpg_tick_register: handler must be an object");
            if (a.Length > 3 && a[3] is LpcFunction fn2)
            {
                tick.FunctionValue = fn2;
                var target = i.Objects.ObjectFromValue(fn2.Target);
                if (target != null) tick.Handler = target;
            }
            else if (a.Length > 3 && a[3] is LpcString)
                tick.Function = Values.ToText(a[3]);
            else
                throw new LpcRuntimeException("mmorpg_tick_register: function must be a string or function pointer");
            delayIdx = 4;
        }
        long delay = a.Length > delayIdx ? Values.ToLong(a[delayIdx]) : interval;
        if (delay < 0)
            throw new LpcRuntimeException("mmorpg_tick_register: delay_ms must be >= 0");
        tick.NextDueMs = NowMs() + delay;
        lock (Lock) Ticks[name] = tick;
        return new LpcInt(1);
    }

    /// <summary>Fire every due tick once; returns how many fired. Called by
    /// mmorpg_tick_poll(); the event loop may call it directly in future.</summary>
    public static int TickPoll(Interpreter i)
    {
        if (_tickPolling) return 0;
        long now = NowMs();
        Tick[] due;
        lock (Lock)
            due = Ticks.Values.Where(x => now >= x.NextDueMs)
                .OrderBy(x => x.NextDueMs).ThenBy(x => x.Name, StringComparer.Ordinal)
                .ToArray();
        int fired = 0;
        _tickPolling = true;
        try
        {
            foreach (var tick in due)
            {
                lock (Lock)
                {
                    if (!Ticks.TryGetValue(tick.Name, out var cur) || cur != tick)
                        continue; // unregistered or replaced by an earlier callback
                }
                bool alive = !tick.Handler.Destructed &&
                    (tick.FunctionValue != null || i.HasFunction(tick.Handler, tick.Function));
                if (!alive)
                {
                    lock (Lock)
                    {
                        if (Ticks.TryGetValue(tick.Name, out var cur) && cur == tick)
                            Ticks.Remove(tick.Name);
                    }
                    continue;
                }
                long count;
                lock (Lock)
                {
                    if (!Ticks.TryGetValue(tick.Name, out var cur) || cur != tick)
                        continue;
                    // Reschedule before the callback: no burst catch-up, and
                    // the callback can unregister/replace itself cleanly.
                    tick.NextDueMs = now + tick.IntervalMs;
                    count = ++tick.Count;
                }
                i.EvalCost = 0;
                if (tick.FunctionValue != null)
                {
                    try
                    {
                        i.CallFunctionValue(tick.FunctionValue,
                            new LpcValue[] { new LpcString(tick.Name), new LpcInt(count) });
                    }
                    catch (LpcRuntimeException e) { i.Objects.ReportRuntimeError(e.Message, tick.Handler, tick.Name); }
                    catch (LpcCompileException e) { i.Objects.ReportRuntimeError(e.Message, tick.Handler, tick.Name); }
                }
                else
                    i.CallFunctionSafe(tick.Handler, tick.Function,
                        new LpcString(tick.Name), new LpcInt(count));
                fired++;
            }
        }
        finally { _tickPolling = false; }
        return fired;
    }

    static readonly uint[] CrcTable = BuildCrcTable();
    static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
    internal static long Crc32Public(byte[] data) => Crc32(data);
    internal static long Adler32Public(byte[] data) => Adler32(data);
    internal static long Fnv1a32Public(byte[] data) => Fnv1a32(data);
    static long Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
    static long Adler32(byte[] data)
    {
        uint a = 1, b = 0;
        foreach (var x in data) { a = (a + x) % 65521; b = (b + a) % 65521; }
        return (b << 16) | a;
    }
    static long Fnv1a32(byte[] data)
    {
        uint h = 2166136261u;
        foreach (var b in data) { h ^= b; h *= 16777619u; }
        return h;
    }
}
