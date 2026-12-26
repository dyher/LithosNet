using System.Runtime.InteropServices;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>DB package: SQLite via libsqlite3 P/Invoke (cross-platform).</summary>
public static class DbEfuns
{
    static DbEfuns()
    {
        NativeLibrary.SetDllImportResolver(typeof(DbEfuns).Assembly, (name, asm, path) =>
        {
            if (name != "libsqlite3.so.0") return IntPtr.Zero;
            // Bundled e_sqlite3 first (hosts ship it via SQLitePCLRaw so the
            // DB package works everywhere, incl. Android where the system
            // libsqlite is not app-accessible); then system libraries
            // (Linux libsqlite3, Windows winsqlite3) for bare csc builds.
            foreach (var candidate in new[] { "e_sqlite3", "libsqlite3.so.0", "libsqlite3.so", "sqlite3", "winsqlite3" })
                if (NativeLibrary.TryLoad(candidate, asm, path, out var h)) return h;
            return IntPtr.Zero;
        });
    }

    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_open(string filename, out IntPtr db);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(IntPtr db, string sql, int nByte, out IntPtr stmt, IntPtr tail);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr stmt);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_column_type(IntPtr stmt, int col);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern long sqlite3_column_int64(IntPtr stmt, int col);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern double sqlite3_column_double(IntPtr stmt, int col);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_column_name(IntPtr stmt, int col);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport("libsqlite3.so.0", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_busy_timeout(IntPtr db, int ms);

    sealed class Conn
    {
        public IntPtr Db;
        public List<LpcValue[]> Rows = new();
        public List<string> Columns = new();
        public bool Closed;
        public int PendingAsync;
    }

    static readonly Dictionary<int, Conn> Conns = new();
    static int _next = 1;

    static Conn Get(LpcValue v, string fn)
    {
        int h = (int)Values.ToLong(v);
        if (!Conns.TryGetValue(h, out var c)) throw new LpcRuntimeException(fn + ": invalid database handle");
        return c;
    }

    static string Err(IntPtr db) => Marshal.PtrToStringUTF8(sqlite3_errmsg(db)) ?? "sqlite error";

    public static void Register(EfunTable t)
    {
        t.Add("db_connect", (i, a) =>
        {
            string dbName = a.Length > 1 ? Values.ToText(a[1]) : "";
            string full = dbName == ":memory:" ? dbName
                : Path.Combine(i.Config.MudlibDirectory, dbName.TrimStart('/'));
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            int rc = sqlite3_open(full, out var db);
            if (rc != 0) throw new LpcRuntimeException("db_connect: " + Err(db));
            sqlite3_busy_timeout(db, 5000);
            int h = _next++;
            Conns[h] = new Conn { Db = db };
            return new LpcInt(h);
        });
        t.Add("db_close", (i, a) =>
        {
            var c = Get(a[0], "db_close");
            Conns.Remove((int)Values.ToLong(a[0]));
            lock (c)
            {
                c.Closed = true;
                if (c.PendingAsync == 0) sqlite3_close(c.Db);
            }
            return LpcValue.Zero;
        });
        t.Add("db_exec", (i, a) => Exec(i, a));
        t.Add("db_fetch", (i, a) =>
        {
            var c = Get(a[0], "db_fetch");
            int row = (int)Values.ToLong(a[1]);
            if (row == 0) return new LpcArray(c.Columns.Select(x => (LpcValue)new LpcString(x)).ToArray());
            if (row < 1 || row > c.Rows.Count) return LpcValue.Zero;
            return new LpcArray(c.Rows[row - 1]);
        });
        t.Add("db_status", (i, a) => new LpcString("sqlite3 connections: " + Conns.Count));
        t.Add("db_commit", (i, a) => { var c = Get(a[0], "db_commit"); ExecSql(c, "COMMIT"); return LpcValue.Zero; });
        t.Add("db_rollback", (i, a) => { var c = Get(a[0], "db_rollback"); ExecSql(c, "ROLLBACK"); return LpcValue.Zero; });
        t.Add("async_db_exec", (i, a) =>
        {
            // Validate synchronously: a bad handle or a string callback is a
            // clean catchable error, never queued work.
            var conn = Get(a[0], "async_db_exec");
            string sql = Values.ToText(a[1]);
            LpcFunction cb = null;
            if (a.Length > 2)
            {
                if (a[2] is LpcString) throw new LpcRuntimeException("async_db_exec: callback must be a function");
                cb = a[2] as LpcFunction ?? throw new LpcRuntimeException("async_db_exec: callback must be a function");
            }
            var bound = a.Skip(3).ToArray();
            lock (conn) conn.PendingAsync++;
            LpcValue RunAsync()
            {
                lock (conn)
                {
                    LpcValue r;
                    if (conn.Closed) r = new LpcString("database connection closed");
                    else { try { r = ExecSql(conn, sql); } catch (Exception e) { r = new LpcString(e.Message); } }
                    if (--conn.PendingAsync == 0 && conn.Closed) sqlite3_close(conn.Db);
                    return r;
                }
            }
            if (cb != null)
            {
                System.Threading.Tasks.Task.Run(() =>
                {
                    LpcValue r = RunAsync();
                    i.PostMicrotask(() =>
                    {
                        try { i.CallFunctionValue(cb, new[] { r }.Concat(bound).ToArray()); } catch { }
                    });
                });
                return LpcValue.Zero;
            }
            var p = i.TrackPromise(new LpcPromise(), "io");
            i.HoldPromise(p);
            System.Threading.Tasks.Task.Run(() =>
            {
                LpcValue r = RunAsync();
                // A backend error string rejects; a row count fulfills.
                i.PostMicrotask(() => { i.ReleasePromise(p); i.SettlePromise(p, r is LpcString ? 2 : 1, r); });
            });
            return p;
        });
    }

    static LpcValue Exec(Interpreter i, LpcValue[] a)
    {
        var c = Get(a[0], "db_exec");
        string sql = Values.ToText(a[1]);
        return ExecSql(c, sql);
    }

    static LpcValue ExecSql(Conn c, string sql)
    {
        int rc = sqlite3_prepare_v2(c.Db, sql, -1, out var stmt, IntPtr.Zero);
        if (rc != 0) return new LpcString(Err(c.Db));
        c.Rows = new List<LpcValue[]>();
        c.Columns = new List<string>();
        for (int col = 0; col < sqlite3_column_count(stmt); col++)
            c.Columns.Add(Marshal.PtrToStringUTF8(sqlite3_column_name(stmt, col)) ?? "");
        try
        {
            while (true)
            {
                rc = sqlite3_step(stmt);
                if (rc == 100) // ROW
                {
                    int cols = sqlite3_column_count(stmt);
                    var row = new LpcValue[cols];
                    for (int col = 0; col < cols; col++)
                    {
                        row[col] = sqlite3_column_type(stmt, col) switch
                        {
                            1 => new LpcInt(sqlite3_column_int64(stmt, col)),
                            2 => new LpcFloat(sqlite3_column_double(stmt, col)),
                            5 => LpcValue.Zero,
                            _ => new LpcString(Marshal.PtrToStringUTF8(sqlite3_column_text(stmt, col)) ?? ""),
                        };
                    }
                    c.Rows.Add(row);
                }
                else if (rc == 101) break; // DONE
                else return new LpcString(Err(c.Db));
            }
        }
        finally { sqlite3_finalize(stmt); }
        return new LpcInt(c.Rows.Count);
    }
}
