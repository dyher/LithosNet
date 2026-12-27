using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>Object lifecycle, inventory, environment and system efuns.</summary>
public static class ObjectEfuns
{
    static LpcValue Arg0(Interpreter i, LpcValue[] a) => a.Length > 0 ? a[0] : i.CurrentObject?.Value ?? LpcValue.Zero;

    public static void Register(EfunTable t)
    {
        t.Add("this_object", (i, a) => i.CurrentObject?.Value  ?? LpcValue.Zero);
        t.Add("this_player", (i, a) => i.ThisPlayer?.Value  ?? LpcValue.Zero);
        t.Add("this_interactive", (i, a) => i.ThisPlayer is { IsInteractive: true } tp ? tp.Value : LpcValue.Zero);
        t.Add("previous_object", (i, a) => i.PreviousObject?.Value  ?? LpcValue.Zero);
        t.Add("clone_object", (i, a) => i.Objects.CloneObject(Values.ToText(a[0]), i.CurrentObject, a.Skip(1).ToArray()).Value);
        t.Add("load_object", (i, a) =>
        {
            string name = i.Objects.ResolveObjectName(Values.ToText(a[0]), i.CurrentObject);
            string raw = Values.ToText(a[0]);
            string ext = raw.EndsWith(".lpc") ? ".lpc" : raw.EndsWith(".c") ? ".c" : null;
            if (i.Objects.FindObject(name) == null && i.Objects.FindSourceFileExact(name, ext) == null)
            {
                try { return i.Objects.LoadObject(raw, i.CurrentObject)?.Value ?? LpcValue.Zero; }
                catch (LpcRuntimeException e) when (e.Message.Contains("file not found")) { return LpcValue.Zero; }
            }
            return i.Objects.LoadObject(Values.ToText(a[0]), i.CurrentObject)?.Value ?? LpcValue.Zero;
        });
        t.Add("find_object", (i, a) => FindObject(i, a));
        t.Add("destruct", (i, a) => { i.Objects.Destruct(i.Objects.ObjectFromValue(Arg0(i, a))); return LpcValue.Zero; });
        t.Add("file_name", (i, a) => Arg0(i, a) is LpcObject o ? new LpcString(o.FileName) : LpcValue.Zero);
        t.Add("objectp", (i, a) => a[0] is LpcObject o && !o.Destructed ? new LpcInt(1) : LpcValue.Zero);
        t.Add("clonep", (i, a) => Arg0(i, a) is LpcObject o && o.IsClone ? new LpcInt(1) : LpcValue.Zero);
        t.Add("environment", (i, a) => EnvironmentOf(i, Arg0(i, a)));
        t.Add("move_object", (i, a) => MoveObject(i, a));
        t.Add("all_inventory", (i, a) => new LpcArray(InventoryOf(i, ObjectOf(i, Arg0(i, a)))));
        t.Add("first_inventory", (i, a) => { var inv = InventoryOf(i, ObjectOf(i, Arg0(i, a))); return inv.Length > 0 ? inv[0] : LpcValue.Zero; });
        t.Add("next_inventory", (i, a) =>
        {
            var o = ObjectOf(i, Arg0(i, a));
            var env = o?.Environment;
            if (o == null || env == null) return LpcValue.Zero;
            var inv = env.Inventory;
            int idx = inv.IndexOf(o);
            for (int k = idx + 1; k >= 0 && k < inv.Count; k++)
                if (!inv[k].Destructed) return inv[k].Value;
            return LpcValue.Zero;
        });
        t.Add("deep_inventory", (i, a) => DeepInventory(i, Arg0(i, a)));
        t.Add("present", (i, a) => Present(i, a));
        t.Add("children", (i, a) => new LpcArray(i.Objects.ClonesOf(Util.CanonicalPath(Values.ToText(a[0])) ?? Values.ToText(a[0])).Select(o => (LpcValue)o.Value).ToArray()));
        t.Add("objects", (i, a) =>
        {
            var all = i.Objects.AllObjects.Where(o => !o.Destructed).ToList();
            if (a.Length > 0 && a[0] is LpcFunction f)
                all = all.Where(o => i.CallFunctionValue(f, new LpcValue[] { o.Value }).IsTrue).ToList();
            return new LpcArray(all.Select(o => (LpcValue)o.Value).ToArray());
        });
        t.Add("users", (i, a) => new LpcArray(i.Objects.AllObjects.Where(o => o.IsInteractive).Select(o => (LpcValue)o.Value).ToArray()));
        t.Add("find_player", (i, a) => FindPlayer(i, a));
        t.Add("find_living", (i, a) => FindLiving(i, a));
        t.Add("living", (i, a) => ObjectOf(i, Arg0(i, a)) is { CommandsEnabled: true, LivingName.Length: > 0 } ? new LpcInt(1) : LpcValue.Zero);
        t.Add("interactive", (i, a) => ObjectOf(i, Arg0(i, a)) is { IsInteractive: true } ? new LpcInt(1) : LpcValue.Zero);
        t.Add("userp", (i, a) => ObjectOf(i, Arg0(i, a)) is { IsInteractive: true } ? new LpcInt(1) : LpcValue.Zero);
        t.Add("enable_commands", (i, a) =>
        {
            var o = i.CurrentObject;
            if (o != null)
            {
                o.CommandsEnabled = true;
                if (string.IsNullOrEmpty(o.LivingName)) o.LivingName = "living";
                if (a.Length > 0 && Values.ToLong(a[0]) != 0)
                    foreach (var item in o.Inventory.ToArray()) i.CallFunctionSafe(item, "init");
            }
            return LpcValue.Zero;
        });
        t.Add("disable_commands", (i, a) => { if (i.CurrentObject != null) { i.CurrentObject.CommandsEnabled = false; i.CurrentObject.Actions.RemoveAll(x => x.Owner != i.CurrentObject); } return LpcValue.Zero; });
        t.Add("set_heart_beat", (i, a) => { if (i.CurrentObject != null) i.CurrentObject.HeartBeat = (int)Values.ToLong(a[0]); return LpcValue.Zero; });
        t.Add("query_heart_beat", (i, a) => new LpcInt(ObjectOf(i, Arg0(i, a))?.HeartBeat ?? 0));
        t.Add("set_living_name", (i, a) => { var o = i.CurrentObject; if (o != null) o.LivingName = Values.ToText(a[0]); return LpcValue.Zero; });
        t.Add("livings", (i, a) => new LpcArray(i.Objects.AllObjects.Where(o => o.LivingName.Length > 0).Select(o => (LpcValue)o.Value).ToArray()));
        t.Add("shadow", (i, a) => Shadow(i, a));
        t.Add("remove_shadow", (i, a) => RemoveShadow(i, a));
        t.Add("query_shadowing", (i, a) => ObjectOf(i, Arg0(i, a))?.Shadowed?.Value ?? LpcValue.Zero);
        t.Add("set_this_player", (i, a) => { i.ThisPlayer = ObjectOf(i, a[0]); return LpcValue.Zero; });
        t.Add("say", (i, a) =>
        {
            var self = i.CurrentObject;
            var env = self?.Environment;
            if (env != null)
            {
                var exclude = new HashSet<LpcObjectInstance>();
                if (a.Length > 1 && a[1] is LpcArray ex) foreach (var v in ex.Items) { var o = ObjectOf(i, v); if (o != null) exclude.Add(o); }
                else if (a.Length > 1) { var o = ObjectOf(i, a[1]); if (o != null) exclude.Add(o); }
                var recipients = new List<LpcObjectInstance> { env };
                var queue = new Queue<LpcObjectInstance>(env.Inventory);
                while (queue.Count > 0)
                {
                    var r = queue.Dequeue();
                    if (recipients.Contains(r)) continue;
                    recipients.Add(r);
                    foreach (var inner in r.Inventory) queue.Enqueue(inner);
                }
                foreach (var ob in recipients)
                {
                    if (ob == self || exclude.Contains(ob) || ob.Destructed) continue;
                    if (ob.Session != null) ob.Session.Send(Values.ToText(a[0]));
                    else if (i.HasFunction(ob, "catch_tell")) i.CallFunctionSafe(ob, "catch_tell", a[0]);
                }
            }
            return LpcValue.Zero;
        });
        t.Add("tell_room", (i, a) =>
        {
            var room = a[0] is LpcString ? i.Objects.LoadObject(Values.ToText(a[0]), i.CurrentObject) : ObjectOf(i, a[0]);
            if (room != null)
            {
                var exclude = new HashSet<LpcObjectInstance>();
                if (a.Length > 2 && a[2] is LpcArray ex)
                    foreach (var v in ex.Items) { var o = ObjectOf(i, v); if (o != null) exclude.Add(o); }
                else if (a.Length > 2) { var o = ObjectOf(i, a[2]); if (o != null) exclude.Add(o); }
                foreach (var ob in room.Inventory.ToArray())
                {
                    if (exclude.Contains(ob) || !ob.CommandsEnabled) continue;
                    if (ob.Session != null) ob.Session.Send(Values.ToText(a[1]));
                    else if (i.HasFunction(ob, "catch_tell")) i.CallFunctionSafe(ob, "catch_tell", a[1]);
                }
            }
            return LpcValue.Zero;
        });
        t.Add("tell_object", (i, a) =>
        {
            var ob = ObjectOf(i, a[0]);
            if (ob != null)
            {
                if (ob.Session != null) ob.Session.Send(Values.ToText(a[1]));
                else if (i.HasFunction(ob, "catch_tell")) i.CallFunctionSafe(ob, "catch_tell", a[1]);
            }
            return LpcValue.Zero;
        });
        t.Add("write", (i, a) => { i.Write(Values.ToText(a[0])); return LvalueZero; });
        t.Add("message", (i, a) => { i.Write(Values.ToText(a[1])); return LvalueZero; });
        t.Add("shout", (i, a) => LvalueZero);
        t.Add("shutdown", (i, a) => { i.Shutdown((int)Values.ToLong(a[0])); return LvalueZero; });
        t.Add("uptime", (i, a) => new LpcInt((Environment.TickCount64 - i.Loop.StartMillis) / 1000));
        t.Add("time", (i, a) => new LpcInt(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        t.Add("ctime", (i, a) => new LpcString(DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(a.Length > 0 ? Values.ToLong(a[0]) : DateTimeOffset.UtcNow.ToUnixTimeSeconds(), -62135596800L, 253402300799L)).UtcDateTime.ToString("ddd MMM d HH:mm:ss yyyy")));
        t.Add("localtime", (i, a) => LocalTime(a.Length > 0 ? Values.ToLong(a[0]) : DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        t.Add("get_config", (i, a) => GetConfig(i, a));
        t.Add("set_config", (i, a) =>
        {
            long slot = Values.ToLong(a[0]);
            if (slot < 0 || slot > 1000) throw new LpcRuntimeException("set_config: slot out of range");
            long v = a.Length > 1 ? Values.ToLong(a[1]) : 0;
            switch (slot)
            {
                case 258: i.Config.TimeToCleanUp = (int)v; break;
                case 259: i.Config.TimeToReset = (int)v; break;
                case 264: i.Config.MaxEvalCost = (int)v; i.MaxEvalCost = v; break;
                case 266: i.Config.MaxCallDepth = (int)v; break;
                case 267: i.Config.MaxArraySize = (int)v; break;
                case 269: i.Config.MaxMappingSize = (int)v; break;
                case 270: i.Config.MaxStringLength = (int)v; break;
                case 282: i.Config.SaneExplodeString = v != 0; break;
                case 283: i.Config.ReversibleExplodeString = v != 0; break;
                case 289: i.Config.MudlibErrorHandler = v != 0; break;
                case 306: i.Config.OldRangeBehavior = v != 0; break;
                case 11: i.Config.DefaultErrorMessage = Values.ToText(a[1]); break;
                case 12: i.Config.DefaultFailMessage = Values.ToText(a[1]); break;
            }
            return LpcValue.Zero;
        });
        t.Add("query_verb", (i, a) => i.CurrentVerb != null ? new LpcString(i.CurrentVerb) : LpcValue.Zero);
        t.Add("query_idle", (i, a) => new LpcInt(0));
        t.Add("set_euid", (i, a) => { var o = ObjectOf(i, a[0]); if (o != null) o.Euid = Values.ToText(a[1]); return LpcValue.Zero; });
        t.Add("set_uid", (i, a) => { var o = ObjectOf(i, a[0]); if (o != null) o.Uid = Values.ToText(a[1]); return LpcValue.Zero; });
        t.Add("geteuid", (i, a) => { var e = ObjectOf(i, Arg0(i, a))?.Euid; return string.IsNullOrEmpty(e) ? LpcValue.Zero : new LpcString(e); });
        t.Add("getuid", (i, a) => { var e = ObjectOf(i, Arg0(i, a))?.Uid; return string.IsNullOrEmpty(e) ? LpcValue.Zero : new LpcString(e); });
        t.Add("seteuid", (i, a) => { if (i.CurrentObject == null) return LpcValue.Zero; i.CurrentObject.Euid = a.Length > 0 && a[0] is LpcString ? Values.ToText(a[0]) : ""; return new LpcInt(1); });
        t.Add("export_uid", (i, a) => { var o = ObjectOf(i, a[0]); var e = i.CurrentObject?.Euid; if (o == null || string.IsNullOrEmpty(e)) return LpcValue.Zero; o.Uid = e; o.Euid = e; return new LpcInt(1); });
        t.Add("geteuid_obj", (i, a) => new LpcString(ObjectOf(i, a[0])?.Euid ?? ""));
        t.Add("dumpallobj", (i, a) => DumpAllObjects(i));
        t.Add("reload_object", (i, a) => ReloadObject(i, a));
        t.Add("replaceable", (i, a) => new LpcInt(1));
        t.Add("recompile_object", (i, a) => { var o = a.Length > 0 ? i.Objects.ObjectFromValue(a[0]) : i.CurrentObject; if (o == null) return LpcValue.Zero; return new LpcInt(i.Objects.RecompileObject(o)); });
        t.Add("replace_program", (i, a) => ReplaceProgram(i, a));
        t.Add("origin", (i, a) => new LpcString(i.CurrentOrigin));
        t.Add("input_to", (i, a) => InputTo(i, a));
        t.Add("get_char", (i, a) => GetChar(i, a));
        t.Add("remove_get_char", (i, a) =>
        {
            var target = a.Length > 0 ? ObjectOf(i, a[0]) : i.ThisPlayer;
            if (target?.Session == null) return new LpcInt(a.Length > 0 ? -2 : -3);
            return new LpcInt(target.Session.CancelInput() ? 1 : -1);
        });
        t.Add("exec", (i, a) =>
        {
            // exec(new_ob, old_ob): move the interactive session to new_ob.
            var newOb = ObjectOf(i, a[0]);
            var oldOb = a.Length > 1 ? ObjectOf(i, a[1]) : i.ThisPlayer;
            var session = oldOb?.Session;
            if (newOb == null || session == null) return LpcValue.Zero;
            session.UserObject = newOb;
            newOb.Session = session;
            newOb.IsInteractive = true;
            if (oldOb != null) { oldOb.Session = null; oldOb.IsInteractive = false; }
            i.ThisPlayer = newOb;
            return new LpcInt(1);
        });
        // Non-interactive objects have no address: FluffOS returns 0, not "".
        t.Add("query_ip_number", (i, a) => ObjectOf(i, Arg0(i, a))?.Session?.Address is string addr ? new LpcString(addr) : LpcValue.Zero);
        t.Add("query_ip_name", (i, a) => ObjectOf(i, Arg0(i, a))?.Session?.Address is string addr ? new LpcString(addr) : LpcValue.Zero);
        t.Add("query_ip_port", (i, a) => new LpcInt(ObjectOf(i, Arg0(i, a))?.Session?.Port ?? 0));
        t.Add("request_term_type", (i, a) => LpcValue.Zero);
        t.Add("add_action", (i, a) => AddAction(i, a));
        t.Add("remove_action", (i, a) => RemoveAction(i, a));
        t.Add("shutdown", (i, a) => { i.Shutdown((int)Values.ToLong(a[0])); return LvalueZero; });
        t.Add("notify_fail", (i, a) => i.SetNotifyFail(Values.ToText(a[0])));
        t.Add("query_notify_fail", (i, a) => i.ThisPlayer?.Session != null && i.NotifyFail != null ? new LpcString(i.NotifyFail) : LpcValue.Zero);
        t.Add("set_prompt", (i, a) => { if (i.CurrentObject?.Session != null) i.CurrentObject.Session.Prompt = Values.ToText(a[0]); return LpcValue.Zero; });
        t.Add("set_hide", (i, a) => { if (i.CurrentObject != null) i.CurrentObject.Hidden = a.Length == 0 || Values.ToLong(a[0]) != 0; return LpcValue.Zero; });
        t.Add("snoop", (i, a) => LpcValue.Zero);
        t.Add("query_snoop", (i, a) => LpcValue.Zero);
        t.Add("set_author", (i, a) => LpcValue.Zero);
        t.Add("dump_file_descriptors", (i, a) => LpcValue.Zero);
        t.Add("rusage", (i, a) =>
        {
            var m = new LpcMapping();
            long utime = 0, stime = 0, maxrss = 0;
            try {
                var proc = System.Diagnostics.Process.GetCurrentProcess();
                utime = (long)proc.UserProcessorTime.TotalMilliseconds;
                stime = (long)proc.PrivilegedProcessorTime.TotalMilliseconds;
                maxrss = proc.PeakWorkingSet64 / 1024;
            } catch { /* Android/restricted platforms: report zeros */ }
            m[new LpcString("utime")] = new LpcInt(Math.Max(utime, 1));
            m[new LpcString("stime")] = new LpcInt(stime);
            m[new LpcString("maxrss")] = new LpcInt(maxrss);
            m[new LpcString("minflt")] = LpcValue.Zero;
            m[new LpcString("majflt")] = LpcValue.Zero;
            m[new LpcString("inblock")] = LpcValue.Zero;
            m[new LpcString("oublock")] = LpcValue.Zero;
            m[new LpcString("msgsnd")] = LpcValue.Zero;
            m[new LpcString("msgrcv")] = LpcValue.Zero;
            m[new LpcString("nsignals")] = LpcValue.Zero;
            m[new LpcString("nvcsw")] = LpcValue.Zero;
            m[new LpcString("nivcsw")] = LpcValue.Zero;
            return m;
        });
        t.Add("memory_info", (i, a) =>
        {
            long total = GC.GetTotalMemory(false) + 1_000_000;
            if (a.Length == 0) return new LpcInt(total);
            var o = ObjectOf(i, a[0]);
            long perObject = 4096 + (o?.Variables.Length ?? 0) * 64L;
            return new LpcInt(Math.Min(perObject, total - 1));
        });
        t.Add("debug_info", (i, a) => LpcValue.Zero);
        t.Add("swap", (i, a) => LpcValue.Zero);
        t.Add("remove", (i, a) => LpcValue.Zero);
        t.Add("reset", (i, a) => LpcValue.Zero);
        t.Add("apply", (i, a) => ArrayEfuns.Apply(i, a[0], a.Skip(1).ToArray()));
        t.Add("evaluate", (i, a) => a[0] is LpcFunction || a[0] is LpcArray ? ArrayEfuns.Apply(i, a[0], a.Skip(1).ToArray()) : a[0]);
        t.Add("bind", (i, a) =>
        {
            if (a[0] is not LpcFunction f || !((f.Name.StartsWith("__expr") && !f.Name.StartsWith("__exprnb")) || f.Name.StartsWith("__lambda") || i.Efuns.IsEfun(f.Name)))
                throw new LpcRuntimeException("bind: function is not bindable");
            var owner = a.Length > 1 ? ObjectOf(i, a[1]) : null;
            if (owner == null) throw new LpcRuntimeException("bind: bad owner object");
            var master = i.Objects.MasterObject;
            if (master != null && i.HasFunction(master, "valid_bind"))
            {
                var ok = i.CallFunction(master, "valid_bind",
                    i.CurrentObject?.Value ?? LpcValue.Zero,
                    f.Owner ?? LpcValue.Zero, owner.Value);
                if (ok == null || ok is LpcPromise || !ok.IsTrue) throw new LpcRuntimeException("bind: Master object denied permission");
                if (owner.Destructed) throw new LpcRuntimeException("bind: owner destructed during valid_bind");
            }
            return new LpcFunction(owner.Value, f.Name, owner.Value, f.BoundArgs) { CodeProgram = f.CodeProgram, IsBoundCopy = true };
        });
        t.Add("functionp", (i, a) => a[0] is LpcFunction ? new LpcInt(1) : LpcValue.Zero);
        t.Add("lambda", (i, a) => a[0]);
        t.Add("call_other", (i, a) =>
        {
            string fname; LpcValue[] rest;
            if (a[1] is LpcArray spec && spec.Length > 0) { fname = Values.ToText(spec.Items[0]); rest = spec.Items.Skip(1).Concat(a.Skip(2)).ToArray(); }
            else if (a[1] is LpcString) { fname = Values.ToText(a[1]); rest = a.Skip(2).ToArray(); }
            else throw new LpcRuntimeException("Bad argument type: string expected for call_other function name");
            if (a[0] is LpcArray targets)
                return new LpcArray(targets.Items.Select(t => { var oo = ObjectOf(i, t); return oo == null ? LpcUndefined.Instance : i.CallOther(oo, fname, rest); }).ToArray());
            var o = ObjectOf(i, a[0]);
            if (o == null) throw new LpcRuntimeException("call_other on non-object");
            return i.CallOther(o, fname, rest);
        });
        t.Add("new", (i, a) => i.InvokeEfun("new", a));
    }

    static LpcValue LvalueZero => LpcValue.Zero;

    static LpcObjectInstance ObjectOf(Interpreter i, LpcValue v)
    {
        var o = i.Objects.ObjectFromValue(v);
        if (o != null) return o;
        if (v is LpcString str)
        {
            string name = i.Objects.ResolveObjectName(str.ToString(), i.CurrentObject);
            try { return i.Objects.FindObject(name) ?? i.Objects.LoadObject(name, i.CurrentObject); } catch { return null; }
        }
        return null;
    }

    static LpcValue FindObject(Interpreter i, LpcValue[] a)
    {
        string name = i.Objects.ResolveObjectName(Values.ToText(a[0]), i.CurrentObject);
        var o = i.Objects.FindObject(name);
        if ((o == null || o.Destructed) && a.Length > 1 && a[1].IsTrue && i.Objects.FindSourceFile(name) != null)
            o = i.Objects.LoadObject(name, i.CurrentObject);
        return o == null || o.Destructed ? LpcValue.Zero : o.Value;
    }

    static LpcValue EnvironmentOf(Interpreter i, LpcValue v)
    {
        var o = ObjectOf(i, v);
        return o?.Environment?.Value ?? LpcValue.Zero;
    }

    static LpcValue MoveObject(Interpreter i, LpcValue[] a)
    {
        // move_object(dest) moves this_object; move_object(ob, dest) moves ob.
        LpcObjectInstance target, dest;
        if (a.Length > 1) { target = ObjectOf(i, a[0]); dest = ObjectOf(i, a[1]); }
        else { target = i.CurrentObject; dest = ObjectOf(i, a[0]); }
        if (target == null) throw new LpcRuntimeException("move_object: bad target");
        if (dest == null) throw new LpcRuntimeException("move_object: destination does not exist");
        if (target.Destructed) throw new LpcRuntimeException("move_object: object is destructed");
        for (var p = dest; p != null; p = p.Environment)
            if (p == target) throw new LpcRuntimeException("move_object: cannot move into self/descendant");
        target.Environment?.Inventory.Remove(target);
        target.Environment = dest;
        dest?.Inventory.Insert(0, target);
        if (dest != null && dest.CommandsEnabled) i.CallFunctionSafe(target, "init");
        if (target.CommandsEnabled && dest != null) i.CallFunctionSafe(dest, "init");
        return LpcValue.Zero;
    }

    static LpcValue[] InventoryOf(Interpreter i, LpcObjectInstance container)
    {
        container ??= i.CurrentObject;
        if (container == null) return Array.Empty<LpcValue>();
        return container.Inventory.Where(o => !o.Destructed).Select(o => (LpcValue)o.Value).ToArray();
    }

    static LpcValue DeepInventory(Interpreter i, LpcValue v)
    {
        var result = new List<LpcValue>();
        var seen = new HashSet<LpcObjectInstance>();
        void Walk(LpcObjectInstance o)
        {
            if (!seen.Add(o)) return;
            foreach (var inv in InventoryOf(i, o))
            {
                result.Add(inv);
                var child = i.Objects.ObjectFromValue(inv);
                if (child != null) Walk(child);
            }
        }
        var root = ObjectOf(i, v);
        if (root != null) Walk(root);
        return new LpcArray(result.ToArray());
    }

    static LpcValue Present(Interpreter i, LpcValue[] a)
    {
        var container = a.Length > 1 && a[1] is LpcObject ? ObjectOf(i, a[1]) : null;
        if (a[0] is LpcObject)
        {
            var ob = ObjectOf(i, a[0]);
            if (ob == null) return LpcValue.Zero;
            if (container != null) return ob.Environment == container ? ob.Value : LpcValue.Zero;
            // In this_object's inventory, or a sibling: return the parent.
            if (ob.Environment == i.CurrentObject || (i.CurrentObject?.Environment != null && ob.Environment == i.CurrentObject.Environment))
                return ob.Environment.Value;
            return LpcValue.Zero;
        }
        string name = Values.ToText(a[0]);
        int nth = 1;
        var m = System.Text.RegularExpressions.Regex.Match(name, @"^(.*) ([0-9]+)$");
        if (m.Success) { name = m.Groups[1].Value; nth = int.Parse(m.Groups[2].Value); }
        var scopes = new List<LpcObjectInstance>();
        if (container != null) scopes.Add(container);
        else
        {
            if (i.CurrentObject != null) scopes.Add(i.CurrentObject);
            if (i.CurrentObject?.Environment != null) scopes.Add(i.CurrentObject.Environment);
        }
        int totalSeen = 0;
        foreach (var scope in scopes)
        {
            int seen = 0;
            foreach (var ob in scope.Inventory.ToList())
            {
                if (ob.Destructed) continue;
                LpcValue r;
                if (i.HasFunction(ob, "id"))
                    r = i.CallFunctionSafe(ob, "id", new LpcString(name));
                else
                {
                    var (handled, value) = i.Hooks.FireApplyMiss(i, ob, "id", new LpcValue[] { new LpcString(name) });
                    r = handled ? value : null;
                }
                if (r != null && r is not LpcPromise && r.IsTrue && ++seen == nth) return ob.Value;
            }
            totalSeen += seen;
            if (i.CurrentObject == null || i.CurrentObject.Destructed) return LpcValue.Zero;
        }
        // No container: the environment itself answers id() last.
        var env = container == null ? i.CurrentObject?.Environment : null;
        if (env != null && !env.Destructed && i.HasFunction(env, "id"))
        {
            var r = i.CallFunctionSafe(env, "id", new LpcString(name));
            if (i.CurrentObject == null || i.CurrentObject.Destructed || env.Destructed) return LpcValue.Zero;
            if (r != null && r is not LpcPromise && r.IsTrue && totalSeen + 1 == nth) return env.Value;
        }
        return LpcValue.Zero;
    }

    static LpcValue FindPlayer(Interpreter i, LpcValue[] a)
    {
        string name = Values.ToText(a[0]);
        foreach (var o in i.Objects.AllObjects)
            if (o.IsInteractive && o.ObjectName.Contains(name)) return o.Value;
        return LpcValue.Zero;
    }

    static LpcValue AddAction(Interpreter i, LpcValue[] a)
    {
        var o = i.CurrentObject;
        if (o == null || a.Length < 2) return LpcValue.Zero;
        int flag = a.Length > 2 ? (int)Values.ToLong(a[2]) : 0;
        var verbs = a[1] is LpcArray arr ? arr.Items.Select(v => Values.ToText(v)) : new[] { Values.ToText(a[1]) };
        var host = o.Environment != null && o.Environment.CommandsEnabled ? o.Environment : o;
        foreach (var verb in verbs) host.Actions.Add((verb, a[0], o, flag));
        return LpcValue.Zero;
    }

    static LpcValue RemoveAction(Interpreter i, LpcValue[] a)
    {
        var o = i.CurrentObject;
        if (o == null) return LpcValue.Zero;
        string verb = a.Length > 1 ? Values.ToText(a[1]) : null;
        int before = o.Actions.Count;
        o.Actions.RemoveAll(x => (verb == null || x.Verb == verb) &&
            (a[0] is LpcString fs ? x.Fn is LpcString xs && xs.ToString() == fs.ToString() : x.Fn == a[0]));
        return new LpcInt(before - o.Actions.Count > 0 ? 1 : 0);
    }

    public static LpcValue Commands(Interpreter i, LpcValue[] a)
    {
        var o = a.Length > 0 ? ObjectOf(i, a[0]) : i.CurrentObject;
        if (o == null) return LpcArray.Empty;
        return new LpcArray(o.Actions.Select(x => (LpcValue)new LpcArray(new LpcValue[]
        {
            new LpcString(x.Verb), new LpcInt(x.Flag), x.Owner.Value,
            new LpcString(x.Fn is LpcString fs ? fs.ToString() : "<function>"),
        })).ToArray());
    }

    public static LpcValue Command(Interpreter i, LpcValue[] a)
    {
        var o = i.CurrentObject;
        if (o == null) return LpcValue.Zero;
        string input = Values.ToText(a[0]).Trim();
        int sp = input.IndexOf(' ');
        string verb = sp < 0 ? input : input.Substring(0, sp);
        string arg = sp < 0 ? "" : input.Substring(sp + 1).Trim();
        var sources = new List<LpcObjectInstance> { o };
        if (o.Environment != null) { sources.Add(o.Environment); sources.AddRange(o.Environment.Inventory); }
        sources.AddRange(o.Inventory);
        sources = sources.Distinct().ToList();
        foreach (var src in sources)
        {
            // Newest sentence first (FluffOS keeps actions at the front).
            for (int ai = src.Actions.Count - 1; ai >= 0; ai--)
            {
                var act = src.Actions[ai];
                // Empty-verb catch-all (command_hook) only applies to the
                // living object that registered it, not bystanders.
                if (act.Verb.Length == 0 && src != o) continue;
                bool match;
                string callArg;
                if (act.Flag == 2)
                {
                    // Leading-characters verb: the argument starts right
                    // after the whole verb, no space required.
                    match = input.StartsWith(act.Verb);
                    callArg = match ? input.Substring(act.Verb.Length).TrimStart() : "";
                }
                else if (act.Flag == 1)
                {
                    match = verb.StartsWith(act.Verb);
                    callArg = !match ? "" : act.Verb.Length == 0 ? arg
                        : (verb.Substring(act.Verb.Length) + (arg.Length > 0 ? " " + arg : "")).TrimStart();
                }
                else
                {
                    match = verb == act.Verb;
                    callArg = arg;
                }
                if (!match) continue;
                string prevVerb = i.CurrentVerb;
                i.CurrentVerb = verb;
                try
                {
                    var argValue = callArg.Length > 0 ? (LpcValue)new LpcString(callArg) : LpcValue.Zero;
                    var result = act.Fn is LpcString fs
                        ? i.CallFunction(act.Owner, fs.ToString(), new LpcValue[] { argValue })
                        : ArrayEfuns.Apply(i, act.Fn, new LpcValue[] { argValue });
                    // A promise result means the verb suspended: not handled,
                    // keep trying the next sentence.
                    if (result != null && result is not LpcPromise && result.IsTrue) return result;
                }
                finally { i.CurrentVerb = prevVerb; }
            }
        }
        return LpcValue.Zero;
    }

    static LpcValue ReplaceProgram(Interpreter i, LpcValue[] a)
    {
        var o = i.CurrentObject ?? throw new LpcRuntimeException("replace_program: no current object");
        string name = i.Objects.ResolveObjectName(Values.ToText(a[0]), o);
        var target = i.Objects.GetProgram(name);
        if (target == null)
        {
            var loaded = i.Objects.LoadObject(name, o);
            target = loaded.Program;
        }
        string rawArg = Values.ToText(a[0]);
        if ((rawArg.EndsWith(".c") || rawArg.EndsWith(".lpc")) && !string.IsNullOrEmpty(target.SourcePath)
            && !target.SourcePath.EndsWith(rawArg.Substring(rawArg.LastIndexOf('.'))))
            throw new LpcRuntimeException("replace_program: program to replace the current with has to be inherited");
        bool inherited = IsInheritedTransitive(i, o.Program, name, new HashSet<string>());
        if (!inherited && o.Program.FileName != name)
            throw new LpcRuntimeException("replace_program: program to replace the current with has to be inherited");
        // No-op detection: identical function/variable surface (create aside).
        var mine = o.Program.Functions.Select(f => f.Name.Split('@')[0]).Where(n => n != "create" && n != "__INIT").Distinct().OrderBy(n => n).ToList();
        var theirs = target.Functions.Select(f => f.Name.Split('@')[0]).Where(n => n != "create" && n != "__INIT").Distinct().OrderBy(n => n).ToList();
        var myVars = o.Program.Variables.Select(v => v.Name).ToList();
        var theirVars = target.Variables.Select(v => v.Name).ToList();
        if (mine.SequenceEqual(theirs) && myVars.SequenceEqual(theirVars) && !target.Functions.Any(f => f.IsPrivate) && !HasExtraInheritContent(i, o.Program, target, name))
            return LpcValue.Zero;
        o.PendingProgram = target;
        return LpcValue.Zero;
    }

    static bool IsInheritedTransitive(Interpreter i, Program prog, string targetName, HashSet<string> seen)
    {
        foreach (var inh in prog.Inherits)
        {
            string n = i.Objects.ResolveObjectName(inh, null);
            if (n == targetName) return true;
            if (!seen.Add(n)) continue;
            var ip = i.Objects.GetProgram(n);
            if (ip == null) { try { ip = i.Objects.LoadObject(n).Program; } catch { continue; } }
            if (IsInheritedTransitive(i, ip, targetName, seen)) return true;
        }
        return false;
    }

    static bool HasExtraInheritContent(Interpreter i, Program root, Program target, string targetName)
    {
        var targetFuncs = target.Functions.Select(f => f.Name.Split('@')[0]).ToHashSet();
        var targetVars = target.Variables.Select(v => v.Name).ToHashSet();
        var seen = new HashSet<string>();
        int targetPaths = 0;
        bool extra = false;
        void Walk(Program prog, string progName)
        {
            foreach (var inh in prog.Inherits)
            {
                string n = i.Objects.ResolveObjectName(inh, null);
                if (n == targetName) { targetPaths++; continue; }
                var ip = i.Objects.GetProgram(n);
                if (ip == null)
                {
                    try { ip = i.Objects.LoadObject(n).Program; } catch { continue; }
                }
                // Content beyond the target's surface = real extra machinery.
                if (ip.Functions.Any(f => f.Name.Split('@')[0] is not ("create" or "__INIT") && !f.Name.StartsWith("__expr") && !f.Name.StartsWith("__lambda") && !targetFuncs.Contains(f.Name.Split('@')[0]))) extra = true;
                if (ip.Variables.Any(v => !targetVars.Contains(v.Name))) extra = true;
                if (seen.Add(n)) Walk(ip, n);
                else if (ip.Inherits.Any(h => i.Objects.ResolveObjectName(h, null) == targetName)) targetPaths++;
            }
        }
        Walk(root, root.FileName);
        if (targetPaths > 1 && target.Variables.Length > 0) extra = true;
        return extra;
    }

    static LpcValue FindLiving(Interpreter i, LpcValue[] a)
    {
        string name = Values.ToText(a[0]);
        foreach (var o in i.Objects.AllObjects.Reverse())
            if (o.CommandsEnabled && o.LivingName == name) return o.Value;
        return LpcValue.Zero;
    }

    static LpcValue Shadow(Interpreter i, LpcValue[] a)
    {
        var victim = ObjectOf(i, a[0]);
        var shadow = i.CurrentObject;
        if (a.Length > 1 && Values.ToLong(a[1]) == 0)
            return victim?.Shadowing?.Value ?? LpcValue.Zero;
        if (victim == null || shadow == null) throw new LpcRuntimeException("shadow: bad object");
        if (victim == shadow) throw new LpcRuntimeException("shadow: cannot shadow self");
        if (shadow.Shadowed != null) throw new LpcRuntimeException("shadow: already shadowing");
        if (victim.IsShadow) throw new LpcRuntimeException("shadow: cannot shadow a shadow");
        if (victim == i.Objects.MasterObject) throw new LpcRuntimeException("shadow: cannot shadow master object");
        foreach (var fn in shadow.Program.Functions)
        {
            var vf = victim.Program.FindFunction(fn.Name);
            if (vf != null && vf.IsNomask)
                throw new LpcRuntimeException("shadow: cannot mask nomask function " + fn.Name);
        }
        // Shadowing an already-shadowed object shadows its shadow.
        var target = victim;
        while (target.Shadowing != null) target = target.Shadowing;
        shadow.IsShadow = true;
        shadow.Shadowed = target;
        target.Shadowing = shadow;
        return victim.Value;
    }

    static LpcValue RemoveShadow(Interpreter i, LpcValue[] a)
    {
        var o = ObjectOf(i, a[0]);
        if (o?.Shadowed == null) return LpcValue.Zero;
        o.Shadowed.Shadowing = o.Shadowing;
        if (o.Shadowing != null) o.Shadowing.Shadowed = o.Shadowed;
        o.Shadowed = null;
        o.Shadowing = null;
        o.IsShadow = false;
        return new LpcInt(1);
    }

    static LpcValue LocalTime(long t)
    {
        var time = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(t, -62135596800L, 253402300799L)).ToLocalTime();
        var m = new LpcMapping();
        m[new LpcString("sec")] = new LpcInt(time.Second);
        m[new LpcString("min")] = new LpcInt(time.Minute);
        m[new LpcString("hour")] = new LpcInt(time.Hour);
        m[new LpcString("mday")] = new LpcInt(time.Day);
        m[new LpcString("mon")] = new LpcInt(time.Month - 1);
        m[new LpcString("year")] = new LpcInt(time.Year);
        m[new LpcString("yday")] = new LpcInt(time.DayOfYear - 1);
        m[new LpcString("wday")] = new LpcInt((int)time.DayOfWeek);
        m[new LpcString("zone")] = new LpcString(TimeZoneInfo.Local.StandardName);
        m[new LpcString("gmtoff")] = new LpcInt((long)TimeZoneInfo.Local.GetUtcOffset(time).TotalSeconds);
        return m;
    }

    static LpcValue GetConfig(Interpreter i, LpcValue[] a)
    {
        if (a[0] is LpcInt slot)
        {
            if (slot.Value < 0 || slot.Value > 1000) throw new LpcRuntimeException("get_config: slot out of range");
            var c2 = i.Config;
            // runtime_config.h: string slots 0..255, int slots from 256.
            return slot.Value switch
            {
                0 => new LpcString(c2.MudName),
                2 => new LpcString(c2.MudlibDirectory),
                3 => new LpcString(c2.BinaryDirectory),
                4 => new LpcString(c2.LogDirectory),
                5 => new LpcString(c2.IncludeDirectories),
                7 => new LpcString(c2.MasterFile),
                8 => new LpcString(c2.SimulEfunFile),
                11 => new LpcString(c2.DefaultErrorMessage),
                12 => new LpcString(c2.DefaultFailMessage),
                13 => new LpcString(c2.GlobalIncludeFile),
                14 => new LpcString(c2.MudIp),
                256 => new LpcInt(c2.Port),
                258 => new LpcInt(c2.TimeToCleanUp),
                259 => new LpcInt(c2.TimeToReset),
                264 => new LpcInt(c2.MaxEvalCost),
                266 => new LpcInt(c2.MaxCallDepth),
                267 => new LpcInt(c2.MaxArraySize),
                269 => new LpcInt(c2.MaxMappingSize),
                270 => new LpcInt(c2.MaxStringLength > 0 ? c2.MaxStringLength : 1000000),
                271 => new LpcInt(c2.MaxBits),
                272 => new LpcInt(c2.MaxByteTransfer),
                281 => new LpcInt(c2.HeartBeatInterval),
                282 => new LpcInt(c2.SaneExplodeString ? 1 : 0),
                283 => new LpcInt(c2.ReversibleExplodeString ? 1 : 0),
                289 => new LpcInt(c2.MudlibErrorHandler ? 1 : 0),
                306 => new LpcInt(c2.OldRangeBehavior ? 1 : 0),
                _ => slot.Value < 256 ? new LpcString("") : LpcValue.Zero,
            };
        }
        string key = Values.ToText(a[0]);
        var cfg = i.Config;
        return key switch
        {
            "name" => new LpcString(cfg.MudName),
            "mudlib directory" => new LpcString(cfg.MudlibDirectory),
            "master file" => new LpcString(cfg.MasterFile),
            "simulated efun file" => new LpcString(cfg.SimulEfunFile),
            "port number" => new LpcInt(cfg.Port),
            "include directories" => new LpcString(cfg.IncludeDirectories),
            "maximum evaluation cost" => new LpcInt(cfg.MaxEvalCost),
            "maximum call depth" => new LpcInt(cfg.MaxCallDepth),
            "max_array_size" or "maximum array size" => new LpcInt(cfg.MaxArraySize),
            "max_string_length" => new LpcInt(cfg.MaxStringLength),
            "heartbeat interval" => new LpcInt(cfg.HeartBeatInterval),
            "time to reset" => new LpcInt(cfg.TimeToReset),
            "time to clean up" => new LpcInt(cfg.TimeToCleanUp),
            "default fail message" => new LpcString(cfg.DefaultFailMessage),
            "default error message" => new LpcString(cfg.DefaultErrorMessage),
            _ => LpcValue.Zero,
        };
    }

    static LpcValue DumpAllObjects(Interpreter i)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var o in i.Objects.AllObjects)
            sb.Append(o.ObjectName).Append(" (").Append(o.Program.FileName).Append(")\n");
        return new LpcString(sb.ToString());
    }

