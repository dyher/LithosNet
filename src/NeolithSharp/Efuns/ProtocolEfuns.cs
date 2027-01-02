using System.IO.Compression;
using System.Security.Cryptography;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// Generic MMORPG protocol engine (see MMORPG.md "協定層").
///
/// The driver owns only mechanisms most MMORPGs share: stream framing,
/// packet-table dispatch, schema field codec, a composable crypto /
/// compression / checksum pipeline, and session state. Everything
/// game-specific (header layout, cmd/length widths and offsets, packet
/// table, field layouts, key-rotation parameters, cmd remapping) is
/// declared by LPC via mmorpg_proto_define(); the hot path then runs
/// natively per packet without returning to LPC for byte work.
/// No game-specific names or logic live here.
/// </summary>
public static class ProtocolEfuns
{
    sealed class FieldDef
    {
        public string Name, Type;
        public bool Optional;
        // Repeated-record ("array") fields only. Exactly one count mode:
        // CountType ("B"/"H"/"I": an unsigned count prefix is written/read),
        // CountField (name of an earlier integer field carrying the count),
        // or neither (records run to the end of the payload). Fields is the
        // record schema; records may themselves contain array fields.
        public string CountType, CountField;
        public int MaxCount = -1;            // -1 = DefaultMaxArrayCount
        public List<FieldDef> Fields;
    }
    sealed class PacketDef
    {
        public int Len = -1;                 // fixed total length, -1 = variable (header length field)
        public string Handler;
        public List<FieldDef> Fields;        // payload schema, null = raw payload
    }
    sealed class StepDef
    {
        public string Op;
        public byte[] Key, Iv;
        public string Algo;
        public int Size;
        public uint Seed, Mul, Inc, Mask;
        public int Shift, PreAdvance;
        public Dictionary<long, long> CmdMap;      // logical -> wire
        public Dictionary<long, long> CmdMapRev;   // wire -> logical
    }
    sealed class ProtoDef
    {
        public string Name;
        public bool BigEndian;
        public int CmdOffset, CmdSize = 2;
        public int LenOffset = -1, LenSize = 2, LenBias;
        public int HeaderSize;
        public int MaxPacket = 65536, MaxBuffer = 262144, MaxPacketsPerSec;
        // len_variable_only: the length field exists only on variable
        // packets (classic game framing: fixed packets are cmd+body,
        // variable packets are cmd+len+body). header_size is then just
        // the cmd field; the length sits between header and body.
        public bool LenVariableOnly;
        // prefix_bytes: raw bytes skipped once at stream start (some
        // games send an account id before the first packet).
        // prefix_auto: the prefix is optional -- if the stream starts
        // with a known cmd (plain, unobfuscated), nothing is skipped;
        // otherwise prefix_bytes are skipped. RO char/map: the real
        // client sends a 4-byte account id first, roBrowser sends
        // CH_ENTER/CZ_ENTER directly; both shapes must be accepted.
        public int PrefixBytes;
        public bool PrefixAuto;
        // Legacy framing variants (early-2000s MMORPGs): the length
        // field may be stored bitwise-inverted (len_invert), the
        // header may carry a per-packet random seed byte feeding the
        // crypto pipeline (seed_offset, stored inverted when
        // seed_invert), and the cmd may sit inside the encrypted
        // payload instead of the plaintext header (cmd_in_payload:
        // first cmd_size bytes of the decrypted payload; framing then
        // relies on the length field alone).
        public bool LenInvert;
        public int SeedOffset = -1;
        public bool SeedInvert;
        public bool CmdInPayload;
        public string Unknown = "raw";       // raw | error | skip
        // Crypto scope: "payload" (default; header stays plaintext so the
        // stream can be framed) or "packet" (the whole packet, header
        // included, runs through the pipeline). Packet scope needs a
        // framing strategy to find packet boundaries in ciphertext:
        // "len_prefix" (a plaintext length prefix outside the encrypted
        // blob) or "trial" (speculatively decrypt the header bytes with
        // a cloned state to read cmd/length, then decrypt the whole
        // packet once it has arrived; length-preserving steps only).
        public string Scope = "payload";     // payload | packet
        public string Framing;               // len_prefix | trial (packet scope)
        public int FrameLenSize = 2, FrameLenBias;
        public Dictionary<long, PacketDef> Packets = new();
        public List<StepDef> CryptoIn = new(), CryptoOut = new();
    }
    sealed class StepState
    {
        public long Phase;                   // xor key phase
        public uint Lcg; public bool LcgInit;
        public byte[] Rc4S; public int Rc4I, Rc4J;
    }
    sealed class Session
    {
        public int Id;
        public ProtoDef Proto;
        public List<byte> Buffer = new();
        public LpcValue State = LpcValue.Zero;
        public Dictionary<int, StepState> InState = new(), OutState = new();
        // True while OutState is shared with other sessions after an
        // encode-once broadcast; a solo encode clones it first
        // (copy-on-write), so sharing is never observable.
        public bool OutStateShared;
        public long PacketsIn, PacketsOut, BytesIn, BytesOut;
        public int PrefixRemaining;
        public long LastActivityMs;
        public Queue<long> RecentPackets = new();
    }

    static readonly Dictionary<string, ProtoDef> Protos = new(StringComparer.Ordinal);
    static readonly Dictionary<int, Session> Sessions = new();
    static readonly object Lock = new();
    static int _nextSession = 1;

    public static void ClearAll()
    {
        lock (Lock) { Protos.Clear(); Sessions.Clear(); }
    }

    // ---- internal API for the transport layer (same assembly) ----
    public static bool HasProto(string name) { lock (Lock) return Protos.ContainsKey(name); }

    public static int CreateSession(string protoName, LpcValue state)
    {
        var p = GetProto(new LpcString(protoName));
        lock (Lock)
        {
            var s = new Session
            {
                Id = _nextSession++, Proto = p,
                State = state ?? LpcValue.Zero, LastActivityMs = NowMs(),
                PrefixRemaining = p.PrefixBytes,
            };
            Sessions[s.Id] = s;
            return s.Id;
        }
    }

    public static bool CloseSession(int id) { lock (Lock) return Sessions.Remove(id); }
    public static bool HasSession(int id) { lock (Lock) return Sessions.ContainsKey(id); }

    public static LpcValue SessionState(int id, LpcValue set = null)
    {
        var s = GetSession(new LpcInt(id));
        lock (Lock) { if (set != null) s.State = set; return s.State; }
    }

    public static LpcArray FeedSession(int id, byte[] data)
    {
        var s = GetSession(new LpcInt(id));
        lock (Lock)
        {
            s.Buffer.AddRange(data);
            s.BytesIn += data.Length;
            s.LastActivityMs = NowMs();
            if (s.Buffer.Count > s.Proto.MaxBuffer)
            {
                s.Buffer.Clear();
                throw new LpcRuntimeException("mmorpg_session: input buffer overflow");
            }
            if (s.PrefixRemaining > 0)
            {
                if (s.Proto.PrefixAuto && s.Proto.CryptoIn.Count == 0 &&
                    !s.Proto.CmdInPayload)
                {
                    // Decide optional prefix by peeking the first cmd:
                    // known cmd at offset 0 means no prefix was sent.
                    // Wait for enough bytes to tell (prefix + cmd),
                    // unless the head cmd is unknown -- then the head
                    // bytes can only be the prefix itself.
                    int cmdEnd = s.Proto.CmdOffset + s.Proto.CmdSize;
                    if (s.Buffer.Count < cmdEnd)
                        return new LpcArray(Array.Empty<LpcValue>());
                    long headCmd = (long)ReadUInt(
                        s.Buffer.Skip(s.Proto.CmdOffset)
                            .Take(s.Proto.CmdSize).ToArray(),
                        0, s.Proto.CmdSize, s.Proto.BigEndian);
                    if (s.Proto.Packets.ContainsKey(headCmd))
                    {
                        if (s.Buffer.Count <
                            s.PrefixRemaining + cmdEnd)
                        {
                            // Could still be a fragmented first packet
                            // (no prefix) -- wait for more bytes rather
                            // than eating its head. A complete fixed
                            // packet is decidable right away.
                            var def = s.Proto.Packets[headCmd];
                            if (def.Len <= 0 ||
                                s.Buffer.Count < def.Len)
                                return new LpcArray(
                                    Array.Empty<LpcValue>());
                        }
                        s.PrefixRemaining = 0;
                    }
                }
                if (s.PrefixRemaining > 0)
                {
                    int skip = Math.Min(s.PrefixRemaining,
                                        s.Buffer.Count);
                    s.Buffer.RemoveRange(0, skip);
                    s.PrefixRemaining -= skip;
                }
            }
            var packets = new List<LpcValue>();
            while (true)
            {
                var packet = TryDecodeOne(s.Proto, s.InState, s.Buffer);
                if (packet == null) break;
                if (packet.Count == 0) continue;
                if (s.Proto.MaxPacketsPerSec > 0)
                {
                    long now = NowMs();
                    while (s.RecentPackets.Count > 0 && s.RecentPackets.Peek() <= now - 1000)
                        s.RecentPackets.Dequeue();
                    s.RecentPackets.Enqueue(now);
                    if (s.RecentPackets.Count > s.Proto.MaxPacketsPerSec)
                        throw new LpcRuntimeException("mmorpg_session: packet rate limit exceeded");
                }
                s.PacketsIn++;
                packets.Add(packet);
            }
            return new LpcArray(packets.ToArray());
        }
    }

    public static byte[] EncodeSession(int id, long cmd, LpcValue body)
    {
        var s = GetSession(new LpcInt(id));
        lock (Lock)
        {
            if (s.OutStateShared)
            {
                s.OutState = CloneStates(s.OutState);
                s.OutStateShared = false;
            }
            var wire = EncodePacket(s.Proto, s.OutState, cmd, body);
            s.PacketsOut++;
            s.BytesOut += wire.Length;
            s.LastActivityMs = NowMs();
            return wire;
        }
    }

