using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>File system efuns, sandboxed to the mudlib directory.</summary>
public static class FileEfuns
{
    public static void Register(EfunTable t)
    {
        t.Add("read_file", (i, a) => ReadFile(i, a, false));
        t.Add("read_bytes", (i, a) => ReadFile(i, a, true));
        t.Add("read_buffer", (i, a) => ReadBuffer(i, a));
        t.Add("write_file", (i, a) => WriteFile(i, a));
        t.Add("write_bytes", (i, a) => WriteBytes(i, a));
        t.Add("write_buffer", (i, a) =>
        {
            if (a[0] is LpcString)
            {
                string fp = Resolve(i, Values.ToText(a[0]), forWrite: true);
                if (fp == null) return LpcValue.Zero;
                long st = Values.ToLong(a[1]);
                byte[] d = a[2] switch { LpcString str2 => str2.Bytes, LpcBuffer b3 => b3.Bytes, _ => Array.Empty<byte>() };
                Directory.CreateDirectory(Path.GetDirectoryName(fp)!);
                using var fs = new FileStream(fp, FileMode.OpenOrCreate);
                if (st < 0) st = Math.Max(0, fs.Length + st);
                fs.Seek(st, SeekOrigin.Begin);
                fs.Write(d, 0, d.Length);
                return new LpcInt(1);
            }
            if (a[0] is not LpcBuffer buf) return LpcValue.Zero;
            long start = Values.ToLong(a[1]);
            if (start < 0) start += buf.Length;
            byte[] data = a[2] switch { LpcString str => str.Bytes, LpcBuffer b2 => b2.Bytes, _ => Array.Empty<byte>() };
            if (start < 0 || start + data.Length > buf.Length) return LpcValue.Zero;
            Array.Copy(data, 0, buf.Bytes, start, data.Length);
            return new LpcInt(1);
        });
        t.Add("file_size", (i, a) => new LpcInt(SizeOf(i, a)));
        t.Add("file_length", (i, a) => new LpcInt(FileLength(i, a)));
        t.Add("file_exists", (i, a) => FileExists(i, a));
        t.Add("cp", (i, a) => Copy(i, a));
        t.Add("rename", (i, a) => Rename(i, a));
        t.Add("rm", (i, a) => Remove(i, a));
        t.Add("mkdir", (i, a) => MkDir(i, a));
        t.Add("rmdir", (i, a) => RmDir(i, a));
        t.Add("get_dir", (i, a) => GetDir(i, a));
        t.Add("stat", (i, a) => Stat(i, a));
        t.Add("link", (i, a) => LpcValue.Zero);
        t.Add("save_object", (i, a) => SaveObject(i, a));
        t.Add("restore_object", (i, a) => RestoreObject(i, a));
        t.Add("restore_from_string", (i, a) => RestoreFromString(i, a));
        t.Add("compress_file", (i, a) => CompressFile(i, a, true));
        t.Add("uncompress_file", (i, a) => CompressFile(i, a, false));
        t.Add("crc32", (i, a) => a[0] switch
        {
            LpcString s => new LpcInt(Crc32(s.Bytes)),
            LpcBuffer b => new LpcInt(Crc32(b.Bytes)),
            _ => throw new LpcRuntimeException("Bad argument 1 to crc32()"),
        });
    }

    static string Resolve(Interpreter i, string path, bool forWrite = false)
    {
        if (path.StartsWith('/'))
        {
            string canon = Util.CanonicalPathKeepExt(path);
            return canon == null ? null : Path.Combine(i.Config.MudlibDirectory, canon.TrimStart('/'));
        }
        // FluffOS paths are mudlib-root relative: "test_file" == "/test_file",
        // not relative to the calling object's directory.
        string full = Util.CanonicalPathKeepExt("/" + path);
        return full == null ? null : Path.Combine(i.Config.MudlibDirectory, full.TrimStart('/'));
    }

