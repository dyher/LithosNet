namespace NeolithSharp.Driver;

/// <summary>Misc helpers used across the driver.</summary>
public static class Util
{
    /// <summary>Canonicalise a mudlib path: collapse // and /./, reject .. escaping the root, strip .c/.lpc.</summary>
    public static string CanonicalPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        bool absolute = path.StartsWith('/');
        var parts = new List<string>();
        foreach (var p in path.Split('/'))
        {
            if (p.Length == 0 || p == ".") continue;
            if (p == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(p);
        }
        string result = (absolute ? "/" : "") + string.Join("/", parts);
        if (result.EndsWith(".c", StringComparison.Ordinal) || result.EndsWith(".lpc", StringComparison.Ordinal))
            result = result.Substring(0, result.Length - (result.EndsWith(".lpc") ? 4 : 2));
        return result.Length == 0 ? "/" : result;
    }

    /// <summary>Like CanonicalPath but keeps .c/.lpc/.h extensions (for include files).</summary>
    public static string CanonicalPathKeepExt(string path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        bool absolute = path.StartsWith('/');
        var parts = new List<string>();
        foreach (var p in path.Split('/'))
        {
            if (p.Length == 0 || p == ".") continue;
            if (p == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(p);
        }
        string result = (absolute ? "/" : "") + string.Join("/", parts);
        return result.Length == 0 ? "/" : result;
    }

    /// <summary>The directory part of an object name ("/d/start" -> "/room/").</summary>
    public static string DirName(string path)
    {
        int i = path.LastIndexOf('/');
        return i < 0 ? "/" : path.Substring(0, i + 1);
    }

    /// <summary>Strip a leading path prefix; returns the remainder.</summary>
    public static string RemoveLeadingDir(string path, string dir)
    {
        if (path.StartsWith(dir, StringComparison.Ordinal)) return path.Substring(dir.Length);
        return path;
    }

    /// <summary>8-bit char to printable escape for %O-style output.</summary>
    public static string QuoteByte(byte b) => b switch
    {
        (byte)'\n' => "\\n",
        (byte)'\t' => "\\t",
        (byte)'\r' => "\\r",
        (byte)'"' => "\\\"",
        (byte)'\\' => "\\\\",
        _ when b < 32 || b >= 127 => "\\x" + b.ToString("x2"),
        _ => ((char)b).ToString(),
    };
}