    // Encode-once broadcast: sessions whose outbound crypto state would
    // produce identical wire bytes share one encode. Grouping key is the
    // protocol definition plus a fingerprint of every stateful outbound
    // step (xor phase, cmd LCG value); rc4 state is not fingerprinted,
    // so rc4 sessions each encode separately. Every session's state
    // still advances exactly once, as if it had encoded alone. All
    // groups encode before any result is returned, so an encode error
    // leaves every session untouched.
    public static (List<(int SessionId, byte[] Wire)> Results, int Encodes, int Groups)
        EncodeBroadcast(IReadOnlyList<int> sessionIds, long cmd, LpcValue body)
    {
        lock (Lock)
        {
            var sessions = sessionIds.Select(id =>
                Sessions.TryGetValue(id, out var s) ? s
                    : throw new LpcRuntimeException("mmorpg_session: no such session: " + id))
                .ToList();
            // Group by direct state comparison (usually one group, so
            // this is one cheap comparison per session, no key strings).
            var groups = new List<List<Session>>();
            foreach (var s in sessions)
            {
                var list = groups.FirstOrDefault(g => SameBroadcastState(g[0], s));
                if (list == null) groups.Add(list = new List<Session>());
                list.Add(s);
            }
            var wireOf = new Dictionary<int, byte[]>();
            foreach (var list in groups)
            {
                var proto = list[0].Proto;
                // Encode on a clone of the representative's state (the
                // representative may share its state with sessions
                // outside this broadcast), then share the advanced
                // state object between members; solo encodes clone it
                // first (OutStateShared copy-on-write).
                var advanced = CloneStates(list[0].OutState);
                byte[] wire = EncodePacket(proto, advanced, cmd, body);
                foreach (var s in list)
                {
                    s.OutState = advanced;
                    s.OutStateShared = list.Count > 1;
                    s.PacketsOut++;
                    s.BytesOut += wire.Length;
                    s.LastActivityMs = NowMs();
                    wireOf[s.Id] = wire;
                }
            }
            var results = sessions.Select(s => (s.Id, wireOf[s.Id])).ToList();
            return (results, groups.Count, groups.Count);
        }
    }

    // Would both sessions produce identical wire bytes for the same
    // packet right now? Same protocol definition and equal fingerprint
    // for every stateful outbound step. rc4 state is not compared, so
    // rc4 sessions never share (except with themselves).
    static bool SameBroadcastState(Session a, Session b)
    {
        if (a == b) return true;
        if (!ReferenceEquals(a.Proto, b.Proto)) return false;
        if (ReferenceEquals(a.OutState, b.OutState)) return true;
        for (int idx = 0; idx < a.Proto.CryptoOut.Count; idx++)
        {
            var step = a.Proto.CryptoOut[idx];
            switch (step.Op)
            {
                case "xor":
                    if (XorPhase(a, idx) % step.Key.Length !=
                        XorPhase(b, idx) % step.Key.Length) return false;
                    break;
                case "addkey":
                    return false; // per-packet random seed: never identical
                case "cmd_xor_lcg":
                    if (LcgValue(a, idx, step) != LcgValue(b, idx, step))
                        return false;
                    break;
                case "rc4":
                    return false;
            }
        }
        return true;
    }

    // Fingerprint reads must not create state entries (the dict may be
    // shared with sessions outside this broadcast).
    static long XorPhase(Session s, int idx) =>
        s.OutState.TryGetValue(idx, out var st) ? st.Phase : 0;
    static uint LcgValue(Session s, int idx, StepDef step)
    {
        if (s.OutState.TryGetValue(idx, out var st) && st.LcgInit) return st.Lcg;
        uint v = step.Seed;
        for (int k = 0; k < step.PreAdvance; k++) v = unchecked(v * step.Mul + step.Inc);
        return v;
    }

    // Pending head packet for desync diagnostics: bytes buffered,
    // head cmd (logical, -1 when undecidable), expected total
    // length (-1 when not yet readable), and whether the head cmd
    // is in the packet table. An unknown fixed-length packet is
    // framed by its payload bytes as a length field, so the stream
    // silently waits for bytes that never complete a packet --
    // this makes that state visible instead of a silent stall
    // (2027-01-02 RO v13: load-end then unknown 0x08c9/0x0447
    // swallowed every following tick/move).
    public static (int Buffered, long HeadCmd, long Expected, bool Known)
        SessionPending(int id)
    {
        var s = GetSession(new LpcInt(id));
        lock (Lock)
        {
            var p = s.Proto;
            int buffered = s.Buffer.Count;
            if (buffered == 0 || s.PrefixRemaining > 0 ||
                p.CmdInPayload || p.Scope == "packet")
                return (buffered, -1, -1, true);
            int cmdEnd = p.CmdOffset + p.CmdSize;
            if (buffered < cmdEnd) return (buffered, -1, -1, true);
            long wireCmd = (long)ReadUInt(
                s.Buffer.Skip(p.CmdOffset).Take(p.CmdSize).ToArray(),
                0, p.CmdSize, p.BigEndian);
            long cmd = PeekLogicalCmd(p, p.CryptoIn, s.InState, wireCmd);
            p.Packets.TryGetValue(cmd, out var def);
            long expected = -1;
            if (def != null && def.Len >= 0) expected = def.Len;
            else if (p.LenOffset >= 0 &&
                     buffered >= p.LenOffset + p.LenSize)
            {
                var head = s.Buffer.Take(p.LenOffset + p.LenSize)
                    .ToArray();
                expected = ReadLenField(p, head);
            }
            return (buffered, cmd, expected, def != null);
        }
    }

    public static LpcMapping SessionInfo(int id)
    {
        var s = GetSession(new LpcInt(id));
        lock (Lock)
        {
            var info = new LpcMapping();
            info[new LpcString("proto")] = new LpcString(s.Proto.Name);
            info[new LpcString("state")] = s.State;
            info[new LpcString("buffered")] = new LpcInt(s.Buffer.Count);
            info[new LpcString("packets_in")] = new LpcInt(s.PacketsIn);
            info[new LpcString("packets_out")] = new LpcInt(s.PacketsOut);
            info[new LpcString("bytes_in")] = new LpcInt(s.BytesIn);
            info[new LpcString("bytes_out")] = new LpcInt(s.BytesOut);
            info[new LpcString("last_activity_ms")] = new LpcInt(s.LastActivityMs);
            info[new LpcString("idle_ms")] = new LpcInt(NowMs() - s.LastActivityMs);
            return info;
        }
    }

    // ---------- LPC value helpers ----------
    static LpcValue Get(LpcMapping m, string key) =>
        m == null ? LpcUndefined.Instance : m[new LpcString(key)];
    static bool Has(LpcMapping m, string key) => Get(m, key) is not LpcUndefined;
    static long GetInt(LpcMapping m, string key, long dflt) =>
        Has(m, key) ? Values.ToLong(Get(m, key)) : dflt;
    static string GetStr(LpcMapping m, string key, string dflt = null) =>
        Has(m, key) ? Values.ToText(Get(m, key)) : dflt;
    static byte[] BytesOf(LpcValue v) => v switch
    {
        LpcBuffer b => b.Bytes,
        LpcString s => s.Bytes,
        _ => throw new LpcRuntimeException("mmorpg_proto: expected buffer or string"),
    };
    static LpcMapping MapOf(LpcValue v, string what) =>
        v as LpcMapping ?? throw new LpcRuntimeException("mmorpg_proto: " + what + " must be a mapping");
    static ProtoDef GetProto(LpcValue v)
    {
        string name = Values.ToText(v);
        lock (Lock) { if (Protos.TryGetValue(name, out var p)) return p; }
        throw new LpcRuntimeException("mmorpg_proto: no such protocol: " + name);
    }
    static Session GetSession(LpcValue v)
    {
        int id = (int)Values.ToLong(v);
        lock (Lock) { if (Sessions.TryGetValue(id, out var s)) return s; }
        throw new LpcRuntimeException("mmorpg_session: no such session: " + id);
    }
    static long NowMs() => Environment.TickCount64;

    // ---------- definition parsing (LPC config -> native tables) ----------
    const int DefaultMaxArrayCount = 1000000;
    const int MaxFieldDepth = 16;