    static LpcValue ReloadObject(Interpreter i, LpcValue[] a)
    {
        var o = ObjectOf(i, a[0]);
        if (o == null) return LpcValue.Zero;
        i.Objects.InvalidateProgram(o.ObjectName.Split('#')[0]);
        for (int v = 0; v < o.Variables.Length; v++) o.Variables[v] = LpcUndefined.Instance;
        i.Objects.RunInitializers(o);
        return new LpcInt(1);
    }

    static LpcValue InputTo(Interpreter i, LpcValue[] a) => InputToCommon(i, a, charMode: false);

    static LpcValue GetChar(Interpreter i, LpcValue[] a) => InputToCommon(i, a, charMode: true);

    static LpcValue InputToCommon(Interpreter i, LpcValue[] a, bool charMode)
    {
        // input_to/get_char 作用在互動中的 this_player，不論誰呼叫
        // （登入 daemon 在連線中的 user 身上註冊回呼）。
        // flag bit0 = no-echo（密碼輸入不回顯，FluffOS 語意）；成功回 1。
        var session = i.CurrentObject?.Session ?? i.ThisPlayer?.Session;
        if (session == null || a.Length == 0) return LpcValue.Zero;
        var rest = a.Skip(1).ToArray();
        long flag = 0;
        if (rest.Length > 0 && rest[0] is LpcInt fi) { flag = fi.Value; rest = rest.Skip(1).ToArray(); }
        session.InputTo(a[0], rest, charMode: charMode, owner: i.CurrentObject,
                        noEcho: (flag & 1) != 0);
        return new LpcInt(1);
    }
}
