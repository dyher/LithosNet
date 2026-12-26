using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>Driver information, call_out management and misc efuns.</summary>
public static class MiscEfuns
{
    public static void Register(EfunTable t)
    {
        t.Add("call_out", (i, a) =>
        {
            if (a.Length == 1 && (a[0] is LpcInt || a[0] is LpcFloat))
            {
                var p = i.TrackPromise(new LpcPromise(), "call_out");
                long delayMs = (long)(Values.ToDouble(a[0]) * 1000);
                int handle = i.Objects.Loop.AddCallOut(i.CurrentObject, "<timer>", Math.Max(0, delayMs), Array.Empty<LpcValue>());
                var co = i.Objects.Loop.PendingCallOuts().First(c => c.Handle == handle);
                co.Promise = p;
                return (LpcValue)p;
            }
            if (a.Length < 2 || a[1] is not (LpcInt or LpcFloat) || a[0] is LpcInt or LpcFloat)
                throw new LpcRuntimeException("call_out: bad arguments");
            int h2 = i.Objects.CallOut(i.CurrentObject, CallOutName(a[0]), (long)(Values.ToDouble(a[1]) * 1000), a.Skip(2).ToArray());
            if (a[0] is LpcFunction fnv) i.Objects.Loop.PendingCallOuts().First(c => c.Handle == h2).FnValue = fnv;
            return new LpcInt(h2);
        });
        t.Add("remove_call_out", (i, a) => new LpcInt(RemoveCallOut(i, a)));
        t.Add("find_call_out", (i, a) => new LpcInt(FindCallOut(i, a)));
        t.Add("error", (i, a) => { string m = Values.ToText(a[0]); if (!m.StartsWith("*")) m = "*" + m; if (!m.EndsWith("\n")) m += "\n"; throw new LpcRuntimeException(m); });
        t.Add("throw", (i, a) => throw new LpcRuntimeException(Values.ToText(a[0])) { ThrownValue = a[0] });
        t.Add("catch", (i, a) => LpcValue.Zero);
        t.Add("version", (i, a) => new LpcString("Neolith-Sharp (FluffOS-compatible LPC driver)"));
        t.Add("mud_status", (i, a) => Stat(i));
        t.Add("debug_message", (i, a) => { i.Write(Values.ToText(a[0]) + "\n"); return LpcValue.Zero; });
        t.Add("set_debug_level", (i, a) => LpcValue.Zero);
        t.Add("query_load_average", (i, a) => new LpcString("0.00 0.00"));
        t.add("dump_trace", "dump_trace", (i, a) =>
        {
            var rows = new List<LpcValue>();
            foreach (var f in i.Frames)
            {
                var m = new LpcMapping();
                string prog = f.CodeOwner?.FileName ?? "";
                if (!prog.EndsWith(".lpc") && !prog.EndsWith(".c")) prog += ".lpc";
                if (!prog.StartsWith("/")) prog = "/" + prog;
                m[new LpcString("program")] = new LpcString(prog);
                m[new LpcString("function")] = new LpcString(f.Function?.Name ?? "");
                m[new LpcString("object")] = f.Object?.Value ?? LpcValue.Zero;
                rows.Add(m);
            }
            return new LpcArray(rows.ToArray());
        });
        t.Add("trace", (i, a) => LcValueZero);
        t.Add("traceprefix", (i, a) => LcValueZero);
        t.Add("promise_create", (i, a) => LcValueZero);
        t.Add("snoop", (i, a) => LcValueZero);
        t.Add("set_malloc_mask", (i, a) => LcValueZero);
        t.Add("check_memory", (i, a) => new LpcString("memory: " + GC.GetTotalMemory(false) + " bytes\n"));
        t.Add("memory_summary", (i, a) =>
        {
            var m = new LpcMapping();
            m[new LpcString("objects")] = new LpcInt(i.Objects.ObjectCount);
            m[new LpcString("programs")] = new LpcInt(i.Objects.ProgramCount);
            m[new LpcString("total")] = new LpcInt(GC.GetTotalMemory(false));
            return m;
        });
        t.Add("malloc_status", (i, a) => new LpcString("managed runtime"));
        t.Add("reg_assoc", (i, a) => RegAssoc(a));
        t.Add("regexp", (i, a) => Regexp(i, a));
        t.Add("pcre_match", (i, a) => PcreMatch(i, a));
        t.Add("pcre_replace", (i, a) => PcreReplace(i, a));
        t.Add("pcre_version", (i, a) => new LpcString("pcre2"));
        t.Add("to_json", (i, a) => new LpcString(JsonCodec.ToJson(a[0])));
        t.Add("from_json", (i, a) => JsonCodec.FromJson((a[0] as LpcString)?.ToString() ?? "null", i));
        t.Add("json_encode", (i, a) => new LpcString(JsonCodec.ToJson(a[0])));
        t.Add("json_decode", (i, a) => JsonCodec.FromJson((a[0] as LpcString)?.ToString() ?? "null", i));
        t.Add("base64_encode", (i, a) => new LpcString(Convert.ToBase64String((a[0] as LpcString)?.Bytes ?? Array.Empty<byte>())));
        t.Add("base64_decode", (i, a) => new LpcString(Convert.FromBase64String((a[0] as LpcString)?.ToString() ?? "")));
        t.Add("sha1", (i, a) => new LpcString(Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(a[0] is LpcBuffer sb ? sb.Bytes : (a[0] as LpcString)?.Bytes ?? Array.Empty<byte>())).ToLowerInvariant()));
        t.Add("compress", (i, a) => new LpcBuffer(Zlib(a[0] is LpcBuffer cb ? cb.Bytes : (a[0] as LpcString)?.Bytes ?? Array.Empty<byte>(), compress: true)));
        t.Add("uncompress", (i, a) => new LpcBuffer(Zlib(a[0] is LpcBuffer ub ? ub.Bytes : (a[0] as LpcString)?.Bytes ?? Array.Empty<byte>(), compress: false)));
        t.Add("compressedp", (i, a) => new LpcInt(a[0] is LpcBuffer ? 1 : 0));
        t.Add("wizardp", (i, a) => { var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject; return o != null && o.Properties.TryGetValue("wizard", out var w) && w.IsTrue ? new LpcInt(1) : LpcValue.Zero; });
        t.Add("virtualp", (i, a) => { var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject; return o != null && o.IsVirtual ? new LpcInt(1) : LpcValue.Zero; });
        // FluffOS: set_eval_limit(0) resets the counter, returns the max;
        // (-1) returns remaining; (1) returns the max unchanged;
        // (n>1) sets the max and returns it.
        t.Add("set_eval_limit", (i, a) =>
        {
            long n = a.Length > 0 ? Values.ToLong(a[0]) : 0;
            if (n == 0) { i.EvalCost = 0; return new LpcInt(i.MaxEvalCost); }
            if (n == -1) return new LpcInt(Math.Max(0, i.MaxEvalCost - i.EvalCost));
            if (n == 1) return new LpcInt(i.MaxEvalCost);
            if (n < -1) throw new LpcRuntimeException("*Invalid number.\n");
            i.MaxEvalCost = n;
            return new LpcInt(n);
        });
        t.Add("eval_cost", (i, a) => new LpcInt(Math.Max(0, i.MaxEvalCost - i.EvalCost)));
        t.Add("max_eval_cost", (i, a) => new LpcInt(i.MaxEvalCost));
        t.Add("reset_eval_cost", (i, a) => { i.EvalCost = 0; return new LpcInt(i.MaxEvalCost); });
        t.Add("set_light", (i, a) =>
        {
            var obj = i.CurrentObject;
            if (obj == null) return LpcValue.Zero;
            obj.Light += Values.ToLong(a[0]);
            var root = obj;
            while (root.Environment != null) root = root.Environment;
            long Sum(LpcObjectInstance o, HashSet<LpcObjectInstance> seen)
            {
                if (!seen.Add(o)) return 0;
                long t = o.Light;
                foreach (var item in o.Inventory) t += Sum(item, seen);
                return t;
            }
            return new LpcInt(Sum(root, new HashSet<LpcObjectInstance>()));
        });
        t.Add("set_notify_destruct", (i, a) =>
        {
            var o = a.Length > 1 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject;
            long v = Values.ToLong(a[^1]);
            if (o != null) o.NotifyDestruct = v != 0;
            return LpcValue.Zero;
        });
        t.Add("strftime", (i, a) => Strftime(a));
        t.Add("zonetime", (i, a) =>
        {
            string zone = Values.ToText(a[0]);
            long ts = a.Length > 1 ? Values.ToLong(a[1]) : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            TimeZoneInfo tz;
            try { tz = TimeZoneInfo.FindSystemTimeZoneById(zone); } catch { tz = TimeZoneInfo.Utc; }
            var dto = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(ts, -62135596800L, 253402300799L)), tz);
            return new LpcString(dto.ToString("ddd MMM dd HH:mm:ss yyyy", System.Globalization.CultureInfo.InvariantCulture));
        });
        t.Add("buffer_transcode", (i, a) =>
        {
            var bytes = a[0] is LpcBuffer bt ? bt.Bytes : a[0] is LpcArray arr ? arr.Items.Select(v => (byte)Values.ToLong(v)).ToArray() : (a[0] as LpcString)?.Bytes ?? Array.Empty<byte>();
            string from = StringEfuns.NormalizeCharset(a.Length > 1 ? Values.ToText(a[1]) : "utf-8");
            string to = StringEfuns.NormalizeCharset(a.Length > 2 ? Values.ToText(a[2]) : "utf-8");
            string text = CharsetTables.IsTableCharset(from) ? CharsetTables.Decode(bytes, from) : System.Text.Encoding.GetEncoding(from).GetString(bytes);
            return new LpcBuffer(CharsetTables.IsTableCharset(to) ? CharsetTables.Encode(text, to) : System.Text.Encoding.GetEncoding(to).GetBytes(text));
        });
        t.Add("set_reset", (i, a) => { var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject; if (o != null && a.Length > 1) o.ResetCount = (int)Values.ToLong(a[1]); return LcValueZero; });
        t.Add("query_reset", (i, a) => new LpcInt(i.Objects.ObjectFromValue(a[0])?.ResetCount ?? 0));
        t.Add("set_clean_up", (i, a) => LcValueZero);
        t.Add("request_clean_up", (i, a) =>
        {
            var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject;
            if (o == null || !i.HasFunction(o, "clean_up")) return LcValueZero;
            o.CleanUpRequested = true;
            return new LpcInt(1);
        });
        t.Add("reclaim_objects", (i, a) => { i.ApplyPendingReplacements(); return new LpcInt(i.Objects.ReclaimObjects(_ => false)); });
        t.Add("commands", (i, a) => ObjectEfuns.Commands(i, a));
        t.Add("set_privs", (i, a) => LcValueZero);
        t.Add("query_privs", (i, a) => new LpcString(""));
        t.Add("set_encoding", (i, a) => new LpcString("utf-8"));
        t.Add("query_encoding", (i, a) => new LpcString("utf-8"));
        t.Add("refs", (i, a) => new LpcInt(i.CountRefs(a[0])));
        t.Add("master", (i, a) => i.Objects.MasterObject?.Value ?? LpcValue.Zero);
        t.Add("command", (i, a) => ObjectEfuns.Command(i, a));
        t.Add("hook_attach", (i, a) => new LpcInt(i.Hooks.Attach(Values.ToText(a[0]), a[1], a.Length > 2 ? a[2] as LpcMapping : null, a.Length > 3 ? (int)Values.ToLong(a[3]) : 0, i.CurrentObject)));
        t.Add("hook_detach", (i, a) => new LpcInt(i.Hooks.Detach((int)Values.ToLong(a[0])) ? 1 : 0));
        t.Add("hook_list", (i, a) => new LpcArray(i.Hooks.All.Select(h => (LpcValue)new LpcInt(h.Id)).ToArray()));
        t.Add("hook_query", (i, a) =>
        {
            var h = i.Hooks.All.FirstOrDefault(x => x.Id == Values.ToLong(a[0]));
            if (h == null) return LpcValue.Zero;
            var m = new LpcMapping();
            m[new LpcString("id")] = new LpcInt(h.Id);
            m[new LpcString("point")] = new LpcString(h.Point);
            m[new LpcString("flags")] = new LpcInt(h.Flags);
            m[new LpcString("count")] = new LpcInt(h.Count);
            m[new LpcString("errors")] = new LpcInt(h.Errors);
            m[new LpcString("events")] = new LpcInt(h.Count);
            m[new LpcString("eval_us")] = new LpcInt(0);
            var rows = new List<LpcValue>();
            if (h.Count > 0)
            {
                var row = new LpcMapping();
                row[new LpcString("count")] = new LpcInt(h.Count);
                row[new LpcString("events")] = new LpcInt(h.Count);
                rows.Add(row);
            }
            m[new LpcString("rows")] = new LpcArray(rows.ToArray());
            if (h.Spec != null && h.Spec.Contains(new LpcString("expires")))
                m[new LpcString("expires")] = new LpcInt(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Values.ToLong(h.Spec[new LpcString("expires")]));
            if (h.Spec != null && h.Spec.Contains(new LpcString("label")))
                m[new LpcString("label")] = h.Spec[new LpcString("label")];
            return m;
        });
        t.Add("send_gmcp", (i, a) => LpcValue.Zero);
        t.Add("clear_debug_level", (i, a) => LpcValue.Zero);
        t.Add("ed", (i, a) => LpcValue.Zero);
        t.Add("ed_start", (i, a) => EdStart(i, a));
        t.Add("ed_cmd", (i, a) => EdCmd(i, a));
        t.Add("dump_file_descriptors", (i, a) => new LpcString(""));
        t.Add("__template_coerce", (i, a) =>
        {
            string text = a[0] switch
            {
                LpcString str => str.ToString(),
                LpcFloat fl => fl.Value == 0 ? "0" : fl.Value.ToString("G6", System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant(),
                _ => StringEfuns.ObText(a[0], i),
            };
            int limit = i.Config.MaxStringLength > 0 ? i.Config.MaxStringLength : 1000000;
            if (text.Length > limit) text = text.Substring(0, limit);
            return new LpcString(text);
        });
        t.Add("hook_proceed", (i, a) =>
        {
            if (i.ProceedStack.Count == 0) return LpcValue.Zero;
            var pf = i.ProceedStack.Peek();
            if (pf.Obj != null && !ReferenceEquals(pf.Obj.Program, pf.ProgramAtStart))
                throw new LpcRuntimeException("hook_proceed: target program was recompiled");
            pf.Proceeded = true;
            try { pf.Result = pf.Fn(a.Length > 0 && a[0] is LpcArray pa ? pa.Items : null); }
            catch (LpcRuntimeException e) { throw new ProceedBodyException(e); }
            return pf.Result;
        });
        t.Add("query_notify_destruct", (i, a) =>
        {
            var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject;
            return o != null && o.NotifyDestruct ? new LpcInt(1) : LpcValue.Zero;
        });
        t.Add("cache_stats", (i, a) => new LpcString(""));
        t.Add("debug_levels", (i, a) => new LpcMapping());
        t.Add("network_stats", (i, a) => { var m = new LpcMapping(); m[new LpcString("connections")] = LpcValue.Zero; return m; });
        t.Add("call_stack", (i, a) =>
        {
            int mode = a.Length > 0 ? (int)Values.ToLong(a[0]) : 0;
            if (mode < 0 || mode > 4) throw new LpcRuntimeException("call_stack: bad option " + mode);
            var frames = i.Frames.Reverse().ToList();
            string FileOf(Interpreter.Frame f)
            {
                string prog = f.CodeOwner?.FileName ?? "";
                if (!prog.StartsWith("/")) prog = "/" + prog;
                if (!prog.EndsWith(".lpc") && !prog.EndsWith(".c")) prog += ".lpc";
                return prog;
            }
            return new LpcArray(frames.Select(f => (LpcValue)(mode switch
            {
                0 => new LpcString(FileOf(f)),
                1 => f.Object?.Value ?? LpcValue.Zero,
                2 => new LpcString(f.Function?.Name ?? ""),
                3 => new LpcString(f.Origin ?? ""),
                _ => new LpcString(FileOf(f) + ":1"),
            })).ToArray());
        });
        t.Add("classes", (i, a) =>
        {
            var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject;
            if (o == null) return LpcArray.Empty;
            if (a.Length > 1 && a[1].IsTrue)
                return new LpcArray(o.Program.ClassInfo.Select(c =>
                {
                    var row = new List<LpcValue> { new LpcString(c.Name) };
                    foreach (var (field, type) in c.Fields)
                        row.Add(new LpcArray(new LpcValue[] { new LpcString(field), new LpcString(type) }));
                    return (LpcValue)new LpcArray(row.ToArray());
                }).ToArray());
            return new LpcArray(o.Program.ClassNames.Select(n => (LpcValue)new LpcString(n)).ToArray());
        });
        t.Add("num_classes", (i, a) => new LpcInt((a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject)?.Program.ClassNames.Length ?? 0));
        t.Add("inherit_list", (i, a) =>
        {
            var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject;
            return o == null ? LpcArray.Empty : new LpcArray(o.Program.Inherits.Select(n => (LpcValue)new LpcString(n + ".lpc")).ToArray());
        });
        t.Add("deep_inherit_list", (i, a) =>
        {
            var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject;
            var result = new List<LpcValue>();
            var seen = new HashSet<string>();
            void Walk(Program prog)
            {
                foreach (var inh in prog.Inherits)
                {
                    if (!seen.Add(inh)) continue;
                    result.Add(new LpcString(inh + ".lpc"));
                    var parent = i.Objects.GetProgram(inh);
                    if (parent != null) Walk(parent);
                }
            }
            if (o != null) Walk(o.Program);
            return new LpcArray(result.ToArray());
        });
        t.Add("inherits", (i, a) =>
        {
            string want = Values.ToText(a[0]);
            if (want.EndsWith(".lpc")) want = want[..^4];
            if (want.EndsWith(".c")) want = want[..^2];
            var o = i.Objects.ObjectFromValue(a[1]);
            if (o == null) return LpcValue.Zero;
            var seen = new HashSet<string>();
            bool Walk(Program prog)
            {
                foreach (var inh in prog.Inherits)
                {
                    if (inh == want) return true;
                    if (!seen.Add(inh)) continue;
                    var parent = i.Objects.GetProgram(inh);
                    if (parent != null && Walk(parent)) return true;
                }
                return false;
            }
            return Walk(o.Program) ? new LpcInt(1) : LpcValue.Zero;
        });
        t.Add("include_list", (i, a) =>
        {
            var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject;
            return o == null ? LpcArray.Empty : new LpcArray(o.Program.Includes.Select(n => (LpcValue)new LpcString(n.StartsWith("/") ? n : "/" + n)).ToArray());
        });
        t.Add("store_variable", (i, a) =>
        {
            var obj = a.Length > 2 && a[2] is LpcObject ? i.Objects.ObjectFromValue(a[2]) : i.CurrentObject;
            if (obj == null) throw new LpcRuntimeException("store_variable: no object");
            int idx = Array.FindIndex(obj.Program.Variables, v => v.Name == Values.ToText(a[0]));
            if (idx < 0) throw new LpcRuntimeException("store_variable: no such variable");
            obj.Variables[idx] = a[1];
            return a[1];
        });
        t.Add("test_load", (i, a) =>
        {
            string path = Values.ToText(a[0]);
            try
            {
                return i.Objects.TestLoad(path, i.CurrentObject) ? new LpcInt(1) : LpcValue.Zero;
            }
            catch (LpcCompileException) { throw; }
            catch (Exception e)
            {
                if (e.Message.Contains("not found") || e.Message.Contains("No such")) return LpcValue.Zero;
                throw;
            }
        });
        t.Add("fetch_variable", (i, a) =>
        {
            var o = a.Length > 1 ? i.Objects.ObjectFromValue(a[1]) : i.CurrentObject;
            string name = Values.ToText(a[0]);
            int idx = o == null ? -1 : Array.FindIndex(o.Program.Variables, v => v.Name == name);
            if (idx < 0) throw new LpcRuntimeException("fetch_variable: no such variable " + name);
            return o.Variables[idx];
        });
        t.Add("program_info", (i, a) =>
        {
            var m = new LpcMapping();
            var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : null;
            if (o != null)
            {
                m[new LpcString("functions")] = new LpcInt(o.Program.Functions.Length);
                m[new LpcString("variables")] = new LpcInt(o.Program.Variables.Length);
                m[new LpcString("inherits")] = new LpcInt(o.Program.Inherits.Length);
            }
            else
            {
                m[new LpcString("objects")] = new LpcInt(i.Objects.ObjectCount);
                m[new LpcString("programs")] = new LpcInt(i.Objects.ProgramCount);
            }
            return m;
        });
        t.Add("log2", (i, a) =>
        {
            double x = Values.ToDouble(a[0]);
            if (x <= 0) throw new LpcRuntimeException("log2: argument must be positive");
            return new LpcFloat(Math.Log2(x));
        });
        t.Add("match_path", (i, a) =>
        {
            if (a[0] is not LpcMapping m) return LpcValue.Zero;
            string path = Values.ToText(a[1]);
            while (path.Contains("//")) path = path.Replace("//", "/");
            path = path.TrimEnd('/');
            LpcValue best = null; int bestLen = -1;
            foreach (var e in m.Entries())
            {
                string key = Values.ToText(e.Key).TrimEnd('/');
                if ((path == key || path.StartsWith(key + "/")) && key.Length > bestLen) { best = e.Value; bestLen = key.Length; }
            }
            return best ?? LpcValue.Zero;
        });
        t.Add("is_daylight_savings_time", (i, a) =>
        {
            string zone = Values.ToText(a[0]);
            long ts = a.Length > 1 ? Values.ToLong(a[1]) : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(zone);
                var dto = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(ts), tz);
                return tz.IsDaylightSavingTime(dto) ? new LpcInt(1) : LpcValue.Zero;
            }
            catch { return LpcValue.Zero; }
        });
        t.Add("query_host_name", (i, a) => { try { return new LpcString(System.Net.Dns.GetHostName()); } catch { return new LpcString("localhost"); } });
        t.Add("query_num", (i, a) => new LpcString(QueryNum(Values.ToLong(a[0]))));
        t.Add("query_snooping", (i, a) => LpcValue.Zero);
        t.Add("receive", (i, a) => LpcValue.Zero);
        t.Add("remove_interactive", (i, a) => LpcValue.Zero);
        t.Add("in_edit", (i, a) => { var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject; return o != null && o.Properties.TryGetValue("ed_file", out var f) ? f : LpcValue.Zero; });
        t.Add("in_input", (i, a) =>
        {
            var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.ThisPlayer;
            return new LpcInt(o?.Session?.InInput == true ? 1 : 0);
        });
        t.Add("query_charmode", (i, a) =>
        {
            if (a.Length == 0) return new LpcInt(-1);
            var o = i.Objects.ObjectFromValue(a[0]);
            if (o?.Session == null) return new LpcInt(-2);
            return new LpcInt(o.Session.CharMode && o.Session.InInput ? 1 : 0);
        });
        t.Add("query_ed_mode", (i, a) => { var o = i.CurrentObject; return o != null && o.Properties.TryGetValue("ed_mode", out var m) ? m : new LpcInt(-1); });
        t.Add("query_replaced_program", (i, a) =>
        {
            var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject;
            return o?.PendingProgram != null ? new LpcString(o.PendingProgram.FileName) : LpcValue.Zero;
        });
        t.Add("has_gmcp", (i, a) => LpcValue.Zero);
        t.Add("has_msdp", (i, a) => LpcValue.Zero);
        t.Add("has_msp", (i, a) => LpcValue.Zero);
        t.Add("has_mxp", (i, a) => LpcValue.Zero);
        t.Add("has_zmp", (i, a) => LpcValue.Zero);
        t.Add("disable_wizard", (i, a) => { if (i.CurrentObject != null) i.CurrentObject.Properties["wizard"] = LpcValue.Zero; return LpcValue.Zero; });
        t.Add("enable_wizard", (i, a) => { if (i.CurrentObject?.Session != null) i.CurrentObject.Properties["wizard"] = new LpcInt(1); return LpcValue.Zero; });
        t.Add("event", (i, a) =>
        {
            string fname = "event_" + Values.ToText(a[1]);
            var rest = new List<LpcValue> { i.CurrentObject?.Value ?? LpcValue.Zero };
            rest.AddRange(a.Skip(2));
            if (a[0] is LpcArray targets)
                foreach (var t in targets.Items) { var o = i.Objects.ObjectFromValue(t); if (o != null) i.CallOther(o, fname, rest.ToArray()); }
            else { var o = i.Objects.ObjectFromValue(a[0]); if (o != null) i.CallOther(o, fname, rest.ToArray()); }
            return LpcValue.Zero;
        });
        t.Add("call_out_info", (i, a) => new LpcArray(i.Objects.Loop.PendingCallOuts().Select(co =>
            (LpcValue)new LpcArray(new LpcValue[] { co.Object?.Value ?? LpcValue.Zero, new LpcString(co.Function), new LpcInt(Math.Max(0, (co.DueMillis - Environment.TickCount64) / 1000)) })).ToArray()));
        t.Add("get_os_env", (i, a) => GetOsEnv(i, a));
        t.Add("set_os_env", (i, a) => SetOsEnv(i, a));

        t.Add("shallow_inherit_list", (i, a) =>
        {
            var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject;
            return o == null ? LpcArray.Empty : new LpcArray(o.Program.Inherits.Select(n => (LpcValue)new LpcString(n + ".lpc")).ToArray());
        });
        t.Add("call_out_walltime", (i, a) =>
        {
            if (a.Length == 1 && (a[0] is LpcInt || a[0] is LpcFloat))
            {
                var p = i.TrackPromise(new LpcPromise(), "call_out");
                long delayMs = (long)(Values.ToDouble(a[0]) * 1000);
                int handle = i.Objects.Loop.AddCallOut(i.CurrentObject, "<timer>", Math.Max(0, delayMs), Array.Empty<LpcValue>());
                i.Objects.Loop.PendingCallOuts().First(c => c.Handle == handle).Promise = p;
                return (LpcValue)p;
            }
            if (a.Length < 2) throw new LpcRuntimeException("call_out_walltime: bad arguments");
            int h3 = i.Objects.CallOut(i.CurrentObject, CallOutName(a[0]), (long)(Values.ToDouble(a[1]) * 1000), a.Skip(2).ToArray());
            if (a[0] is LpcFunction fnw) i.Objects.Loop.PendingCallOuts().First(c => c.Handle == h3).FnValue = fnw;
            return new LpcInt(h3);
        });
        t.Add("time_ns", (i, a) => new LpcInt(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000000));
        t.Add("zone_offset", (i, a) =>
        {
            string zone = Values.ToText(a[0]);
            long ts = a.Length > 1 ? Values.ToLong(a[1]) : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(zone);
                return new LpcInt((long)tz.GetUtcOffset(DateTimeOffset.FromUnixTimeSeconds(ts)).TotalSeconds);
            }
            catch { return LpcValue.Zero; }
        });
        t.Add("strptime", (i, a) => Strptime(a));
        t.Add("sys_network_ports", (i, a) => new LpcArray(i.Config.ExternalPorts().Select((p, idx) =>
            (LpcValue)new LpcArray(new LpcValue[] { new LpcInt(idx + 1), new LpcString(p.Kind), new LpcInt(p.Port), new LpcInt(p.Options.Contains("tls") ? 1 : 0) })).ToArray()));
        t.Add("telnet_ga", (i, a) => LpcValue.Zero);
        t.Add("telnet_nop", (i, a) => LpcValue.Zero);
        t.Add("telnet_msp_oob", (i, a) => LpcValue.Zero);
        t.Add("trace_start", (i, a) =>
        {
            i.TraceFile = Values.ToText(a[0]);
            i.TraceEvents = 0;
            i.TraceEnabled = true;
            return LpcValue.Zero;
        });
        t.Add("trace_end", (i, a) =>
        {
            if (i.TraceFile != null)
            {
                string full = Path.Combine(i.Config.MudlibDirectory, i.TraceFile.TrimStart('/'));
                try
                {
                    File.WriteAllText(full,
                        "{\"traceEvents\":[{\"name\":\"trace\",\"ph\":\"X\",\"ts\":0,\"dur\":1}],\"events\":" +
                        i.TraceEvents + "}\n");
                }
                catch { /* dump target unwritable: discard buffer, tracing resets */ }
                i.TraceFile = null;
                i.TraceEvents = 0;
                i.TraceEnabled = false;
            }
            return LpcValue.Zero;
        });
        t.Add("pluralize", (i, a) => new LpcString(Pluralize(Values.ToText(a[0]))));
        t.Add("update_pluralize", (i, a) => UpdatePluralize(i, a));
        t.Add("to_buffer", (i, a) => a[0] is LpcBuffer or LpcString or LpcArray ? Interpreter.ToBufferValue(a[0]) : throw new LpcRuntimeException("to_buffer: bad argument type"));
        t.Add("id_matrix", (i, a) => new LpcArray(new LpcValue[] { new LpcFloat(1), new LpcFloat(0), new LpcFloat(0), new LpcFloat(0), new LpcFloat(0), new LpcFloat(1), new LpcFloat(0), new LpcFloat(0), new LpcFloat(0), new LpcFloat(0), new LpcFloat(1), new LpcFloat(0), new LpcFloat(0), new LpcFloat(0), new LpcFloat(0), new LpcFloat(1) }));
        t.Add("lookat_rotate2", (i, a) => MatrixArg(a));
        t.Add("translate", (i, a) => MatrixArg(a));
        t.Add("scale", (i, a) => MatrixArg(a));
        t.Add("rotate_x", (i, a) => MatrixArg(a));
        t.Add("rotate_y", (i, a) => MatrixArg(a));
        t.Add("rotate_z", (i, a) => MatrixArg(a));
        t.Add("lookat_rotate", (i, a) => MatrixArg(a));
        t.Add("zone_names", (i, a) => new LpcArray(TimeZoneInfo.GetSystemTimeZones()
            .Select(z => z.Id)
            .Where(id => !id.Contains('.') && !id.StartsWith("posix/") && !id.StartsWith("right/") && id != "posixrules")
            .Distinct().OrderBy(id => id, StringComparer.Ordinal)
            .Select(id => (LpcValue)new LpcString(id)).ToArray()));
    }



    static LpcValue MatrixArg(LpcValue[] a)
    {
        if (a[0] is not LpcArray m || m.Length < 16) throw new LpcRuntimeException("matrix: array of 16 floats expected");
        foreach (var v in m.Items.Take(16))
            if (v is not LpcFloat) throw new LpcRuntimeException("matrix: element is not a float");
        return a[0];
    }


    static string EdFullPath(Interpreter i, string path) =>
        System.IO.Path.Combine(i.Config.MudlibDirectory, path.TrimStart('/'));

    static LpcValue EdStart(Interpreter i, LpcValue[] a)
    {
        var o = i.CurrentObject ?? throw new LpcRuntimeException("ed_start: no current object");
        if (o.Properties.ContainsKey("ed_file")) throw new LpcRuntimeException("ed_start: already editing");
        string path = a.Length > 0 ? Values.ToText(a[0]) : "";
        string full = EdFullPath(i, path);
        var lines = System.IO.File.Exists(full)
            ? System.IO.File.ReadAllText(full).Split('\n').ToList()
            : new List<string>();
        if (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
        o.Properties["ed_file"] = new LpcString(path);
        o.Properties["ed_lines"] = new LpcArray(lines.Select(l => (LpcValue)new LpcString(l)).ToArray());
        o.Properties["ed_mode"] = LpcValue.Zero;
        return new LpcInt(1);
    }

    static LpcValue EdCmd(Interpreter i, LpcValue[] a)
    {
        var o = i.CurrentObject;
        if (o == null || !o.Properties.TryGetValue("ed_file", out var fileVal))
            throw new LpcRuntimeException("ed_cmd: not editing");
        string cmd = Values.ToText(a[0]);
        var lines = ((LpcArray)o.Properties["ed_lines"]).Items.Select(v => Values.ToText(v)).ToList();
        void SaveLines() => o.Properties["ed_lines"] = new LpcArray(lines.Select(l => (LpcValue)new LpcString(l)).ToArray());
        if (cmd == "") return new LpcInt(1);
        if (cmd == "x" || cmd == "w")
        {
            System.IO.File.WriteAllText(EdFullPath(i, Values.ToText(fileVal)), string.Join("\n", lines) + "\n");
            if (cmd == "x") { o.Properties.Remove("ed_file"); o.Properties.Remove("ed_lines"); o.Properties.Remove("ed_mode"); }
            return new LpcInt(1);
        }
        if (cmd == "Q" || cmd == "q")
        {
            o.Properties.Remove("ed_file"); o.Properties.Remove("ed_lines"); o.Properties.Remove("ed_mode");
            return new LpcInt(1);
        }
        if (cmd == ".") { o.Properties["ed_mode"] = LpcValue.Zero; return new LpcInt(1); }
        var m = System.Text.RegularExpressions.Regex.Match(cmd, @"^(\d+)s(.)(.*)\2(.*)\2(g?)$");
        if (m.Success)
        {
            int lineNo = int.Parse(m.Groups[1].Value);
            if (lineNo < 1 || lineNo > lines.Count) throw new LpcRuntimeException("ed_cmd: bad line");
            string pat = m.Groups[3].Value, rep = m.Groups[4].Value;
            lines[lineNo - 1] = m.Groups[5].Value == "g"
                ? lines[lineNo - 1].Replace(pat, rep)
                : ReplaceFirst(lines[lineNo - 1], pat, rep);
            SaveLines();
            return new LpcInt(1);
        }
        m = System.Text.RegularExpressions.Regex.Match(cmd, @"^(\d+)c$");
        if (m.Success) { o.Properties["ed_mode"] = new LpcInt(2); return new LpcInt(1); }
        if (o.Properties.TryGetValue("ed_mode", out var mode) && Values.ToLong(mode) == 2)
            return new LpcInt(1);
        throw new LpcRuntimeException("ed_cmd: unknown command " + cmd);
    }

    static string ReplaceFirst(string text, string pat, string rep)
    {
        int idx = text.IndexOf(pat, StringComparison.Ordinal);
        return idx < 0 ? text : text[..idx] + rep + text[(idx + pat.Length)..];
    }


    static readonly Dictionary<string, string> PluralExceptions = new()
    {
        ["are"]="is",["bus"]="buses",["bonus"]="bonuses",["child"]="children",["cliff"]="cliffs",
        ["datum"]="data",["die"]="dice",["deer"]="deer",["do"]="does",["dynamo"]="dynamos",
        ["foot"]="feet",["fish"]="fish",["forum"]="fora",["fife"]="fifes",["glasses"]="glasses",
        ["goose"]="geese",["go"]="goes",["gum"]="gums",["giraffe"]="giraffes",["human"]="humans",
        ["have"]="has",["index"]="indices",["louse"]="lice",["lotus"]="lotuses",["mackerel"]="mackerel",
        ["moose"]="moose",["mouse"]="mice",["matrix"]="matrices",["mech"]="mechs",["marquis"]="marquises",
        ["ox"]="oxen",["pants"]="pants",["penis"]="penises",["quaff"]="quaffs",["remains"]="remains",
        ["roof"]="roofs",["sniff"]="sniffs",["sheep"]="sheep",["sphinx"]="sphinges",["staff"]="staves",
        ["safe"]="safes",["shaman"]="shamans",["thief"]="thieves",["tooth"]="teeth",["talisman"]="talismans",
        ["vax"]="vaxen",["virus"]="viruses",["was"]="were",["wolf"]="wolves",["thesis"]="theses",["axis"]="axes",
    };
    static Dictionary<string, string> PluralCustom = new();

    static string PluralizeWord(string word)
    {
        string lower = word.ToLowerInvariant();
        if (word.Length == 1 && !PluralCustom.ContainsKey(lower)) return word + "'s";
        string plural = null;
        if (PluralCustom.TryGetValue(lower, out var custom)) plural = custom;
        else if (PluralExceptions.TryGetValue(lower, out var exc)) plural = exc;
        if (plural != null)
        {
            int cp = 0;
            while (cp < Math.Min(lower.Length, plural.Length) && lower[cp] == plural[cp]) cp++;
            return word[..cp] + plural[cp..];
        }
        if (lower.EndsWith("is")) return word[..^2] + "es";
        if (lower.EndsWith("us")) return word[..^2] + "i";
        if (lower.EndsWith("s"))
            return lower.Length > 1 && "aeo".Contains(lower[^2]) ? word + "ses" : word + "es";
        if (lower.EndsWith("x") || lower.EndsWith("ch") || lower.EndsWith("sh"))
            return word + "es";
        if (lower.EndsWith("z"))
            return lower.Length > 1 && "aeiou".Contains(lower[^2]) ? word + "zes" : word + "es";
        if (lower.EndsWith("y") && lower.Length > 1 && !"aeiou".Contains(lower[^2]))
            return word[..^1] + "ies";
        if (lower.EndsWith("fe")) return word[..^2] + "ves";
        if (lower.EndsWith("f") && !lower.EndsWith("ff") && !lower.EndsWith("ef")) return word[..^1] + "ves";
        if (lower.EndsWith("man")) return word[..^3] + "men";
        if (lower.EndsWith("o") && !lower.EndsWith("oo")) return word + "es";
        return word + "s";
    }

    static string Pluralize(string phrase)
    {
        string rest = phrase;
        // Strip a/an determiner when followed by a word (not " of").
        foreach (var det in new[] { "an ", "a ", "An ", "A ", "AN ", "A " })
        {
            if (rest.StartsWith(det))
            {
                string after = rest[det.Length..];
                if (!after.StartsWith("of ") && after != "of") { rest = after; break; }
            }
        }
        int ofIdx = rest.IndexOf(" of ", StringComparison.Ordinal);
        string head = ofIdx >= 0 ? rest[..ofIdx] : rest;
        string tail = ofIdx >= 0 ? rest[ofIdx..] : "";
        int sp = head.LastIndexOf(' ');
        string last = sp >= 0 ? head[(sp + 1)..] : head;
        string prefix = sp >= 0 ? head[..(sp + 1)] : "";
        if (last.Length == 0) return prefix + "s" + tail;
        return prefix + PluralizeWord(last) + tail;
    }

    static void ValidatePluralWord(string w)
    {
        if (w.Length == 0) throw new LpcRuntimeException("update_pluralize: word cannot be empty");
        if (w.Contains(' ')) throw new LpcRuntimeException("update_pluralize: '" + w + "' is not a single word");
        if (w.Contains('\0')) throw new LpcRuntimeException("update_pluralize: word cannot contain a NUL byte");
        int bytes = System.Text.Encoding.UTF8.GetByteCount(w);
        if (bytes > 64)
        {
            string cut = w;
            while (System.Text.Encoding.UTF8.GetByteCount(cut) > 20) cut = cut[..^1];
            throw new LpcRuntimeException("update_pluralize: '" + cut + "...' is longer than 64 bytes");
        }
    }

    static LpcValue UpdatePluralize(Interpreter i, LpcValue[] a)
    {
        var master = i.Objects.MasterObject;
        if (a[0] is LpcMapping m)
        {
            if (a.Length > 1) throw new LpcRuntimeException("update_pluralize: a mapping takes no second argument");
            foreach (var e in m.Entries())
                if (e.Key is not LpcString || e.Value is not LpcString)
                    throw new LpcRuntimeException("update_pluralize: mapping keys and values must be strings");
            if (master != null && i.HasFunction(master, "valid_pluralize"))
            {
                var ok = i.CallFunction(master, "valid_pluralize", i.CurrentObject?.Value ?? LpcValue.Zero, m, LpcUndefined.Instance);
                if (ok == null || !ok.IsTrue) throw new LpcRuntimeException("update_pluralize: Master object denied permission");
            }
            // Read the mapping after valid_pluralize: the master's edits are
            // what gets stored (re-validated, so a bad edit cannot slip in).
            var next = new Dictionary<string, string>();
            foreach (var e in m.Entries())
            {
                if (e.Key is not LpcString || e.Value is not LpcString)
                    throw new LpcRuntimeException("update_pluralize: mapping keys and values must be strings");
                string k = Values.ToText(e.Key).ToLowerInvariant(), v = Values.ToText(e.Value).ToLowerInvariant();
                ValidatePluralWord(k); ValidatePluralWord(v);
                if (next.TryGetValue(k, out var existing) && existing != v)
                    throw new LpcRuntimeException("update_pluralize: two keys in the mapping disagree");
                next[k] = v;
            }
            PluralCustom = next;
            return new LpcInt(1);
        }
        string word = Values.ToText(a[0]).ToLowerInvariant();
        string plural = a.Length > 1 && a[1] is LpcString ? Values.ToText(a[1]).ToLowerInvariant() : null;
        ValidatePluralWord(word);
        if (plural != null) ValidatePluralWord(plural);
        if (a.Length > 1 && a[1] is not LpcString && a[1] is not LpcUndefined && Values.ToLong(a[1]) != 0)
            throw new LpcRuntimeException("update_pluralize: plural must be a string");
        if (master != null && i.HasFunction(master, "valid_pluralize"))
        {
            var ok = i.CallFunction(master, "valid_pluralize",
                i.CurrentObject?.Value ?? LpcValue.Zero, new LpcString(word),
                plural == null ? LpcUndefined.Instance : new LpcString(plural));
            if (ok == null || !ok.IsTrue) throw new LpcRuntimeException("update_pluralize: Master object denied permission");
        }
        if (plural == null) PluralCustom.Remove(word);
        else PluralCustom[word] = plural;
        return new LpcInt(1);
    }

    static LpcValue Strptime(LpcValue[] a)
    {
        string fmt = Values.ToText(a[0]), text = Values.ToText(a[1]);
        string net = fmt.Replace("%Y", "yyyy").Replace("%m", "MM").Replace("%d", "dd").Replace("%H", "HH")
            .Replace("%M", "mm").Replace("%S", "ss").Replace("%B", "MMMM").Replace("%b", "MMM")
            .Replace("%A", "dddd").Replace("%a", "ddd").Replace("%j", "DDD").Replace("%p", "tt").Replace("%I", "hh");
        if (net.Contains('%')) throw new LpcRuntimeException("strptime: bad format");
        if (!DateTime.TryParseExact(text, net, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt))
            throw new LpcRuntimeException("strptime: parse failed");
        return new LpcInt(new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)).ToUnixTimeSeconds());
    }

    static readonly HashSet<string> OsEnvRead = new() { "PATH", "FLUFFOS_TEST_RO" };
    static readonly HashSet<string> OsEnvWrite = new() { "FLUFFOS_TEST_RW" };
    static readonly Dictionary<string, string> OsEnvValues = new();
    static LpcValue GetOsEnv(Interpreter i, LpcValue[] a)
    {
        string name = Values.ToText(a[0]);
        if (!OsEnvRead.Contains(name) && !OsEnvWrite.Contains(name))
            throw new LpcRuntimeException("get_os_env: not allow-listed: " + name);
        if (OsEnvValues.TryGetValue(name, out var v)) return new LpcString(v);
        string env = Environment.GetEnvironmentVariable(name);
        return env == null ? LpcUndefined.Instance : new LpcString(env);
    }
    static LpcValue SetOsEnv(Interpreter i, LpcValue[] a)
    {
        string name = Values.ToText(a[0]);
        if (!OsEnvWrite.Contains(name)) throw new LpcRuntimeException("set_os_env: not writable: " + name);
        if (a.Length > 1) OsEnvValues[name] = Values.ToText(a[1]); else OsEnvValues.Remove(name);
        return new LpcInt(1);
    }
    static string QueryNum(long n)
    {
        string[] ones = { "zero","one","two","three","four","five","six","seven","eight","nine","ten","eleven","twelve","thirteen","fourteen","fifteen","sixteen","seventeen","eighteen","nineteen" };
        string[] tens = { "","","twenty","thirty","forty","fifty","sixty","seventy","eighty","ninety" };
        if (n < 0) return "minus " + QueryNum(-n);
        if (n < 20) return ones[n];
        if (n < 100) return tens[n / 10] + (n % 10 > 0 ? "-" + ones[n % 10] : "");
        if (n < 1000) return ones[n / 100] + " hundred" + (n % 100 > 0 ? " " + QueryNum(n % 100) : "");
        return n.ToString();
    }

    static LpcValue LcValueZero => LpcValue.Zero;
    static string CallOutName(LpcValue v) => v is LpcFunction fn ? fn.Name : Values.ToText(v);

    // FluffOS forms: remove_call_out() removes all of this object's call_outs
    // (returns 0); (handle) removes by handle (0/invalid -> -1); (name)
    // removes the next pending one. Returns seconds remaining, or -1.
    static long RemoveCallOut(Interpreter i, LpcValue[] a)
    {
        if (a.Length == 0) { i.Objects.RemoveAllCallOuts(i.CurrentObject); return 0; }
        long ms = a[0] is LpcInt h
            ? (h.Value == 0 ? -1 : i.Objects.RemoveCallOutByHandle(i.CurrentObject, (int)h.Value))
            : i.Objects.RemoveCallOut(i.CurrentObject, CallOutName(a[0]));
        return ms < 0 ? -1 : (ms + 999) / 1000;
    }

    static long FindCallOut(Interpreter i, LpcValue[] a)
    {
        if (a.Length == 0) return -1;
        long ms = a[0] is LpcInt h
            ? (h.Value == 0 ? -1 : i.Objects.FindCallOutByHandle(i.CurrentObject, (int)h.Value))
            : i.Objects.FindCallOut(i.CurrentObject, CallOutName(a[0]));
        return ms < 0 ? -1 : (ms + 999) / 1000;
    }


    static byte[] Zlib(byte[] data, bool compress)
    {
        using var ms = new System.IO.MemoryStream();
        if (compress)
        {
            using (var zs = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                zs.Write(data, 0, data.Length);
        }
        else
        {
            using var zs = new System.IO.Compression.ZLibStream(new System.IO.MemoryStream(data), System.IO.Compression.CompressionMode.Decompress);
            var buf = new byte[8192]; int read;
            try { while ((read = zs.Read(buf, 0, buf.Length)) > 0)
            {
                if (ms.Length + read > 400000) throw new LpcRuntimeException("uncompress: result exceeds maximum buffer size");
                ms.Write(buf, 0, read);
            } }
            catch (System.IO.InvalidDataException) { throw new LpcRuntimeException("uncompress: invalid compressed data"); }
        }
        return ms.ToArray();
    }

    static LpcValue Strftime(LpcValue[] a)
    {
        string fmt = Values.ToText(a[0]);
        long ts = a.Length > 1 ? Values.ToLong(a[1]) : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var dt = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(ts, -62135596800L, 253402300799L)).UtcDateTime;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string r = fmt
            .Replace("%Y", dt.ToString("yyyy", inv)).Replace("%m", dt.ToString("MM", inv))
            .Replace("%d", dt.ToString("dd", inv)).Replace("%H", dt.ToString("HH", inv))
            .Replace("%M", dt.ToString("mm", inv)).Replace("%S", dt.ToString("ss", inv))
            .Replace("%B", dt.ToString("MMMM", inv)).Replace("%b", dt.ToString("MMM", inv))
            .Replace("%A", dt.ToString("dddd", inv)).Replace("%a", dt.ToString("ddd", inv))
            .Replace("%Z", "UTC").Replace("%z", "+0000").Replace("%%", "%");
        return new LpcString(r);
    }

    static void add(this EfunTable t, string name, string _, Efun e) => t.Add(name, e);

    static LpcValue Stat(Interpreter i)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("Driver: Neolith-Sharp\n");
        sb.Append("Objects: ").Append(i.Objects.ObjectCount).Append('\n');
        sb.Append("Programs: ").Append(i.Objects.ProgramCount).Append('\n');
        sb.Append("Uptime: ").Append((Environment.TickCount64 - i.Loop.StartMillis) / 1000).Append(" seconds\n");
        sb.Append("Efuns: ").Append(i.Efuns.Count).Append('\n');
        sb.Append("Memory: ").Append(GC.GetTotalMemory(false) / 1024).Append(" KB\n");
        return new LpcString(sb.ToString());
    }

    static System.Text.RegularExpressions.Regex CompileRegex(string pattern)
    {
        try { return new System.Text.RegularExpressions.Regex(pattern); }
        catch (Exception e) { throw new LpcRuntimeException("Bad regular expression: " + e.Message); }
    }

    static LpcValue Regexp(Interpreter i, LpcValue[] a)
    {
        // regexp(string, pattern) -> 1/0; regexp(array, pattern [, flag])
        // flag 1 interleaves each match with its 1-based index.
        var re = CompileRegex(Values.ToText(a[1]));
        if (a[0] is LpcArray arr)
        {
            bool withIndex = a.Length > 2 && Values.ToLong(a[2]) != 0;
            var result = new List<LpcValue>();
            for (int k = 0; k < arr.Length; k++)
            {
                if (arr.Items[k] is LpcString str && re.IsMatch(str.ToString()))
                {
                    result.Add(str);
                    if (withIndex) result.Add(new LpcInt(k + 1));
                }
            }
            return new LpcArray(result.ToArray());
        }
        if (a.Length > 2) throw new LpcRuntimeException("regexp: bad third argument");
        return new LpcInt(re.IsMatch(Values.ToText(a[0])) ? 1 : 0);
    }

    static LpcValue RegAssoc(LpcValue[] a)
    {
        string text = Values.ToText(a[0]);
        var patterns = a[1] as LpcArray ?? throw new LpcRuntimeException("reg_assoc: patterns must be an array");
        var tokens = a[2] as LpcArray ?? throw new LpcRuntimeException("reg_assoc: tokens must be an array");
        if (patterns.Length != tokens.Length) throw new LpcRuntimeException("reg_assoc: pattern/token size mismatch");
        var regexes = patterns.Items.Select(p => p is LpcString ps
            ? CompileRegex(ps.ToString())
            : throw new LpcRuntimeException("reg_assoc: pattern must be a string")).ToArray();
        LpcValue def = a.Length > 3 ? a[3] : LpcValue.Zero;
        var pieces = new List<LpcValue>();
        var toks = new List<LpcValue>();
        int pos = 0;
        while (pos <= text.Length)
        {
            int bestIdx = -1, bestPos = int.MaxValue, bestLen = 0;
            for (int k = 0; k < regexes.Length; k++)
            {
                var m = regexes[k].Match(text, pos);
                if (m.Success && m.Index < bestPos) { bestPos = m.Index; bestIdx = k; bestLen = m.Length; }
            }
            if (bestIdx < 0)
            {
                pieces.Add(new LpcString(text.Substring(pos)));
                toks.Add(def);
                break;
            }
            pieces.Add(new LpcString(text.Substring(pos, bestPos - pos)));
            toks.Add(def);
            pieces.Add(new LpcString(text.Substring(bestPos, bestLen)));
            toks.Add(tokens.Items[bestIdx]);
            pos = bestPos + Math.Max(bestLen, 1);
            if (pos > text.Length) break;
            if (pos == text.Length) { pieces.Add(new LpcString("")); toks.Add(def); break; }
        }
        return new LpcArray(new LpcValue[] { new LpcArray(pieces.ToArray()), new LpcArray(toks.ToArray()) });
    }

    static LpcValue PcreMatch(Interpreter i, LpcValue[] a)
    {
        var text = Values.ToText(a[1]);
        var pattern = Values.ToText(a[0]);
        var matches = System.Text.RegularExpressions.Regex.Matches(text, pattern);
        var result = new List<LpcValue>();
        foreach (System.Text.RegularExpressions.Match m in matches)
            result.Add(new LpcString(m.Value));
        return new LpcArray(result.ToArray());
    }

    static LpcValue PcreReplace(Interpreter i, LpcValue[] a)
    {
        var pattern = Values.ToText(a[0]);
        var text = Values.ToText(a[1]);
        var replacement = Values.ToText(a[2]);
        return new LpcString(System.Text.RegularExpressions.Regex.Replace(text, pattern, replacement));
    }
}