    static List<FieldDef> ParseFields(LpcValue v, int depth = 0)
    {
        if (v is LpcUndefined) return null;
        if (depth > MaxFieldDepth)
            throw new LpcRuntimeException("mmorpg_proto: field schema nested too deeply");
        var arr = v as LpcArray ?? throw new LpcRuntimeException("mmorpg_proto: fields must be an array");
        var fields = new List<FieldDef>();
        foreach (var item in arr.Items)
        {
            LpcMapping fm = null;
            if (item is LpcArray pair && pair.Items.Length >= 2)
                fields.Add(new FieldDef { Name = Values.ToText(pair.Items[0]), Type = Values.ToText(pair.Items[1]) });
            else if (item is LpcMapping m)
            {
                fm = m;
                fields.Add(new FieldDef
                {
                    Name = GetStr(fm, "name"),
                    Type = GetStr(fm, "type"),
                    Optional = GetInt(fm, "optional", 0) != 0,
                });
            }
            else throw new LpcRuntimeException("mmorpg_proto: field must be ({name,type}) or mapping");
            var f = fields[^1];
            if (string.IsNullOrEmpty(f.Name) || string.IsNullOrEmpty(f.Type))
                throw new LpcRuntimeException("mmorpg_proto: field needs name and type");
            ValidateFieldType(f.Type);
            bool arrayOpts = fm != null && (Has(fm, "count_type") || Has(fm, "count") ||
                                            Has(fm, "fields") || Has(fm, "max_count"));
            if (f.Type == "array")
            {
                if (fm == null)
                    throw new LpcRuntimeException("mmorpg_proto: array field " + f.Name +
                                                  " must use the mapping form");
                f.CountType = GetStr(fm, "count_type");
                f.CountField = GetStr(fm, "count");
                if (f.CountType != null && f.CountField != null)
                    throw new LpcRuntimeException("mmorpg_proto: array field " + f.Name +
                                                  " takes count_type or count, not both");
                if (f.CountType != null && f.CountType is not ("B" or "H" or "I"))
                    throw new LpcRuntimeException("mmorpg_proto: array field " + f.Name +
                                                  " count_type must be B/H/I: " + f.CountType);
                if (f.CountField != null && f.CountField.Length == 0)
                    throw new LpcRuntimeException("mmorpg_proto: array field " + f.Name +
                                                  " count must name an earlier field");
                if (Has(fm, "max_count"))
                {
                    long mc = GetInt(fm, "max_count", -1);
                    if (mc < 0 || mc > int.MaxValue)
                        throw new LpcRuntimeException("mmorpg_proto: array field " + f.Name +
                                                      " max_count must be >= 0");
                    f.MaxCount = (int)mc;
                }
                f.Fields = ParseFields(Get(fm, "fields"), depth + 1);
                if (f.Fields == null || f.Fields.Count == 0)
                    throw new LpcRuntimeException("mmorpg_proto: array field " + f.Name +
                                                  " needs a non-empty fields record schema");
            }
            else if (arrayOpts)
                throw new LpcRuntimeException("mmorpg_proto: field " + f.Name +
                                              " count_type/count/fields/max_count only apply to array fields");
        }
        // A rest-of-packet array consumes everything after it, so nothing
        // may follow it in the same field list.
        for (int k = 0; k < fields.Count - 1; k++)
            if (fields[k].Type == "array" && fields[k].CountType == null && fields[k].CountField == null)
                throw new LpcRuntimeException("mmorpg_proto: rest-of-packet array field " +
                                              fields[k].Name + " must be the last field");
        return fields;
    }

    static void ValidateFieldType(string t)
    {
        if (t.Length == 1 && "bBhHiIqQfdzx".Contains(t)) return;
        if (t == "bytes" || t == "array" || t == "pos3" || t == "pos6") return;
        foreach (var p in new[] { "s", "bytes", "x", "p" })
            if (t.StartsWith(p) && int.TryParse(t[p.Length..], out int n) && n > 0 && n <= 65536)
            {
                if (p == "p" && n is not (1 or 2 or 4))
                    throw new LpcRuntimeException("mmorpg_proto: pN prefix size must be 1/2/4: " + t);
                return;
            }
        throw new LpcRuntimeException("mmorpg_proto: bad field type: " + t);
    }

    static List<StepDef> ParseSteps(LpcValue v)
    {
        var steps = new List<StepDef>();
        if (v is LpcUndefined) return steps;
        var arr = v as LpcArray ?? throw new LpcRuntimeException("mmorpg_proto: crypto must be an array of steps");
        foreach (var item in arr.Items)
        {
            var a = item as LpcArray ?? throw new LpcRuntimeException("mmorpg_proto: crypto step must be an array");
            if (a.Items.Length == 0) throw new LpcRuntimeException("mmorpg_proto: empty crypto step");
            string op = Values.ToText(a.Items[0]).ToLowerInvariant();
            var s = new StepDef { Op = op };
            LpcValue Arg(int idx) => idx < a.Items.Length ? a.Items[idx]
                : throw new LpcRuntimeException("mmorpg_proto: step " + op + " missing argument " + idx);
            switch (op)
            {
                case "xor":
                case "rc4":
                case "addkey":
                    // addkey: legacy additive stream cipher,
                    // enc[i] = (~plain[i] + key[i % len] + seed) & 0xff,
                    // where seed is the per-packet header seed byte
                    // (seed_offset config; 0 when not configured).
                    s.Key = BytesOf(Arg(1));
                    if (s.Key.Length == 0) throw new LpcRuntimeException("mmorpg_proto: " + op + " empty key");
                    break;
                case "des-ecb": case "3des-ecb": case "aes-ecb":
                    s.Key = BytesOf(Arg(1)); break;
                case "des-cbc": case "3des-cbc": case "aes-cbc":
                    s.Key = BytesOf(Arg(1)); s.Iv = BytesOf(Arg(2)); break;
                case "zlib": case "gzip":
                    break;
                case "checksum":
                    s.Algo = Values.ToText(Arg(1)).ToLowerInvariant();
                    s.Size = a.Items.Length > 2 ? (int)Values.ToLong(a.Items[2]) : 4;
                    if (s.Algo is not ("crc32" or "adler32" or "fnv1a32" or "sum"))
                        throw new LpcRuntimeException("mmorpg_proto: bad checksum algo " + s.Algo);
                    if (s.Size is not (1 or 2 or 4 or 8))
                        throw new LpcRuntimeException("mmorpg_proto: checksum size must be 1/2/4/8");
                    break;
                case "cmd_map":
                    {
                        var m = MapOf(Arg(1), "cmd_map table");
                        s.CmdMap = new(); s.CmdMapRev = new();
                        foreach (var e in m.Entries())
                        {
                            long logical = Values.ToLong(e.Key), wire = Values.ToLong(e.Value);
                            s.CmdMap[logical] = wire; s.CmdMapRev[wire] = logical;
                        }
                        break;
                    }
                case "cmd_xor_lcg":
                    // Generic rotating-key cmd obfuscation: state advances as
                    // state = state*mul + inc (uint32); wire cmd is XORed with
                    // (state >> shift) & mask. pre_advance steps run before the
                    // first packet. Key constants come from LPC config.
                    s.Seed = (uint)Values.ToLong(Arg(1));
                    s.Mul = (uint)Values.ToLong(Arg(2));
                    s.Inc = (uint)Values.ToLong(Arg(3));
                    s.Shift = a.Items.Length > 4 ? (int)Values.ToLong(a.Items[4]) : 16;
                    s.Mask = a.Items.Length > 5 ? (uint)Values.ToLong(a.Items[5]) : 0x7FFFu;
                    s.PreAdvance = a.Items.Length > 6 ? (int)Values.ToLong(a.Items[6]) : 0;
                    break;
                default:
                    throw new LpcRuntimeException("mmorpg_proto: unknown crypto step: " + op);
            }
            steps.Add(s);
        }
        return steps;
    }