    static bool ValidPath(Interpreter i, string mudPath, bool write, string func)
    {
        var master = i.Objects.MasterObject;
        string apply = write ? "valid_write" : "valid_read";
        if (master == null || !i.HasFunction(master, apply)) return true;
        try
        {
            var r = i.CallFunction(master, apply, new LpcString(mudPath),
                i.CurrentObject?.Value ?? LpcValue.Zero, new LpcString(func));
            return r != null && r is not LpcPromise && r.IsTrue;
        }
        catch { return false; }
    }

    static LpcValue ReadFile(Interpreter i, LpcValue[] a, bool binary)
    {
        if (!ValidPath(i, Values.ToText(a[0]), false, binary ? "read_bytes" : "read_file")) return LpcValue.Zero;
        string path = Resolve(i, Values.ToText(a[0]));
        if (path == null || !File.Exists(path)) return LpcValue.Zero;
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (binary)
            {
                // read_bytes: negative start counts from end; out of range -> 0.
                long start = a.Length > 1 ? Values.ToLong(a[1]) : 0;
                if (start < 0) start = bytes.Length + start;
                if (start < 0 || start > bytes.Length) return LpcValue.Zero;
                long len = a.Length > 2 ? Values.ToLong(a[2]) : bytes.Length - start;
                if (len > 1000000) throw new LpcRuntimeException("read_bytes: length over maximum byte transfer");
                if (len <= 0 || start + len > bytes.Length) len = bytes.Length - start;
                return new LpcString(bytes.AsSpan((int)start, (int)len).ToArray());
            }
            // read_file is line-based (FluffOS): (path) whole file,
            // (path, start_line, number_of_lines) with 1-based start; a
            // negative start counts back from the end of file (clamped to
            // the beginning). CRLF is normalized to LF. Missing file,
            // directory, or start past EOF returns 0. Byte-based so
            // non-UTF-8 mudlib files survive untouched.
            var lines = new List<byte[]>();
            int pos = 0;
            while (pos < bytes.Length)
            {
                int nl = Array.IndexOf(bytes, (byte)'\n', pos);
                int end = nl < 0 ? bytes.Length : nl + 1;
                int len = end - pos;
                if (nl > pos && bytes[nl - 1] == (byte)'\r') len--; // drop CR of CRLF, keep LF
                var line = new byte[len];
                if (len == end - pos) Array.Copy(bytes, pos, line, 0, len);
                else { Array.Copy(bytes, pos, line, 0, len - 1); line[len - 1] = (byte)'\n'; }
                lines.Add(line);
                pos = end;
            }
            if (a.Length == 1) return new LpcString(lines.SelectMany(x => x).ToArray());
            long startLine = Values.ToLong(a[1]);
            long idx;
            if (startLine > 0) idx = startLine - 1;
            else if (startLine < 0)
            {
                // Negative start counts back from the last line: -1 is the
                // final line, -15 starts 14 lines before it.
                idx = Math.Max(0, lines.Count + startLine);
            }
            else idx = 0;
            if (idx >= lines.Count) return LpcValue.Zero;
            long count = a.Length > 2 ? Values.ToLong(a[2]) : 0;
            if (count < 0) return LpcValue.Zero;
            if (count == 0) count = lines.Count - idx;
            long take = Math.Min(count, lines.Count - idx);
            return new LpcString(lines.Skip((int)idx).Take((int)take).SelectMany(x => x).ToArray());
        }
        catch (Exception e) { throw new LpcRuntimeException("read_file: " + e.Message); }
    }

    static LpcValue WriteFile(Interpreter i, LpcValue[] a)
    {
        if (!ValidPath(i, Values.ToText(a[0]), true, "write_file")) return LpcValue.Zero;
        string path = Resolve(i, Values.ToText(a[0]), forWrite: true);
        if (path == null) return LpcValue.Zero;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var content = (a[1] as LpcString)?.ToString() ?? Values.ToText(a[1]);
            bool overwrite = a.Length > 2 && Values.ToLong(a[2]) != 0;
            if (overwrite) File.WriteAllText(path, content); else File.AppendAllText(path, content);
            return new LpcInt(1);
        }
        catch (Exception e) { throw new LpcRuntimeException("write_file: " + e.Message); }
    }

    static LpcValue WriteBytes(Interpreter i, LpcValue[] a)
    {
        if (!ValidPath(i, Values.ToText(a[0]), true, "write_bytes")) return LpcValue.Zero;
        string path = Resolve(i, Values.ToText(a[0]), forWrite: true);
        if (path == null) return LpcValue.Zero;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // FluffOS signature: write_bytes(path, start, series)
            long startL = a.Length > 1 ? Values.ToLong(a[1]) : 0;
            if (startL < 0 || startL > int.MaxValue) return LpcValue.Zero;
            int start = (int)startL;
            byte[] data = (a.Length > 2 ? a[2] : LpcValue.Zero) switch
            {
                LpcString s => s.Bytes,
                LpcBuffer b => b.Bytes,
                LpcInt n => new[] { (byte)(n.Value & 0xFF) },
                _ => Array.Empty<byte>(),
            };
            using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write);
            if (start > fs.Length) return LpcValue.Zero;
            fs.Seek(start, SeekOrigin.Begin);
            fs.Write(data);
            return new LpcInt(1);
        }
        catch { return LpcValue.Zero; }
    }

    static LpcValue CompressFile(Interpreter i, LpcValue[] a, bool compress)
    {
        string name = Values.ToText(a[0]);
        string destName = a.Length > 1 && a[1] is LpcString ? Values.ToText(a[1]) : null;
        if (!compress && destName == null && !name.EndsWith(".gz")) return LpcValue.Zero;
        string path = Resolve(i, name, forWrite: true);
        if (path == null || !File.Exists(path)) return LpcValue.Zero;
        string dest = destName != null ? Resolve(i, destName, forWrite: true)
            : compress ? path + ".gz" : path.Substring(0, path.Length - 3);
        if (dest == null) return LpcValue.Zero;
        try
        {
            byte[] data = File.ReadAllBytes(path);
            using var ms = new MemoryStream();
            if (compress)
            {
                using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                    gz.Write(data, 0, data.Length);
            }
            else
            {
                using var gz = new System.IO.Compression.GZipStream(new MemoryStream(data), System.IO.Compression.CompressionMode.Decompress);
                gz.CopyTo(ms);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, ms.ToArray());
            if (dest != path) File.Delete(path);
            return new LpcInt(1);
        }
        catch { return LpcValue.Zero; }
    }

    static LpcValue ReadBuffer(Interpreter i, LpcValue[] a)
    {
        if (a[0] is LpcBuffer buf)
        {
            long start = a.Length > 1 ? Values.ToLong(a[1]) : 0;
            if (start < 0) start = buf.Length + start;
            if (start < 0 || start >= buf.Length) return LpcValue.Zero;
            long len = a.Length > 2 ? Values.ToLong(a[2]) : buf.Length - start;
            if (len <= 0 || start + len > buf.Length) len = buf.Length - start;
            return new LpcString(buf.Bytes.AsSpan((int)start, (int)len).ToArray());
        }
        return ReadFile(i, a, true) is LpcString s ? new LpcBuffer(s.Bytes) : LpcValue.Zero;
    }

    static string SavePath(string name)
    {
        if (name.EndsWith(".lpc")) name = name.Substring(0, name.Length - 4);
        else if (name.EndsWith(".c")) name = name.Substring(0, name.Length - 2);
        return name + ".o";
    }

    static LpcValue SaveObject(Interpreter i, LpcValue[] a)
    {
        var obj = i.CurrentObject;
        if (obj == null) return LpcValue.Zero;
        bool saveZero = a.Length > 0 && a[0] is LpcInt;
        bool includeZero = saveZero ? Values.ToLong(a[0]) != 0 : a.Length > 1 && Values.ToLong(a[1]) != 0;
        var sb = new System.Text.StringBuilder();
        string fn = obj.Program.FileName;
        if (!fn.EndsWith(".lpc") && !fn.EndsWith(".c")) fn += ".lpc";
        sb.Append('#').Append(fn).Append('\n');
        for (int v = 0; v < obj.Program.Variables.Length && v < obj.Variables.Length; v++)
        {
            var def = obj.Program.Variables[v];
            if (def.NoSave || obj.Program.Variables.Skip(v + 1).Any(x => x.Name == def.Name)) continue;
            var val = obj.Variables[v];
            if (!includeZero && val is LpcInt z && z.Value == 0) continue;
            if (!includeZero && val is LpcUndefined) continue;
            sb.Append(def.Name).Append(' ').Append(LpcSerialize.Serialize(val)).Append('\n');
        }
        string text = sb.ToString();
        if (saveZero) return new LpcString(text);
        string path = Resolve(i, SavePath(Values.ToText(a[0])), forWrite: true);
        if (path == null) return LpcValue.Zero;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return new LpcInt(text.Length - fn.Length);
    }

    static LpcValue RestoreObject(Interpreter i, LpcValue[] a)
    {
        var obj = i.CurrentObject;
        if (obj == null || a.Length == 0) return LpcValue.Zero;
        bool keepMissing = a.Length > 1 && Values.ToLong(a[1]) != 0;
        string path = Resolve(i, SavePath(Values.ToText(a[0])));
        if (path == null || !File.Exists(path)) return LpcValue.Zero;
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
            else if (!keepMissing) obj.Variables[v] = LpcValue.Zero;
        }
        return new LpcInt(1);
    }

    static LpcValue RestoreFromString(Interpreter i, LpcValue[] a)
    {
        var obj = i.CurrentObject;
        if (obj == null || a.Length == 0) return LpcValue.Zero;
        bool keepMissing = a.Length > 1 && Values.ToLong(a[1]) != 0;
        var saved = new Dictionary<string, LpcValue>();
        foreach (var line in Values.ToText(a[0]).Split('\n'))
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
            else if (!keepMissing) obj.Variables[v] = LpcValue.Zero;
        }
        return new LpcInt(1);
    }

    static long SizeOf(Interpreter i, LpcValue[] a)
    {
        string path = Resolve(i, Values.ToText(a[0]));
        try
        {
            if (path == null) return -1;
            if (Directory.Exists(path)) return -2;
            return File.Exists(path) ? new FileInfo(path).Length : -1;
        }
        catch { return -1; }
    }

    static long FileLength(Interpreter i, LpcValue[] a)
    {
        string path = Resolve(i, Values.ToText(a[0]));
        try
        {
            if (path == null) return -1;
            if (Directory.Exists(path)) return -2;
            if (!File.Exists(path)) return -1;
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) return 0;
            long n = bytes.Count(b => b == (byte)'\n');
            if (bytes[^1] != (byte)'\n') n++;
            return n;
        }
        catch { return -1; }
    }

    static LpcValue FileExists(Interpreter i, LpcValue[] a)
    {
        string path = Resolve(i, Values.ToText(a[0]));
        return path != null && (File.Exists(path) || Directory.Exists(path)) ? new LpcInt(1) : LpcValue.Zero;
    }

    static LpcValue Copy(Interpreter i, LpcValue[] a)
    {
        string from = Resolve(i, Values.ToText(a[0]));
        string to = Resolve(i, Values.ToText(a[1]), forWrite: true);
        if (from == null || to == null || !File.Exists(from)) return LpcValue.Zero;
        try { Directory.CreateDirectory(Path.GetDirectoryName(to)!); File.Copy(from, to, true); return new LpcInt(1); }
        catch { return LpcValue.Zero; }
    }

    static LpcValue Rename(Interpreter i, LpcValue[] a)
    {
        string from = Resolve(i, Values.ToText(a[0]));
        string to = Resolve(i, Values.ToText(a[1]), forWrite: true);
        if (from == null || to == null || !File.Exists(from)) return new LpcInt(1);
        try { if (Directory.Exists(to)) to = Path.Combine(to, Path.GetFileName(from)); Directory.CreateDirectory(Path.GetDirectoryName(to)!); File.Move(from, to, true); return LpcValue.Zero; }
        catch { return new LpcInt(1); }
    }

    static LpcValue Remove(Interpreter i, LpcValue[] a)
    {
        string path = Resolve(i, Values.ToText(a[0]));
        if (path == null || !File.Exists(path)) return LpcValue.Zero;
        try { File.Delete(path); return new LpcInt(1); } catch { return LpcValue.Zero; }
    }

    static LpcValue MkDir(Interpreter i, LpcValue[] a)
    {
        string path = Resolve(i, Values.ToText(a[0]), forWrite: true);
        if (path == null) return LpcValue.Zero;
        try { if (!Directory.Exists(path)) Directory.CreateDirectory(path); return new LpcInt(1); } catch { return LpcValue.Zero; }
    }

    static LpcValue RmDir(Interpreter i, LpcValue[] a)
    {
        string path = Resolve(i, Values.ToText(a[0]), forWrite: true);
        if (path == null) return LpcValue.Zero;
        try { Directory.Delete(path); return new LpcInt(1); } catch { return LpcValue.Zero; }
    }

    // FluffOS get_dir: a trailing slash (or "/.") lists a directory; otherwise
    // the last component is a filename pattern (* and ? wildcards) matched in
    // its parent directory. Flag -1 returns ({ name, size-or--2, mtime }) rows.
    static LpcValue GetDir(Interpreter i, LpcValue[] a)
    {
        if (a.Length == 0) return LpcArray.Empty;
        string raw = Values.ToText(a[0]);
        long flag = a.Length > 1 ? Values.ToLong(a[1]) : 0;
        bool listDir = raw.EndsWith('/') || raw.EndsWith("/.");
        string path = Resolve(i, raw);
        if (path == null) return LpcArray.Empty;
        try
        {
            var entries = new List<LpcValue>();
            if (listDir)
            {
                if (!Directory.Exists(path)) return LpcArray.Empty;
                foreach (var full in Directory.GetFileSystemEntries(path).OrderBy(x => x, StringComparer.Ordinal))
                    entries.Add(DirEntry(Path.GetFileName(full), full, flag));
            }
            else
            {
                string parent = Path.GetDirectoryName(path);
                string pattern = Path.GetFileName(path);
                if (parent == null || !Directory.Exists(parent)) return LpcArray.Empty;
                foreach (var full in Directory.GetFileSystemEntries(parent).OrderBy(x => x, StringComparer.Ordinal))
                {
                    string name = Path.GetFileName(full);
                    if (WildcardMatch(pattern, name)) entries.Add(DirEntry(name, full, flag));
                }
            }
            return new LpcArray(entries.ToArray());
        }
        catch { return LpcArray.Empty; }
    }

    static LpcValue DirEntry(string name, string full, long flag)
    {
        if (flag != -1) return new LpcString(name);
        bool isDir = Directory.Exists(full);
        long size = isDir ? -2 : new FileInfo(full).Length;
        long mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(full)).ToUnixTimeSeconds();
        return new LpcArray(new LpcValue[] { new LpcString(name), new LpcInt(size), new LpcInt(mtime) });
    }

    static bool WildcardMatch(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, retry = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t])) { p++; t++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; retry = t; }
            else if (star >= 0) { p = star + 1; t = ++retry; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    // FluffOS stat: a regular file returns ({ size, mtime, load_time, ctime });
    // a directory or glob pattern behaves exactly like get_dir(path, flag).
    static LpcValue Stat(Interpreter i, LpcValue[] a)
    {
        if (a.Length == 0) return LpcValue.Zero;
        string raw = Values.ToText(a[0]);
        string path = Resolve(i, raw);
        if (path != null && !raw.Contains('*') && !raw.Contains('?') && File.Exists(path))
        {
            var fi = new FileInfo(path);
            return new LpcArray(new LpcValue[]
            {
                new LpcInt(fi.Length),
                new LpcInt(new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds()),
                LpcValue.Zero,
                new LpcInt(new DateTimeOffset(fi.CreationTimeUtc).ToUnixTimeSeconds()),
            });
        }
        return GetDir(i, a);
    }

    static long Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return (long)(crc ^ 0xFFFFFFFF);
    }
}