    static ProtoDef ParseProto(string name, LpcMapping cfg)
    {
        var p = new ProtoDef { Name = name };
        string endian = GetStr(cfg, "endian", "<");
        p.BigEndian = endian == ">" || endian.Equals("big", StringComparison.OrdinalIgnoreCase);
        p.CmdOffset = (int)GetInt(cfg, "cmd_offset", 0);
        p.CmdSize = (int)GetInt(cfg, "cmd_size", 2);
        p.LenOffset = (int)GetInt(cfg, "len_offset", -1);
        p.LenSize = (int)GetInt(cfg, "len_size", 2);
        p.LenBias = (int)GetInt(cfg, "len_bias", 0);
        p.MaxPacket = (int)GetInt(cfg, "max_packet", 65536);
        p.MaxBuffer = (int)GetInt(cfg, "max_buffer", 262144);
        p.MaxPacketsPerSec = (int)GetInt(cfg, "max_packets_per_sec", 0);
        p.Unknown = GetStr(cfg, "unknown", "raw").ToLowerInvariant();
        p.LenVariableOnly = GetInt(cfg, "len_variable_only", 0) != 0;
        p.PrefixBytes = (int)GetInt(cfg, "prefix_bytes", 0);
        p.PrefixAuto = GetInt(cfg, "prefix_auto", 0) != 0;
        p.LenInvert = GetInt(cfg, "len_invert", 0) != 0;
        p.SeedOffset = (int)GetInt(cfg, "seed_offset", -1);
        p.SeedInvert = GetInt(cfg, "seed_invert", 0) != 0;
        p.CmdInPayload = GetInt(cfg, "cmd_in_payload", 0) != 0;
        if (p.CmdInPayload && p.LenOffset < 0)
            throw new LpcRuntimeException("mmorpg_proto: cmd_in_payload needs len_offset for framing");
        if (p.CmdInPayload && p.LenVariableOnly)
            throw new LpcRuntimeException("mmorpg_proto: cmd_in_payload cannot combine with len_variable_only");
        if (p.LenInvert && p.LenOffset < 0)
            throw new LpcRuntimeException("mmorpg_proto: len_invert needs len_offset");
        if (p.PrefixBytes < 0 || p.PrefixBytes > 4096)
            throw new LpcRuntimeException("mmorpg_proto: prefix_bytes out of range");
        if (p.LenVariableOnly && p.LenOffset < 0)
            throw new LpcRuntimeException("mmorpg_proto: len_variable_only needs len_offset");
        if (p.CmdSize is not (1 or 2 or 4)) throw new LpcRuntimeException("mmorpg_proto: cmd_size must be 1/2/4");
        if (p.LenOffset >= 0 && p.LenSize is not (1 or 2 or 4))
            throw new LpcRuntimeException("mmorpg_proto: len_size must be 1/2/4");
        if (p.Unknown is not ("raw" or "error" or "skip"))
            throw new LpcRuntimeException("mmorpg_proto: unknown must be raw/error/skip");
        int headerEnd = p.CmdInPayload ? 0 : p.CmdOffset + p.CmdSize;
        if (p.LenOffset >= 0 && !p.LenVariableOnly)
            headerEnd = Math.Max(headerEnd, p.LenOffset + p.LenSize);
        if (p.LenVariableOnly && p.LenOffset < headerEnd)
            throw new LpcRuntimeException("mmorpg_proto: len_offset overlaps cmd field");
        if (p.SeedOffset >= 0) headerEnd = Math.Max(headerEnd, p.SeedOffset + 1);
        p.HeaderSize = (int)GetInt(cfg, "header_size", headerEnd);
        if (p.HeaderSize < headerEnd) throw new LpcRuntimeException("mmorpg_proto: header_size smaller than cmd/len fields");
        if (p.SeedOffset >= p.HeaderSize)
            throw new LpcRuntimeException("mmorpg_proto: seed_offset outside header");
        if (p.MaxPacket < p.HeaderSize) throw new LpcRuntimeException("mmorpg_proto: max_packet smaller than header");

        if (Has(cfg, "packets"))
        {
            var table = MapOf(Get(cfg, "packets"), "packets");
            foreach (var e in table.Entries())
            {
                long cmd = Values.ToLong(e.Key);
                var def = new PacketDef();
                if (e.Value is LpcInt fixedLen) def.Len = (int)fixedLen.Value;
                else
                {
                    var pm = MapOf(e.Value, "packet definition");
                    def.Len = (int)GetInt(pm, "len", -1);
                    def.Handler = GetStr(pm, "handler");
                    def.Fields = ParseFields(Get(pm, "fields"));
                }
                if (def.Len == -1 && p.LenOffset < 0)
                    throw new LpcRuntimeException("mmorpg_proto: variable packet " + cmd + " needs len_offset");
                if (def.Len >= 0 && def.Len < p.HeaderSize)
                    throw new LpcRuntimeException("mmorpg_proto: packet " + cmd + " len smaller than header");
                p.Packets[cmd] = def;
            }
        }
        // crypto applies to both directions unless split; decode runs the
        // in-pipeline in reverse step order.
        var both = ParseSteps(Get(cfg, "crypto"));
        p.CryptoIn = Has(cfg, "crypto_in") ? ParseSteps(Get(cfg, "crypto_in")) : both;
        p.CryptoOut = Has(cfg, "crypto_out") ? ParseSteps(Get(cfg, "crypto_out")) : both;

        p.Scope = GetStr(cfg, "scope", "payload").ToLowerInvariant();
        if (p.Scope is not ("payload" or "packet"))
            throw new LpcRuntimeException("mmorpg_proto: scope must be payload|packet");
        if (Has(cfg, "framing") && p.Scope != "packet")
            throw new LpcRuntimeException("mmorpg_proto: framing only applies to scope packet");
        if (p.Scope == "packet" && p.LenVariableOnly)
            throw new LpcRuntimeException("mmorpg_proto: len_variable_only is payload-scope only");
        if (p.Scope == "packet" && (p.CmdInPayload || p.SeedOffset >= 0))
            throw new LpcRuntimeException("mmorpg_proto: cmd_in_payload/seed_offset are payload-scope only");
        if (p.Scope == "packet")
        {
            p.Framing = GetStr(cfg, "framing", "len_prefix").ToLowerInvariant();
            if (p.Framing is not ("len_prefix" or "trial"))
                throw new LpcRuntimeException("mmorpg_proto: framing must be len_prefix|trial");
            p.FrameLenSize = (int)GetInt(cfg, "frame_len_size", 2);
            p.FrameLenBias = (int)GetInt(cfg, "frame_len_bias", 0);
            if (p.FrameLenSize is not (1 or 2 or 4))
                throw new LpcRuntimeException("mmorpg_proto: frame_len_size must be 1/2/4");
            if (p.Framing == "trial")
            {
                // Trial framing reads cmd/length out of speculatively
                // decrypted header bytes, so every step must preserve
                // length and be decryptable from the packet start.
                foreach (var step in p.CryptoIn.Concat(p.CryptoOut))
                    if (step.Op is "zlib" or "gzip" or "checksum" or "addkey")
                        throw new LpcRuntimeException("mmorpg_proto: framing trial cannot use " +
                            step.Op + " (not length-preserving); use framing len_prefix");
                if (p.Packets.Values.Any(d => d.Len < 0) && p.LenOffset < 0)
                    throw new LpcRuntimeException("mmorpg_proto: framing trial with variable packets needs len_offset");
            }
        }
        return p;
    }

    // ---------- integer codec ----------
    static ulong ReadUInt(byte[] data, int off, int size, bool big)
    {
        ulong v = 0;
        for (int k = 0; k < size; k++)
            v |= (ulong)data[off + k] << (8 * (big ? size - 1 - k : k));
        return v;
    }
    static void WriteUInt(byte[] data, int off, int size, bool big, ulong v)
    {
        for (int k = 0; k < size; k++)
            data[off + k] = (byte)(v >> (8 * (big ? size - 1 - k : k)));
    }
    static void AppendUInt(List<byte> outB, int size, bool big, ulong v)
    {
        for (int k = 0; k < size; k++)
            outB.Add((byte)(v >> (8 * (big ? size - 1 - k : k))));
    }

    // ---------- schema codec (payload after header) ----------
    static int NumericSize(char c) => c switch
    {
        'b' or 'B' => 1, 'h' or 'H' => 2, 'i' or 'I' or 'f' => 4, 'q' or 'Q' or 'd' => 8,
        _ => 0,
    };

    static long ArrayCap(FieldDef f) => f.MaxCount >= 0 ? f.MaxCount : DefaultMaxArrayCount;

    // Smallest encoded size of one record (0 when a record can be empty,
    // e.g. only optional / rest fields). Used to reject absurd counts
    // before looping.
    static long MinRecordSize(List<FieldDef> fields)
    {
        long total = 0;
        foreach (var f in fields)
        {
            if (f.Optional) continue;
            string t = f.Type;
            total += t switch
            {
                "array" => f.CountType != null ? NumericSize(f.CountType[0]) : 0,
                "z" => 1,
                "pos3" => 3,
                "pos6" => 6,
                "bytes" => 0,
                _ when t.Length == 1 && NumericSize(t[0]) > 0 => NumericSize(t[0]),
                _ when t.StartsWith("s") => int.Parse(t[1..]),
                _ when t.StartsWith("bytes") => int.Parse(t[5..]),
                _ when t.StartsWith("x") => t.Length > 1 ? int.Parse(t[1..]) : 1,
                _ when t.StartsWith("p") => int.Parse(t[1..]),
                _ => 0,
            };
            if (total > (1L << 40)) return total;
        }
        return total;
    }

    static byte[] EncodeFields(ProtoDef p, PacketDef def, LpcMapping values)
    {
        var outB = new List<byte>();
        EncodeFieldList(p, def.Fields, values, outB,
            new List<(LpcMapping Map, HashSet<string> Done)>(), "");
        return outB.ToArray();
    }

    // scopes: enclosing value mappings (outermost first) with the field
    // names already encoded at each level, so an array's "count" field
    // can only reference a field that precedes it on the wire.
    static void EncodeFieldList(ProtoDef p, List<FieldDef> fields, LpcMapping values,
        List<byte> outB, List<(LpcMapping Map, HashSet<string> Done)> scopes, string path)
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        scopes.Add((values, done));
        try
        {
            foreach (var f in fields)
            {
                string fpath = path.Length == 0 ? f.Name : path + "." + f.Name;
                var v = Get(values, f.Name);
                if (v is LpcUndefined && f.Type.StartsWith("x")) v = LpcValue.Zero;
                if (v is LpcUndefined)
                {
                    if (f.Optional) continue;
                    throw new LpcRuntimeException("mmorpg_proto: missing field " + fpath);
                }
                string t = f.Type;
                if (t == "array")
                {
                    EncodeArrayField(p, f, v, outB, scopes, fpath);
                }
                else if (t.Length == 1 && NumericSize(t[0]) > 0)
                {
                    int size = NumericSize(t[0]);
                    ulong bits = t[0] switch
                    {
                        'f' => BitConverter.SingleToUInt32Bits((float)Values.ToDouble(v)),
                        'd' => BitConverter.DoubleToUInt64Bits(Values.ToDouble(v)),
                        _ => (ulong)Values.ToLong(v),
                    };
                    AppendUInt(outB, size, p.BigEndian, bits);
                }
                else if (t == "z")
                {
                    outB.AddRange(BytesOf(v)); outB.Add(0);
                }
                else if (t == "pos3" || t == "pos6")
                {
                    // Packed coordinates. pos3: 10-bit x, 10-bit y,
                    // 4-bit dir in 3 bytes. pos6 is NOT two pos3:
                    // it is the RO WBUFPOS2 src+dst packing
                    // (x/y/dx/dy 10 bits each + subcell nibbles),
                    // matching roBrowser readPos2. The old
                    // two-pos3 form decoded dst as garbage on a
                    // real client (move ack arrived, route failed).
                    var m = MapOf(v, "field " + fpath);
                    long x = GetInt(m, "x", 0), y = GetInt(m, "y", 0);
                    if (t == "pos3")
                    {
                        long dir = GetInt(m, "dir", 0);
                        outB.Add((byte)(x >> 2));
                        outB.Add((byte)(((x & 3) << 6) | ((y >> 4) & 0x3F)));
                        outB.Add((byte)(((y & 0xF) << 4) | (dir & 0xF)));
                    }
                    else
                    {
                        long dx = GetInt(m, "dx", 0), dy = GetInt(m, "dy", 0);
                        long subx = GetInt(m, "subx", 8), suby = GetInt(m, "suby", 8);
                        outB.Add((byte)(x >> 2));
                        outB.Add((byte)(((x & 3) << 6) | ((y >> 4) & 0x3F)));
                        outB.Add((byte)(((y & 0xF) << 4) | ((dx >> 6) & 0xF)));
                        outB.Add((byte)(((dx & 0x3F) << 2) | ((dy >> 8) & 0x3)));
                        outB.Add((byte)(dy & 0xFF));
                        outB.Add((byte)(((subx & 0xF) << 4) | (suby & 0xF)));
                    }
                }
                else if (t.StartsWith("s"))
                {
                    int n = int.Parse(t[1..]);
                    var b = BytesOf(v);
                    for (int k = 0; k < n; k++) outB.Add(k < b.Length ? b[k] : (byte)0);
                }
                else if (t == "bytes")
                {
                    outB.AddRange(BytesOf(v));
                }
                else if (t.StartsWith("bytes"))
                {
                    int n = int.Parse(t[5..]);
                    var b = BytesOf(v);
                    if (b.Length != n)
                        throw new LpcRuntimeException("mmorpg_proto: field " + fpath + " must be " + n + " bytes");
                    outB.AddRange(b);
                }
                else if (t.StartsWith("x"))
                {
                    int n = t.Length > 1 ? int.Parse(t[1..]) : 1;
                    for (int k = 0; k < n; k++) outB.Add(0);
                }
                else if (t.StartsWith("p"))
                {
                    int n = int.Parse(t[1..]);
                    var b = BytesOf(v);
                    AppendUInt(outB, n, p.BigEndian, (ulong)b.Length);
                    outB.AddRange(b);
                }
                else throw new LpcRuntimeException("mmorpg_proto: bad field type " + t);
                done.Add(f.Name);
            }
        }
        finally { scopes.RemoveAt(scopes.Count - 1); }
    }

    static void EncodeArrayField(ProtoDef p, FieldDef f, LpcValue v, List<byte> outB,
        List<(LpcMapping Map, HashSet<string> Done)> scopes, string fpath)
    {
        var arr = v as LpcArray ?? throw new LpcRuntimeException(
            "mmorpg_proto: field " + fpath + " must be an array of record mappings");
        long count = arr.Items.Length;
        if (count > ArrayCap(f))
            throw new LpcRuntimeException("mmorpg_proto: array field " + fpath +
                " count " + count + " exceeds max " + ArrayCap(f));
        if (f.CountType != null)
        {
            int size = NumericSize(f.CountType[0]);
            ulong capacity = (1UL << (8 * size)) - 1;
            if ((ulong)count > capacity)
                throw new LpcRuntimeException("mmorpg_proto: array field " + fpath +
                    " count " + count + " does not fit count_type " + f.CountType);
            AppendUInt(outB, size, p.BigEndian, (ulong)count);
        }
        else if (f.CountField != null)
        {
            // The count field was already written from its own value, so a
            // mismatch would put a self-contradictory packet on the wire:
            // reject instead of silently picking one side.
            long? declared = null;
            for (int s = scopes.Count - 1; s >= 0 && declared == null; s--)
                if (scopes[s].Done.Contains(f.CountField))
                    declared = Values.ToLong(Get(scopes[s].Map, f.CountField));
            if (declared == null)
                throw new LpcRuntimeException("mmorpg_proto: array field " + fpath +
                    " count field " + f.CountField + " was not encoded before it");
            if (declared.Value != count)
                throw new LpcRuntimeException("mmorpg_proto: array field " + fpath +
                    " count field " + f.CountField + " is " + declared.Value +
                    " but the array has " + count + " records");
        }
        for (int k = 0; k < arr.Items.Length; k++)
        {
            var rec = arr.Items[k] as LpcMapping ?? throw new LpcRuntimeException(
                "mmorpg_proto: field " + fpath + "[" + k + "] must be a mapping");
            EncodeFieldList(p, f.Fields, rec, outB, scopes, fpath + "[" + k + "]");
        }
    }

    static LpcMapping DecodeFields(ProtoDef p, PacketDef def, byte[] payload)
    {
        var result = new LpcMapping();
        int pos = 0;
        DecodeFieldList(p, def.Fields, payload, ref pos, result,
            new List<LpcMapping>(), "");
        return result;
    }

    // scopes: enclosing result mappings (outermost first); they only hold
    // fields decoded so far, which is exactly what an array "count" may
    // reference.
    static void DecodeFieldList(ProtoDef p, List<FieldDef> fields, byte[] payload,
        ref int pos, LpcMapping result, List<LpcMapping> scopes, string path)
    {
        scopes.Add(result);
        try
        {
            foreach (var f in fields)
            {
                string fpath = path.Length == 0 ? f.Name : path + "." + f.Name;
                string t = f.Type;
                if (pos >= payload.Length && f.Optional) break;
                void Need(int at, int n)
                {
                    if (at + n > payload.Length)
                        throw new LpcRuntimeException("mmorpg_proto: packet too short for field " + fpath);
                }
                if (t == "array")
                {
                    result[new LpcString(f.Name)] =
                        DecodeArrayField(p, f, payload, ref pos, scopes, fpath);
                }
                else if (t.Length == 1 && NumericSize(t[0]) > 0)
                {
                    int size = NumericSize(t[0]);
                    Need(pos, size);
                    ulong bits = ReadUInt(payload, pos, size, p.BigEndian);
                    pos += size;
                    result[new LpcString(f.Name)] = t[0] switch
                    {
                        'f' => new LpcFloat(BitConverter.UInt32BitsToSingle((uint)bits)),
                        'd' => new LpcFloat(BitConverter.UInt64BitsToDouble(bits)),
                        'b' => new LpcInt((sbyte)bits),
                        'h' => new LpcInt((short)bits),
                        'i' => new LpcInt((int)bits),
                        _ => new LpcInt((long)bits),
                    };
                }
                else if (t == "pos3" || t == "pos6")
                {
                    int n = t == "pos3" ? 3 : 6;
                    Need(pos, n);
                    var m = new LpcMapping();
                    (long, long, long) Unpack(int at) =>
                        ((payload[at] << 2) | (payload[at + 1] >> 6),
                         ((payload[at + 1] & 0x3F) << 4) | (payload[at + 2] >> 4),
                         payload[at + 2] & 0xF);
                    var (x, y, dir) = Unpack(pos);
                    m[new LpcString("x")] = new LpcInt(x);
                    m[new LpcString("y")] = new LpcInt(y);
                    if (t == "pos3") m[new LpcString("dir")] = new LpcInt(dir);
                    else
                    {
                        // WBUFPOS2 dst packing (see encode side):
                        // dx spans byte2 low nibble + byte3 high
                        // 6 bits, dy spans byte3 low 2 + byte4,
                        // byte5 holds subcell nibbles.
                        long dx = ((payload[pos + 3] & 0xFC) >> 2)
                                  | ((payload[pos + 2] & 0xF) << 6);
                        long dy = ((payload[pos + 3] & 0x3) << 8)
                                  | payload[pos + 4];
                        m[new LpcString("dx")] = new LpcInt(dx);
                        m[new LpcString("dy")] = new LpcInt(dy);
                        m[new LpcString("subx")] =
                            new LpcInt(payload[pos + 5] >> 4);
                        m[new LpcString("suby")] =
                            new LpcInt(payload[pos + 5] & 0xF);
                    }
                    result[new LpcString(f.Name)] = m;
                    pos += n;
                }
                else if (t == "z")
                {
                    int end = Array.IndexOf(payload, (byte)0, pos);
                    if (end < 0) throw new LpcRuntimeException("mmorpg_proto: unterminated z field " + fpath);
                    result[new LpcString(f.Name)] = new LpcString(payload[pos..end]);
                    pos = end + 1;
                }
                else if (t.StartsWith("s"))
                {
                    int n = int.Parse(t[1..]);
                    Need(pos, n);
                    int end = pos + n;
                    while (end > pos && payload[end - 1] == 0) end--;
                    result[new LpcString(f.Name)] = new LpcString(payload[pos..end]);
                    pos += n;
                }
                else if (t == "bytes")
                {
                    result[new LpcString(f.Name)] = new LpcBuffer(payload[pos..]);
                    pos = payload.Length;
                }
                else if (t.StartsWith("bytes"))
                {
                    int n = int.Parse(t[5..]);
                    Need(pos, n);
                    result[new LpcString(f.Name)] = new LpcBuffer(payload[pos..(pos + n)]);
                    pos += n;
                }
                else if (t.StartsWith("x"))
                {
                    int n = t.Length > 1 ? int.Parse(t[1..]) : 1;
                    Need(pos, n);
                    pos += n;
                }
                else if (t.StartsWith("p"))
                {
                    int n = int.Parse(t[1..]);
                    Need(pos, n);
                    int len = (int)ReadUInt(payload, pos, n, p.BigEndian);
                    pos += n;
                    Need(pos, len);
                    result[new LpcString(f.Name)] = new LpcString(payload[pos..(pos + len)]);
                    pos += len;
                }
                else throw new LpcRuntimeException("mmorpg_proto: bad field type " + t);
            }
        }
        finally { scopes.RemoveAt(scopes.Count - 1); }
    }

    static LpcArray DecodeArrayField(ProtoDef p, FieldDef f, byte[] payload,
        ref int pos, List<LpcMapping> scopes, string fpath)
    {
        long? count = null;
        if (f.CountType != null)
        {
            int size = NumericSize(f.CountType[0]);
            if (pos + size > payload.Length)
                throw new LpcRuntimeException("mmorpg_proto: packet too short for field " + fpath);
            count = (long)ReadUInt(payload, pos, size, p.BigEndian);
            pos += size;
        }
        else if (f.CountField != null)
        {
            LpcValue declared = LpcUndefined.Instance;
            for (int s = scopes.Count - 1; s >= 0; s--)
            {
                declared = Get(scopes[s], f.CountField);
                if (declared is not LpcUndefined) break;
            }
            if (declared is LpcUndefined)
                throw new LpcRuntimeException("mmorpg_proto: array field " + fpath +
                    " count field " + f.CountField + " was not decoded before it");
            count = Values.ToLong(declared);
        }

        var records = new List<LpcValue>();
        if (count != null)
        {
            if (count.Value < 0)
                throw new LpcRuntimeException("mmorpg_proto: array field " + fpath +
                    " has negative count " + count.Value);
            if (count.Value > ArrayCap(f))
                throw new LpcRuntimeException("mmorpg_proto: array field " + fpath +
                    " count " + count.Value + " exceeds max " + ArrayCap(f));
            long min = MinRecordSize(f.Fields);
            if (min > 0 && count.Value > (payload.Length - pos) / min)
                throw new LpcRuntimeException("mmorpg_proto: packet too short for field " + fpath +
                    ": count " + count.Value + " needs at least " + count.Value * min +
                    " bytes, " + (payload.Length - pos) + " remain");
            for (long k = 0; k < count.Value; k++)
            {
                var rec = new LpcMapping();
                DecodeFieldList(p, f.Fields, payload, ref pos, rec, scopes,
                    fpath + "[" + k + "]");
                records.Add(rec);
            }
        }
        else
        {
            // Rest of packet: records until the payload ends. Works for
            // fixed-size records and self-delimiting ones (p/z/count_type
            // arrays); a trailing partial record throws as truncated.
            while (pos < payload.Length)
            {
                if (records.Count >= ArrayCap(f))
                    throw new LpcRuntimeException("mmorpg_proto: array field " + fpath +
                        " count exceeds max " + ArrayCap(f));
                int start = pos;
                var rec = new LpcMapping();
                DecodeFieldList(p, f.Fields, payload, ref pos, rec, scopes,
                    fpath + "[" + records.Count + "]");
                if (pos == start)
                    throw new LpcRuntimeException("mmorpg_proto: array field " + fpath +
                        " record consumed no bytes; rest-of-packet records must be fixed-size or self-delimiting");
                records.Add(rec);
            }
        }
        return new LpcArray(records.ToArray());
    }

    // ---------- crypto pipeline ----------
    static StepState StateFor(Dictionary<int, StepState> states, int idx, StepDef step)
    {
        if (!states.TryGetValue(idx, out var st))
        {
            st = new StepState();
            if (step.Op == "cmd_xor_lcg")
            {
                uint s = step.Seed;
                for (int k = 0; k < step.PreAdvance; k++) s = unchecked(s * step.Mul + step.Inc);
                st.Lcg = s; st.LcgInit = true;
            }
            if (step.Op == "rc4")
            {
                st.Rc4S = new byte[256];
                for (int k = 0; k < 256; k++) st.Rc4S[k] = (byte)k;
                int j = 0;
                for (int k = 0; k < 256; k++)
                {
                    j = (j + st.Rc4S[k] + step.Key[k % step.Key.Length]) & 0xFF;
                    (st.Rc4S[k], st.Rc4S[j]) = (st.Rc4S[j], st.Rc4S[k]);
                }
            }
            states[idx] = st;
        }
        return st;
    }

    static long CmdMask(StepState st, StepDef step) => (st.Lcg >> step.Shift) & step.Mask;
    static void AdvanceLcg(StepState st, StepDef step) =>
        st.Lcg = unchecked(st.Lcg * step.Mul + step.Inc);

    // Peek the logical cmd without advancing any state (framing needs the
    // packet-table length before the whole packet has arrived).
    static long PeekLogicalCmd(ProtoDef p, List<StepDef> steps, Dictionary<int, StepState> states, long wireCmd)
    {
        long cmd = wireCmd;
        for (int idx = steps.Count - 1; idx >= 0; idx--)
        {
            var step = steps[idx];
            if (step.Op == "cmd_map")
                cmd = step.CmdMapRev.TryGetValue(cmd, out var logical) ? logical : cmd;
            else if (step.Op == "cmd_xor_lcg")
                cmd ^= CmdMask(StateFor(states, idx, step), step);
        }
        return cmd;
    }

    static long TransformCmdOut(ProtoDef p, List<StepDef> steps, Dictionary<int, StepState> states, long logicalCmd)
    {
        long cmd = logicalCmd;
        for (int idx = 0; idx < steps.Count; idx++)
        {
            var step = steps[idx];
            if (step.Op == "cmd_map")
                cmd = step.CmdMap.TryGetValue(cmd, out var wire) ? wire : cmd;
            else if (step.Op == "cmd_xor_lcg")
            {
                var st = StateFor(states, idx, step);
                cmd ^= CmdMask(st, step);
                AdvanceLcg(st, step);
            }
        }
        return cmd;
    }

    static void CommitCmdIn(List<StepDef> steps, Dictionary<int, StepState> states)
    {
        for (int idx = 0; idx < steps.Count; idx++)
            if (steps[idx].Op == "cmd_xor_lcg")
                AdvanceLcg(StateFor(states, idx, steps[idx]), steps[idx]);
    }

    static uint Checksum(string algo, byte[] data) => algo switch
    {
        "crc32" => (uint)MmorpgEfuns.Crc32Public(data),
        "adler32" => (uint)MmorpgEfuns.Adler32Public(data),
        "fnv1a32" => (uint)MmorpgEfuns.Fnv1a32Public(data),
        "sum" => data.Aggregate(0u, (acc, b) => unchecked(acc + b)),
        _ => throw new LpcRuntimeException("mmorpg_proto: bad checksum algo " + algo),
    };

    static byte[] BlockCipher(StepDef step, byte[] data, bool encrypt)
    {
        string[] parts = step.Op.Split('-');
        SymmetricAlgorithm algo = parts[0] switch
        {
            "des" => DES.Create(),
            "3des" => TripleDES.Create(),
            "aes" => Aes.Create(),
            _ => throw new LpcRuntimeException("mmorpg_proto: bad cipher " + step.Op),
        };
        using (algo)
        {
            algo.Mode = parts[1] == "cbc" ? CipherMode.CBC : CipherMode.ECB;
            algo.Padding = PaddingMode.None;
            algo.Key = step.Key;
            if (algo.Mode == CipherMode.CBC)
                algo.IV = step.Iv ?? throw new LpcRuntimeException("mmorpg_proto: " + step.Op + " needs iv");
            if (data.Length % (algo.BlockSize / 8) != 0)
                throw new LpcRuntimeException("mmorpg_proto: " + step.Op + " payload not block aligned");
            using var tr = encrypt ? algo.CreateEncryptor() : algo.CreateDecryptor();
            return tr.TransformFinalBlock(data, 0, data.Length);
        }
    }

    static byte[] ApplyStep(ProtoDef p, StepDef step, StepState st, byte[] payload, bool encode,
                            int seed = 0)
    {
        switch (step.Op)
        {
            case "cmd_map":
            case "cmd_xor_lcg":
                return payload; // cmd-only steps
            case "addkey":
                {
                    var outB = new byte[payload.Length];
                    for (int k = 0; k < payload.Length; k++)
                    {
                        int key = step.Key[k % step.Key.Length];
                        outB[k] = encode
                            ? (byte)((~payload[k] + key + seed) & 0xFF)
                            : (byte)~((payload[k] - key - seed) & 0xFF);
                    }
                    return outB;
                }
            case "xor":
                {
                    var outB = new byte[payload.Length];
                    for (int k = 0; k < payload.Length; k++)
                        outB[k] = (byte)(payload[k] ^ step.Key[(int)((st.Phase + k) % step.Key.Length)]);
                    st.Phase += payload.Length;
                    return outB;
                }
            case "rc4":
                {
                    var outB = new byte[payload.Length];
                    for (int k = 0; k < payload.Length; k++)
                    {
                        st.Rc4I = (st.Rc4I + 1) & 0xFF;
                        st.Rc4J = (st.Rc4J + st.Rc4S[st.Rc4I]) & 0xFF;
                        (st.Rc4S[st.Rc4I], st.Rc4S[st.Rc4J]) = (st.Rc4S[st.Rc4J], st.Rc4S[st.Rc4I]);
                        outB[k] = (byte)(payload[k] ^ st.Rc4S[(st.Rc4S[st.Rc4I] + st.Rc4S[st.Rc4J]) & 0xFF]);
                    }
                    return outB;
                }
            case "zlib":
            case "gzip":
                {
                    using var ms = new MemoryStream();
                    if (encode)
                    {
                        using (Stream zs = step.Op == "zlib"
                            ? new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)
                            : new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                            zs.Write(payload, 0, payload.Length);
                    }
                    else
                    {
                        using var input = new MemoryStream(payload);
                        using Stream zs = step.Op == "zlib"
                            ? new ZLibStream(input, CompressionMode.Decompress)
                            : new GZipStream(input, CompressionMode.Decompress);
                        zs.CopyTo(ms);
                    }
                    return ms.ToArray();
                }
            case "checksum":
                if (encode)
                {
                    var outB = new byte[payload.Length + step.Size];
                    payload.CopyTo(outB, 0);
                    WriteUInt(outB, payload.Length, step.Size, p.BigEndian, Checksum(step.Algo, payload));
                    return outB;
                }
                else
                {
                    if (payload.Length < step.Size)
                        throw new LpcRuntimeException("mmorpg_proto: packet too short for checksum");
                    var body = payload[..^step.Size];
                    ulong stored = ReadUInt(payload, payload.Length - step.Size, step.Size, p.BigEndian);
                    ulong mask = step.Size >= 8 ? ulong.MaxValue : (1UL << (8 * step.Size)) - 1;
                    if ((Checksum(step.Algo, body) & mask) != stored)
                        throw new LpcRuntimeException("mmorpg_proto: checksum mismatch");
                    return body;
                }
            default: // block ciphers
                return BlockCipher(step, payload, encode);
        }
    }

    static byte[] RunPipeline(ProtoDef p, List<StepDef> steps, Dictionary<int, StepState> states,
        byte[] payload, bool encode, int seed = 0)
    {
        if (encode)
        {
            for (int idx = 0; idx < steps.Count; idx++)
                payload = ApplyStep(p, steps[idx], StateFor(states, idx, steps[idx]), payload, true, seed);
        }
        else
        {
            for (int idx = steps.Count - 1; idx >= 0; idx--)
                payload = ApplyStep(p, steps[idx], StateFor(states, idx, steps[idx]), payload, false, seed);
        }
        return payload;
    }

    // Length field codec honouring len_invert (bitwise NOT within the
    // field width, a legacy framing variant).
    static long ReadLenField(ProtoDef p, byte[] head)
    {
        ulong raw = ReadUInt(head, p.LenOffset, p.LenSize, p.BigEndian);
        if (p.LenInvert) raw = ~raw & ((1UL << (8 * p.LenSize)) - 1);
        return (long)raw + p.LenBias;
    }
    static void WriteLenField(ProtoDef p, byte[] wire, long total)
    {
        ulong v = (ulong)(total - p.LenBias);
        if (p.LenInvert) v = ~v & ((1UL << (8 * p.LenSize)) - 1);
        WriteUInt(wire, p.LenOffset, p.LenSize, p.BigEndian, v);
    }
    static int ReadSeed(ProtoDef p, byte[] head) =>
        p.SeedOffset < 0 ? 0
        : p.SeedInvert ? ~head[p.SeedOffset] & 0xFF : head[p.SeedOffset];

    // ---------- encode / decode one packet ----------
    static int BlockSizeOf(string op) => op.StartsWith("aes") ? 16 : 8;

    // Length after each pipeline step where it is knowable without
    // running it; -1 once a compression step makes it data-dependent.
    // Used to reject block-misaligned packets before any stateful cmd
    // transform advances session state on a doomed encode.
    static void ValidatePipelineLength(ProtoDef p, List<StepDef> steps, int length)
    {
        long len = length;
        foreach (var step in steps)
        {
            switch (step.Op)
            {
                case "checksum": if (len >= 0) len += step.Size; break;
                case "zlib": case "gzip": len = -1; break;
                case "des-ecb": case "des-cbc": case "3des-ecb":
                case "3des-cbc": case "aes-ecb": case "aes-cbc":
                    if (len >= 0 && len % BlockSizeOf(step.Op) != 0)
                        throw new LpcRuntimeException("mmorpg_proto: " + step.Op +
                            " payload not block aligned");
                    break;
            }
        }
    }

    static byte[] EncodePacket(ProtoDef p, Dictionary<int, StepState> outStates, long cmd, LpcValue body)
    {
        p.Packets.TryGetValue(cmd, out var def);
        byte[] payload;
        if (body is LpcMapping values)
        {
            if (def?.Fields == null)
                throw new LpcRuntimeException("mmorpg_proto: packet " + cmd + " has no field schema");
            payload = EncodeFields(p, def, values);
        }
        else payload = BytesOf(body);

        if (p.Scope == "packet")
        {
            // Whole packet (header included) through the pipeline. The
            // plaintext length is the packet-table length; max_packet
            // bounds both the plaintext and the encrypted blob.
            int plainTotal = p.HeaderSize + payload.Length;
            if (def != null && def.Len >= 0 && plainTotal != def.Len)
                throw new LpcRuntimeException("mmorpg_proto: packet " + cmd + " encoded length " +
                                              plainTotal + " != fixed length " + def.Len);
            if (plainTotal > p.MaxPacket)
                throw new LpcRuntimeException("mmorpg_proto: packet too large: " + plainTotal);
            ValidatePipelineLength(p, p.CryptoOut, plainTotal);
            var plain = new byte[plainTotal];
            long wireCmd = TransformCmdOut(p, p.CryptoOut, outStates, cmd);
            WriteUInt(plain, p.CmdOffset, p.CmdSize, p.BigEndian, (ulong)wireCmd);
            if (p.LenOffset >= 0) WriteLenField(p, plain, plainTotal);
            payload.CopyTo(plain, p.HeaderSize);
            byte[] blob = RunPipeline(p, p.CryptoOut, outStates, plain, encode: true);
            if (blob.Length > p.MaxPacket)
                throw new LpcRuntimeException("mmorpg_proto: packet too large: " + blob.Length);
            if (p.Framing != "len_prefix") return blob;
            var framed = new byte[p.FrameLenSize + blob.Length];
            WriteUInt(framed, 0, p.FrameLenSize, p.BigEndian,
                      (ulong)(blob.Length - p.FrameLenBias));
            blob.CopyTo(framed, p.FrameLenSize);
            return framed;
        }

        // cmd_in_payload: the (transformed) cmd heads the plaintext
        // payload and is encrypted with it; the plaintext header then
        // carries only length (+ optional seed byte).
        int seed = p.SeedOffset >= 0 ? Random.Shared.Next(256) : 0;
        if (p.CmdInPayload)
        {
            long wireCmd0 = TransformCmdOut(p, p.CryptoOut, outStates, cmd);
            var plainPayload = new byte[p.CmdSize + payload.Length];
            WriteUInt(plainPayload, 0, p.CmdSize, p.BigEndian, (ulong)wireCmd0);
            payload.CopyTo(plainPayload, p.CmdSize);
            payload = plainPayload;
        }
        payload = RunPipeline(p, p.CryptoOut, outStates, payload, encode: true, seed);
        bool variable = def == null || def.Len < 0;
        int payloadOffset = p.LenVariableOnly && variable
            ? p.LenOffset + p.LenSize : p.HeaderSize;
        int total = payloadOffset + payload.Length;
        if (def != null && def.Len >= 0 && total != def.Len)
            throw new LpcRuntimeException("mmorpg_proto: packet " + cmd + " encoded length " + total +
                                          " != fixed length " + def.Len);
        if (total > p.MaxPacket)
            throw new LpcRuntimeException("mmorpg_proto: packet too large: " + total);

        var wire = new byte[total];
        if (!p.CmdInPayload)
        {
            long wireCmd2 = TransformCmdOut(p, p.CryptoOut, outStates, cmd);
            WriteUInt(wire, p.CmdOffset, p.CmdSize, p.BigEndian, (ulong)wireCmd2);
        }
        if (p.LenOffset >= 0 && (!p.LenVariableOnly || variable))
            WriteLenField(p, wire, total);
        if (p.SeedOffset >= 0)
            wire[p.SeedOffset] = (byte)(p.SeedInvert ? ~seed & 0xFF : seed);
        payload.CopyTo(wire, payloadOffset);
        return wire;
    }

    static StepState CloneState(StepState st) => new()
    {
        Phase = st.Phase, Lcg = st.Lcg, LcgInit = st.LcgInit,
        Rc4S = st.Rc4S == null ? null : (byte[])st.Rc4S.Clone(),
        Rc4I = st.Rc4I, Rc4J = st.Rc4J,
    };

    static Dictionary<int, StepState> CloneStates(Dictionary<int, StepState> states) =>
        states.ToDictionary(e => e.Key, e => CloneState(e.Value));

    // Total plaintext length from a (decrypted) header, or throw.
    static int PacketTotal(ProtoDef p, PacketDef def, long cmd, byte[] head)
    {
        int total;
        if (def != null && def.Len >= 0) total = def.Len;
        else if (p.LenOffset >= 0)
            total = (int)ReadLenField(p, head);
        else if (def == null)
            throw new LpcRuntimeException("mmorpg_proto: unknown cmd " + cmd + " and no length field");
        else total = p.HeaderSize;
        if (total < p.HeaderSize || total > p.MaxPacket)
            throw new LpcRuntimeException("mmorpg_proto: bad packet length " + total + " for cmd " + cmd);
        return total;
    }

    static LpcMapping BuildPacket(ProtoDef p, PacketDef def, long cmd,
                                  byte[] payload, byte[] raw)
    {
        if (def == null && p.Unknown == "error")
            throw new LpcRuntimeException("mmorpg_proto: unknown cmd " + cmd);
        if (def == null && p.Unknown == "skip") return new LpcMapping(); // caller filters empty
        var packet = new LpcMapping();
        packet[new LpcString("cmd")] = new LpcInt(cmd);
        packet[new LpcString("handler")] = def?.Handler != null ? new LpcString(def.Handler) : LpcValue.Zero;
        packet[new LpcString("payload")] = new LpcBuffer(payload);
        packet[new LpcString("raw")] = new LpcBuffer(raw);
        packet[new LpcString("fields")] = def?.Fields != null
            ? DecodeFields(p, def, payload)
            : (LpcValue)LpcValue.Zero;
        return packet;
    }

    // Returns null when more bytes are needed. On success consumes one
    // packet from the front of buffer and returns its decoded mapping.
    static LpcMapping TryDecodeOne(ProtoDef p, Dictionary<int, StepState> inStates, List<byte> buffer)
    {
        if (p.Scope == "packet" && p.Framing == "len_prefix")
        {
            if (buffer.Count < p.FrameLenSize) return null;
            var prefix = buffer.Take(p.FrameLenSize).ToArray();
            long blobLen = (long)ReadUInt(prefix, 0, p.FrameLenSize, p.BigEndian) + p.FrameLenBias;
            if (blobLen < p.HeaderSize || blobLen > p.MaxPacket)
                throw new LpcRuntimeException("mmorpg_proto: bad frame length " + blobLen);
            int wireTotal = p.FrameLenSize + (int)blobLen;
            if (buffer.Count < wireTotal) return null;
            var raw = buffer.Take(wireTotal).ToArray();
            buffer.RemoveRange(0, wireTotal);
            byte[] plain = RunPipeline(p, p.CryptoIn, inStates,
                                       raw[p.FrameLenSize..], encode: false);
            if (plain.Length < p.HeaderSize)
                throw new LpcRuntimeException("mmorpg_proto: decrypted packet shorter than header");
            long wireCmd = (long)ReadUInt(plain, p.CmdOffset, p.CmdSize, p.BigEndian);
            long cmd = PeekLogicalCmd(p, p.CryptoIn, inStates, wireCmd);
            CommitCmdIn(p.CryptoIn, inStates);
            p.Packets.TryGetValue(cmd, out var def);
            int total = PacketTotal(p, def, cmd, plain);
            if (total != plain.Length)
                throw new LpcRuntimeException("mmorpg_proto: packet length " + total +
                    " != decrypted length " + plain.Length + " for cmd " + cmd);
            return BuildPacket(p, def, cmd, plain[p.HeaderSize..], raw);
        }

        if (p.Scope == "packet") // framing trial
        {
            // Speculatively decrypt enough leading bytes to read the
            // header: the header size, rounded up to a cipher block when
            // a block step is present. The trial runs on cloned state,
            // so an incomplete packet leaves the session untouched.
            int peek = p.HeaderSize;
            foreach (var step in p.CryptoIn)
                if (step.Op.Contains("-ecb") || step.Op.Contains("-cbc"))
                    peek = Math.Max(peek, BlockSizeOf(step.Op));
            if (buffer.Count < peek) return null;
            byte[] head = RunPipeline(p, p.CryptoIn, CloneStates(inStates),
                                      buffer.Take(peek).ToArray(), encode: false);
            long wireCmd = (long)ReadUInt(head, p.CmdOffset, p.CmdSize, p.BigEndian);
            long cmd = PeekLogicalCmd(p, p.CryptoIn, inStates, wireCmd);
            p.Packets.TryGetValue(cmd, out var def);
            int total = PacketTotal(p, def, cmd, head);
            if (buffer.Count < total) return null;
            var raw = buffer.Take(total).ToArray();
            buffer.RemoveRange(0, total);
            byte[] plain = RunPipeline(p, p.CryptoIn, inStates, raw, encode: false);
            CommitCmdIn(p.CryptoIn, inStates);
            return BuildPacket(p, def, cmd, plain[p.HeaderSize..], raw);
        }

        if (buffer.Count < p.HeaderSize) return null;
        var head2 = buffer.Take(Math.Min(buffer.Count,
            Math.Max(p.HeaderSize, p.LenOffset + p.LenSize))).ToArray();
        if (p.CmdInPayload)
        {
            // Framing by length field alone; cmd is read from the
            // decrypted payload head.
            int total3 = (int)ReadLenField(p, head2);
            if (total3 < p.HeaderSize + p.CmdSize || total3 > p.MaxPacket)
                throw new LpcRuntimeException("mmorpg_proto: bad packet length " + total3);
            if (buffer.Count < total3) return null;
            var raw3 = buffer.Take(total3).ToArray();
            buffer.RemoveRange(0, total3);
            byte[] plain3 = RunPipeline(p, p.CryptoIn, inStates,
                                        raw3[p.HeaderSize..], encode: false,
                                        ReadSeed(p, raw3));
            long wireCmd3 = (long)ReadUInt(plain3, 0, p.CmdSize, p.BigEndian);
            long cmd3 = PeekLogicalCmd(p, p.CryptoIn, inStates, wireCmd3);
            CommitCmdIn(p.CryptoIn, inStates);
            p.Packets.TryGetValue(cmd3, out var def3);
            if (def3 != null && def3.Len >= 0 && total3 != def3.Len)
                throw new LpcRuntimeException("mmorpg_proto: packet length " + total3 +
                    " != fixed length " + def3.Len + " for cmd " + cmd3);
            if (def3 == null && p.Unknown != "raw")
                return BuildPacket(p, def3, cmd3, Array.Empty<byte>(), raw3);
            return BuildPacket(p, def3, cmd3, plain3[p.CmdSize..], raw3);
        }
        long wireCmd2 = (long)ReadUInt(head2, p.CmdOffset, p.CmdSize, p.BigEndian);
        long cmd2 = PeekLogicalCmd(p, p.CryptoIn, inStates, wireCmd2);
        p.Packets.TryGetValue(cmd2, out var def2);
        bool variable2 = def2 == null || def2.Len < 0;
        int payloadOffset2 = p.LenVariableOnly && variable2
            ? p.LenOffset + p.LenSize : p.HeaderSize;
        if (buffer.Count < payloadOffset2) return null;
        int total2 = PacketTotal(p, def2, cmd2, head2);
        if (buffer.Count < total2) return null;

        var raw2 = buffer.Take(total2).ToArray();
        buffer.RemoveRange(0, total2);
        CommitCmdIn(p.CryptoIn, inStates);
        if (def2 == null && p.Unknown != "raw")
            return BuildPacket(p, def2, cmd2, Array.Empty<byte>(), raw2);
        byte[] payload = RunPipeline(p, p.CryptoIn, inStates, raw2[payloadOffset2..], encode: false,
                                     ReadSeed(p, raw2));
        return BuildPacket(p, def2, cmd2, payload, raw2);
    }

    public static void Register(EfunTable t)
    {
        t.Add("mmorpg_proto_define", (i, a) =>
        {
            string name = Values.ToText(a[0]);
            var proto = ParseProto(name, MapOf(a[1], "protocol config"));
            lock (Lock) Protos[name] = proto;
            return new LpcInt(1);
        });
        t.Add("mmorpg_proto_remove", (i, a) =>
        {
            lock (Lock) return new LpcInt(Protos.Remove(Values.ToText(a[0])) ? 1 : 0);
        });
        t.Add("mmorpg_proto_list", (i, a) =>
        {
            lock (Lock)
                return new LpcArray(Protos.Keys.OrderBy(x => x)
                    .Select(x => (LpcValue)new LpcString(x)).ToArray());
        });
        // Stateless one-shot codec (fresh crypto state each call).
        t.Add("mmorpg_proto_encode", (i, a) =>
        {
            var p = GetProto(a[0]);
            return new LpcBuffer(EncodePacket(p, new Dictionary<int, StepState>(),
                Values.ToLong(a[1]), a[2]));
        });
        t.Add("mmorpg_proto_decode", (i, a) =>
        {
            var p = GetProto(a[0]);
            var buffer = BytesOf(a[1]).ToList();
            var packet = TryDecodeOne(p, new Dictionary<int, StepState>(), buffer);
            if (packet == null) return LpcValue.Zero;
            return new LpcArray(new LpcValue[] { packet, new LpcBuffer(buffer.ToArray()) });
        });

        // Sessions: stream buffer + per-direction crypto state + LPC state.
        t.Add("mmorpg_session_create", (i, a) =>
        {
            var p = GetProto(a[0]);
            lock (Lock)
            {
                var s = new Session
                {
                    Id = _nextSession++,
                    Proto = p,
                    State = a.Length > 1 ? a[1] : LpcValue.Zero,
                    LastActivityMs = NowMs(), PrefixRemaining = p.PrefixBytes,
                };
                Sessions[s.Id] = s;
                return new LpcInt(s.Id);
            }
        });
        t.Add("mmorpg_session_close", (i, a) =>
        {
            lock (Lock) return new LpcInt(Sessions.Remove((int)Values.ToLong(a[0])) ? 1 : 0);
        });
        // 共用 FeedSession：以前這裡複製了一份 feed 邏輯，
        // prefix_auto 只改到 internal 路徑、efun 路徑沒跟上。
        t.Add("mmorpg_session_feed", (i, a) =>
            FeedSession((int)Values.ToLong(a[0]), BytesOf(a[1])));
        t.Add("mmorpg_session_encode", (i, a) =>
            new LpcBuffer(EncodeSession((int)Values.ToLong(a[0]),
                                        Values.ToLong(a[1]), a[2])));
        // Encode one packet for many sessions, sharing the encode
        // between sessions whose crypto state produces identical wire
        // bytes (see EncodeBroadcast). Returns ([ "wires": ({buffer,...})
        // aligned with the input, "encodes": n, "groups": n ]).
        // Duplicate session ids are encoded/sent once per occurrence in
        // "wires" but advance state only once per distinct session.
        t.Add("mmorpg_session_encode_broadcast", (i, a) =>
        {
            var ids = (a[0] as LpcArray ?? throw new LpcRuntimeException(
                "mmorpg_session_encode_broadcast: sessions must be an array"))
                .Items.Select(v => (int)Values.ToLong(v)).ToList();
            var distinct = ids.Distinct().ToList();
            var (results, encodes, groups) =
                EncodeBroadcast(distinct, Values.ToLong(a[1]), a[2]);
            var byId = results.ToDictionary(r => r.SessionId, r => r.Wire);
            var info = new LpcMapping();
            info[new LpcString("wires")] = new LpcArray(ids
                .Select(id => (LpcValue)new LpcBuffer(byId[id])).ToArray());
            info[new LpcString("encodes")] = new LpcInt(encodes);
            info[new LpcString("groups")] = new LpcInt(groups);
            return info;
        });
        t.Add("mmorpg_session_state", (i, a) =>
        {
            var s = GetSession(a[0]);
            lock (Lock)
            {
                if (a.Length > 1) s.State = a[1];
                return s.State;
            }
        });
        t.Add("mmorpg_session_info", (i, a) =>
        {
            var s = GetSession(a[0]);
            lock (Lock)
            {
                var info = new LpcMapping();
                info[new LpcString("proto")] = new LpcString(s.Proto.Name);
                info[new LpcString("state")] = s.State;
                info[new LpcString("buffered")] = new LpcInt(s.Buffer.Count);
                info[new LpcString("packets_in")] = new LpcInt(s.PacketsIn);
                info[new LpcString("packets_out")] = new LpcInt(s.PacketsOut);
                info[new LpcString("bytes_in")] = new LpcInt(s.BytesIn);
                info[new LpcString("bytes_out")] = new LpcInt(s.BytesOut);
                info[new LpcString("last_activity_ms")] = new LpcInt(s.LastActivityMs);
                info[new LpcString("idle_ms")] = new LpcInt(NowMs() - s.LastActivityMs);
                return info;
            }
        });
    }
}
