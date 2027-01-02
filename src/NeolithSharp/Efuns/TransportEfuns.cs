using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// Generic binary transport for MMORPG protocols (see MMORPG.md "Transport").
///
/// LPC starts a listener with a protocol name (registered earlier via
/// mmorpg_proto_define) and a handler object. The driver accepts TCP
/// connections, creates a protocol session per connection, feeds socket
/// bytes into the native protocol engine, and dispatches decoded packets
/// to LPC handler functions. Replies go through mmorpg_conn_send(), which
/// encodes natively and writes the socket. No game-specific logic lives
/// here: ports, protocol definitions, packet tables and handler behaviour
/// are all LPC configuration.
///
/// Polling is driven by the event loop (single threaded, deterministic,
/// alongside telnet sessions and the sockets package); LPC may also call
/// mmorpg_transport_poll() explicitly (tests, custom loops).
///
/// Per-IP rate limit（ModernUO 網路層形狀借鑒，driver 通用、預設全關）：
/// listen options（tcp/ws/http/wsproxy 皆可）或事後
/// mmorpg_listener_set_rate(listener, opts) 設定——
///   "ip_max_connections": 同 IP 同時連線上限（0=關）
///   "ip_connect_limit" + "ip_connect_window_ms"（預設 60000）：
///       視窗內同 IP 新連線上限，超限直接拒絕（關 socket）
///   "ip_packet_limit" + "ip_packet_window_ms"（預設 1000）：
///       單連線視窗內封包上限（以 IP 為單位的洪水由連線層擋，
///       封包層以連線計，避免同 IP 多玩家互相拖累）
///   "ip_rate_action": "drop"（預設，丟棄超限封包）| "disconnect"
/// 計數在 listener_info（rate_rejected_connections/
/// rate_dropped_packets/rate_disconnected）與 conn_info
/// （dropped_packets）；閾值與處置全由 LPC 設定，driver 不含
/// 遊戲概念。預設 0=關閉，不影響既有行為。
/// </summary>
public static class TransportEfuns
{
    sealed class Listener
    {
        public int Id;
        public TcpListener Tcp;
        public int Port;
        public string Address = "0.0.0.0";
        public string Proto;
        public LpcObjectInstance Handler;
        public string OnConnect = "on_connect";
        public string OnPacket = "on_packet";
        public string OnDisconnect = "on_disconnect";
        public string OnError = "on_error";
        public long IdleTimeoutMs;
        public int MaxConnections;
        public bool Coalesce;      // buffer sends, flush once per turn
        public int FlushBytes = 8192; // coalesce: flush at this many bytes
        public long Accepted;
        public bool Closed;
        public string Kind = "tcp"; // tcp | ws | wsproxy | http
        public string HttpRoot = "";
        public Dictionary<string, (string Proto, LpcObjectInstance Handler)> Routes = new();
        // per-IP rate limit（0=關）
        public int IpMaxConnections;
        public int IpConnectLimit;
        public long IpConnectWindowMs = 60000;
        public int IpPacketLimit;
        public long IpPacketWindowMs = 1000;
        public string IpRateAction = "drop"; // drop | disconnect
        public long RateRejected, RateDropped, RateDisconnected;
        public readonly Dictionary<string, Queue<long>> ConnectTimes = new();
    }

    sealed class Conn
    {
        public int Id;
        public int ListenerId; // 0 = outbound (mmorpg_connect)
        public string Proto;
        public LpcObjectInstance Handler;
        public string OnConnect = "on_connect";
        public string OnPacket = "on_packet";
        public string OnDisconnect = "on_disconnect";
        public string OnError = "on_error";
        public long IdleTimeoutMs;
        public bool Coalesce;
        public int FlushBytes = 8192;
        public Socket Socket;
        public int SessionId;
        public string Remote = "";
        public long ConnectedMs;
        public long LastActivityMs;
        public long BytesIn, BytesOut;
        public readonly List<byte> OutBuffer = new(); // coalesced sends
        public bool Closed;
        public string CloseReason;
        public string Kind = "tcp";
        public string HttpRoot = "";
        public Dictionary<string, (string Proto, LpcObjectInstance Handler)> Routes = new();
        public readonly List<byte> InBuffer = new();
        public bool WsReady;
        public int WsFragmentOpcode = -1;
        public readonly List<byte> WsFragment = new();
        public string WsTarget = "";
        // per-IP rate limit（accept 時自 listener 複製）
        public string RemoteIp = "";
        public int PacketLimit;
        public long PacketWindowMs = 1000;
        public string RateAction = "drop";
        public long DroppedPackets;
        public readonly Queue<long> PacketTimes = new();
        // HTTP 非阻塞串流狀態：大檔（GRF >2GB）不可在主迴圈一次送完，
        // 否則下載期間封包處理與心跳全停（2027-01-02 實機軟故障）。
        public byte[] HttpHeader;
        public int HttpHeaderOffset;
        public FileStream HttpStream;
        public long HttpRemaining;
        public long HttpSent;
        public long HttpTotal;
        public string HttpPath = "";
        public long HttpLastProgressMs;
        // [pkt] waiting 診斷節流：unknown head 立即印、known
        // head 卡滿 5 秒才印，正常分片不刷屏
        public long LastPendingLogMs;
        public long LastPendingHead = -1;
        public long PendingSinceMs;
    }

    static readonly Dictionary<int, Listener> Listeners = new();
    static readonly Dictionary<int, Conn> Conns = new();
    static int _nextListener = 1;
    static int _nextConn = 1;
    static readonly object Lock = new();

    /// <summary>Host status for GUI/Android shells: live connection
    /// count and listening ports (read-only snapshot).</summary>
    public static int ConnectionCount
    {
        get { lock (Lock) return Conns.Count; }
    }
    public static int[] ListeningPorts
    {
        get
        {
            lock (Lock)
                return Listeners.Values.Where(l => !l.Closed)
                    .Select(l => l.Port).OrderBy(p => p).ToArray();
        }
    }

    public static void ClearAll()
    {
        lock (Lock)
        {
            foreach (var c in Conns.Values.ToArray()) CloseSocket(c);
            foreach (var l in Listeners.Values.ToArray())
            {
                l.Closed = true;
                try { l.Tcp?.Stop(); } catch { }
            }
            Conns.Clear();
            Listeners.Clear();
        }
    }

    static void CloseSocket(Conn c)
    {
        c.Closed = true;
        try { c.HttpStream?.Dispose(); } catch { }
        c.HttpStream = null; c.HttpHeader = null; c.HttpRemaining = 0;
        try { c.Socket?.Shutdown(SocketShutdown.Both); } catch { }
        try { c.Socket?.Close(); } catch { }
    }

    static LpcValue Get(LpcMapping m, string key) =>
        m == null ? LpcUndefined.Instance : m[new LpcString(key)];
    static bool Has(LpcMapping m, string key) => Get(m, key) is not LpcUndefined;
    static string GetStr(LpcMapping m, string key, string dflt) =>
        Has(m, key) ? Values.ToText(Get(m, key)) : dflt;
    static long GetInt(LpcMapping m, string key, long dflt) =>
        Has(m, key) ? Values.ToLong(Get(m, key)) : dflt;
    static long NowMs() => Environment.TickCount64;

    // 解析/套用 per-IP rate limit options（listen 與 set_rate 共用）。
    static void ApplyRateOptions(Listener l, LpcMapping opts, string what)
    {
        if (opts == null) return;
        if (Has(opts, "ip_max_connections"))
            l.IpMaxConnections = (int)GetInt(opts, "ip_max_connections", 0);
        if (Has(opts, "ip_connect_limit"))
            l.IpConnectLimit = (int)GetInt(opts, "ip_connect_limit", 0);
        if (Has(opts, "ip_connect_window_ms"))
            l.IpConnectWindowMs = GetInt(opts, "ip_connect_window_ms", 60000);
        if (Has(opts, "ip_packet_limit"))
            l.IpPacketLimit = (int)GetInt(opts, "ip_packet_limit", 0);
        if (Has(opts, "ip_packet_window_ms"))
            l.IpPacketWindowMs = GetInt(opts, "ip_packet_window_ms", 1000);
        if (Has(opts, "ip_rate_action"))
            l.IpRateAction = GetStr(opts, "ip_rate_action", "drop");
        if (l.IpMaxConnections < 0 || l.IpConnectLimit < 0 || l.IpPacketLimit < 0)
            throw new LpcRuntimeException(what + ": ip rate limits must be >= 0");
        if (l.IpConnectWindowMs <= 0 || l.IpPacketWindowMs <= 0)
            throw new LpcRuntimeException(what + ": ip rate windows must be > 0");
        if (l.IpRateAction != "drop" && l.IpRateAction != "disconnect")
            throw new LpcRuntimeException(
                what + ": ip_rate_action must be drop|disconnect");
    }

    // 滑動視窗檢查：修剪過期時間戳後判斷是否已達上限。
    static bool WindowFull(Queue<long> q, long now, long windowMs, int limit)
    {
        while (q.Count > 0 && q.Peek() <= now - windowMs) q.Dequeue();
        return q.Count >= limit;
    }

    static Listener GetListener(LpcValue v)
    {
        int id = (int)Values.ToLong(v);
        lock (Lock) { if (Listeners.TryGetValue(id, out var l) && !l.Closed) return l; }
        throw new LpcRuntimeException("mmorpg_listener: no such listener: " + id);
    }
    static Conn GetConn(LpcValue v)
    {
        int id = (int)Values.ToLong(v);
        lock (Lock) { if (Conns.TryGetValue(id, out var c)) return c; }
        throw new LpcRuntimeException("mmorpg_conn: no such connection: " + id);
    }

    static LpcMapping ConnInfo(Conn c)
    {
        var info = new LpcMapping();
        info[new LpcString("conn")] = new LpcInt(c.Id);
        info[new LpcString("listener")] = new LpcInt(c.ListenerId);
        info[new LpcString("outbound")] = new LpcInt(c.ListenerId == 0 ? 1 : 0);
        info[new LpcString("session")] = new LpcInt(c.SessionId);
        info[new LpcString("remote")] = new LpcString(c.Remote);
        info[new LpcString("closed")] = new LpcInt(c.Closed ? 1 : 0);
        info[new LpcString("connected_ms")] = new LpcInt(c.ConnectedMs);
        info[new LpcString("idle_ms")] = new LpcInt(NowMs() - c.LastActivityMs);
        info[new LpcString("bytes_in")] = new LpcInt(c.BytesIn);
        info[new LpcString("bytes_out")] = new LpcInt(c.BytesOut);
        info[new LpcString("queued_out")] = new LpcInt(c.OutBuffer.Count);
        info[new LpcString("transport")] = new LpcString(c.Kind);
        info[new LpcString("remote_ip")] = new LpcString(c.RemoteIp);
        info[new LpcString("dropped_packets")] = new LpcInt(c.DroppedPackets);
        if (c.WsTarget.Length > 0) info[new LpcString("ws_target")] = new LpcString(c.WsTarget);
        if (ProtocolEfuns.HasSession(c.SessionId))
        {
            var s = ProtocolEfuns.SessionInfo(c.SessionId);
            info[new LpcString("proto")] = s[new LpcString("proto")];
            info[new LpcString("state")] = s[new LpcString("state")];
            info[new LpcString("packets_in")] = s[new LpcString("packets_in")];
            info[new LpcString("packets_out")] = s[new LpcString("packets_out")];
            info[new LpcString("buffered")] = s[new LpcString("buffered")];
        }
        return info;
    }

    static LpcMapping ListenerInfo(Listener l)
    {
        var info = new LpcMapping();
        info[new LpcString("listener")] = new LpcInt(l.Id);
        info[new LpcString("address")] = new LpcString(l.Address);
        info[new LpcString("port")] = new LpcInt(l.Port);
        info[new LpcString("proto")] = new LpcString(l.Proto);
        info[new LpcString("handler")] = l.Handler?.Value ?? LpcValue.Zero;
        info[new LpcString("accepted")] = new LpcInt(l.Accepted);
        info[new LpcString("idle_timeout_ms")] = new LpcInt(l.IdleTimeoutMs);
        info[new LpcString("flush")] = new LpcString(l.Coalesce ? "coalesce" : "immediate");
        info[new LpcString("flush_bytes")] = new LpcInt(l.FlushBytes);
        info[new LpcString("transport")] = new LpcString(l.Kind);
        info[new LpcString("ip_max_connections")] = new LpcInt(l.IpMaxConnections);
        info[new LpcString("ip_connect_limit")] = new LpcInt(l.IpConnectLimit);
        info[new LpcString("ip_connect_window_ms")] = new LpcInt(l.IpConnectWindowMs);
        info[new LpcString("ip_packet_limit")] = new LpcInt(l.IpPacketLimit);
        info[new LpcString("ip_packet_window_ms")] = new LpcInt(l.IpPacketWindowMs);
        info[new LpcString("ip_rate_action")] = new LpcString(l.IpRateAction);
        info[new LpcString("rate_rejected_connections")] = new LpcInt(l.RateRejected);
        info[new LpcString("rate_dropped_packets")] = new LpcInt(l.RateDropped);
        info[new LpcString("rate_disconnected")] = new LpcInt(l.RateDisconnected);
        lock (Lock)
            info[new LpcString("connections")] =
                new LpcInt(Conns.Values.Count(c => c.ListenerId == l.Id && !c.Closed));
        return info;
    }

    // Notify LPC and tear down. Safe to call repeatedly; the disconnect
    // callback fires exactly once, after the socket is closed, so handler
    // code can still read conn info / session state during the callback.
    static void Disconnect(Interpreter i, Conn c, string reason)
    {
        // Best-effort flush of coalesced output so a final packet queued
        // in the same turn as the close is not silently dropped.
        if (!c.Closed && c.OutBuffer.Count > 0)
        {
            try
            {
                var wire = WrapOut(c, c.OutBuffer.ToArray());
                int sent = 0;
                while (sent < wire.Length)
                    sent += c.Socket.Send(wire, sent, wire.Length - sent, SocketFlags.None);
                c.BytesOut += sent;
            }
            catch { }
            c.OutBuffer.Clear();
        }
        lock (Lock)
        {
            if (c.Closed) return;
            c.CloseReason = reason;
            CloseSocket(c);
        }
        if (i != null && c.Handler != null && !c.Handler.Destructed &&
            i.HasFunction(c.Handler, c.OnDisconnect))
            i.CallFunctionSafe(c.Handler, c.OnDisconnect, new LpcInt(c.Id), new LpcString(reason));
        ProtocolEfuns.CloseSession(c.SessionId);
        lock (Lock) Conns.Remove(c.Id);
    }

    static void NotifyError(Interpreter i, Listener l, Conn c, string message)
    {
        var handler = c?.Handler ?? l?.Handler;
        string fn = c?.OnError ?? l?.OnError ?? "on_error";
        if (i != null && handler != null && !handler.Destructed &&
            i.HasFunction(handler, fn))
            i.CallFunctionSafe(handler, fn,
                new LpcInt(c?.Id ?? 0), new LpcString(message));
    }

    static int SendBytes(Interpreter i, Conn c, byte[] wire)
    {
        // Broadcast loops routinely include a just-disconnected peer;
        // report -1 instead of throwing so one dead conn cannot abort
        // delivery to the rest (mirrors socket_write error returns).
        if (c.Closed) return -1;
        if (c.Coalesce)
        {
            // Queue only; the event loop flushes once per turn (or when
            // the buffer reaches flush_bytes), so an AOI broadcast burst
            // to one connection becomes a single socket write. The
            // return value is bytes queued, not bytes on the wire.
            c.OutBuffer.AddRange(wire);
            c.LastActivityMs = NowMs();
            if (c.OutBuffer.Count >= c.FlushBytes) FlushConn(i, c);
            return c.Closed ? -1 : wire.Length;
        }
        return WriteNow(i, c, WrapOut(c, wire));
    }

    static byte[] WrapOut(Conn c, byte[] wire)
    {
        if ((c.Kind != "ws" && c.Kind != "wsproxy") || !c.WsReady) return wire;
        return WsFrame(0x2, wire);
    }

    static byte[] WsFrame(int opcode, byte[] payload)
    {
        using var ms = new MemoryStream();
        ms.WriteByte((byte)(0x80 | opcode));
        if (payload.Length < 126) ms.WriteByte((byte)payload.Length);
        else if (payload.Length <= 0xFFFF)
        {
            ms.WriteByte(126);
            ms.WriteByte((byte)(payload.Length >> 8));
            ms.WriteByte((byte)payload.Length);
        }
        else
        {
            ms.WriteByte(127);
            long n = payload.Length;
            for (int k = 7; k >= 0; k--) ms.WriteByte((byte)(n >> (8 * k)));
        }
        ms.Write(payload, 0, payload.Length);
        return ms.ToArray();
    }

    static int WriteNow(Interpreter i, Conn c, byte[] wire)
    {
        if (c.Closed) return -1;
        try
        {
            int sent = 0;
            while (sent < wire.Length)
                sent += c.Socket.Send(wire, sent, wire.Length - sent, SocketFlags.None);
            c.BytesOut += sent;
            c.LastActivityMs = NowMs();
            return sent;
        }
        catch (Exception e)
        {
            NotifyError(i, null, c, "send failed: " + e.Message);
            Disconnect(i, c, "send_error");
            throw new LpcRuntimeException("mmorpg_conn: send failed: " + e.Message);
        }
    }

    static int FlushConn(Interpreter i, Conn c)
    {
        if (c.Closed || c.OutBuffer.Count == 0) return 0;
        var wire = c.OutBuffer.ToArray();
        c.OutBuffer.Clear();
        return WriteNow(i, c, WrapOut(c, wire));
    }

    /// <summary>Flush every connection's coalesced output. Called by the
    /// event loop once per turn, after handlers and call_outs ran.</summary>
    public static void FlushAll(Interpreter i)
    {
        Conn[] conns;
        lock (Lock) conns = Conns.Values.Where(c => !c.Closed && c.OutBuffer.Count > 0).ToArray();
        foreach (var c in conns)
        {
            try { FlushConn(i, c); }
            catch (LpcRuntimeException) { } // already reported + disconnected
        }
    }

    // v13 診斷：NEOLITH_PACKET_LOG=1 時每封包印一行 [pkt] 到
    // server 視窗（bat 預設開）。判讀分界：浮層有 send、server
    // 無 [pkt] move = 封包沒到 server；有 [pkt] 無 [map] = handler
    // 問題。protocol_error 不受開關控制，一律印（含 head cmd 與
    // bytes 長度），不再只送 LPC on_error。
    static bool PacketLog =>
        Environment.GetEnvironmentVariable("NEOLITH_PACKET_LOG") == "1";

    static int DispatchBytes(Interpreter i, Conn c, Listener l, byte[] bytes)
    {
        int events = 0;
        LpcArray packets;
        try { packets = ProtocolEfuns.FeedSession(c.SessionId, bytes); }
        catch (Exception e)
        {
            int head = bytes.Length >= 2 ? bytes[0] | (bytes[1] << 8) : -1;
            Console.WriteLine("[pkt] protocol_error conn=" + c.Id +
                " kind=" + c.Kind + " bytes=" + bytes.Length +
                " head=" + (head >= 0 ? "0x" + head.ToString("x") : "?") +
                " err=" + e.Message);
            NotifyError(i, l, c, e.Message);
            Disconnect(i, c, "protocol_error");
            return 1;
        }
        // 失同步可見性（v14）：本次 feed 沒解出任何封包、buffer
        // 卻有殘bytes = head 封包不完整。正常分片下一包就補齊；
        // 若 head 是封包表缺的固定長度封包，len 欄讀到 payload
        // 垃圾值，串流會靜默吞掉後續所有封包（實機 load-end 後
        // tick/move 全消失、連線卻活著）。head 變化或每 5 秒印
        // 一行，截圖即能判讀，不再無痕。
        if (PacketLog && packets.Items.Length == 0 && bytes.Length > 0)
        {
            var (buffered, headCmd, expected, known) =
                ProtocolEfuns.SessionPending(c.SessionId);
            long nowMs = NowMs();
            if (headCmd != c.LastPendingHead)
            {
                c.LastPendingHead = headCmd;
                c.PendingSinceMs = nowMs;
                c.LastPendingLogMs = 0;
            }
            // unknown head 立即印（失同步形狀）；known head 只在
            // 卡滿 5 秒未補齊時印，正常 TCP/WS 分片不刷屏。
            bool stuck = headCmd >= 0 &&
                (!known || nowMs - c.PendingSinceMs >= 5000);
            if (buffered > 0 && stuck &&
                nowMs - c.LastPendingLogMs >= 5000)
            {
                c.LastPendingLogMs = nowMs;
                Console.WriteLine("[pkt] waiting conn=" + c.Id +
                    " kind=" + c.Kind + " buffered=" + buffered +
                    " head=" + (headCmd >= 0
                        ? "0x" + headCmd.ToString("x") : "?") +
                    " known=" + (known ? 1 : 0) +
                    " need=" + expected +
                    (known ? "" :
                        " (unknown head cmd: if it is a fixed-length" +
                        " packet missing from the table, the stream" +
                        " is desynced and later packets are swallowed)"));
            }
        }
        if (packets.Items.Length > 0) c.LastPendingHead = -1;
        foreach (var item in packets.Items)
        {
            events++;
            if (c.Closed) break;
            if (item is not LpcMapping packet) continue;
            if (PacketLog)
            {
                long cmd = packet[new LpcString("cmd")] is LpcInt ci
                    ? ci.Value : -1;
                string handler = packet[new LpcString("handler")]
                    is LpcString hs0 ? hs0.ToString() : "(default)";
                Console.WriteLine("[pkt] conn=" + c.Id +
                    " kind=" + c.Kind +
                    " cmd=" + (cmd >= 0 ? "0x" + cmd.ToString("x") : "?") +
                    " handler=" + handler);
            }
            // 封包速率限制（預設關）：超限丟棄計數，或直接斷線。
            if (c.PacketLimit > 0)
            {
                long nowMs = NowMs();
                if (WindowFull(c.PacketTimes, nowMs, c.PacketWindowMs,
                        c.PacketLimit))
                {
                    c.DroppedPackets++;
                    if (l != null) l.RateDropped++;
                    if (c.RateAction == "disconnect")
                    {
                        if (l != null) l.RateDisconnected++;
                        Disconnect(i, c, "rate_limit");
                        return events;
                    }
                    continue;
                }
                c.PacketTimes.Enqueue(nowMs);
            }
            packet[new LpcString("conn")] = new LpcInt(c.Id);
            packet[new LpcString("listener")] = new LpcInt(c.ListenerId);
            packet[new LpcString("session")] = new LpcInt(c.SessionId);
            packet[new LpcString("remote")] = new LpcString(c.Remote);
            packet[new LpcString("transport")] = new LpcString(c.Kind);
            if (c.Handler == null || c.Handler.Destructed) continue;
            string fn = packet[new LpcString("handler")] is LpcString hs
                ? hs.ToString() : null;
            if (string.IsNullOrEmpty(fn) || !i.HasFunction(c.Handler, fn))
                fn = c.OnPacket;
            if (i.HasFunction(c.Handler, fn))
            {
                i.EvalCost = 0;
                long packetStart = LoopProfiler.Start();
                i.CallFunctionSafe(c.Handler, fn, new LpcInt(c.Id), packet);
                LoopProfiler.Record("packet", packetStart);
            }
        }
        return events;
    }

    static bool StartSession(Interpreter i, Conn c, Listener l)
    {
        try { c.SessionId = ProtocolEfuns.CreateSession(c.Proto, LpcValue.Zero); }
        catch (Exception e)
        {
            NotifyError(i, l, null, "session create failed: " + e.Message);
            Disconnect(i, c, "session_error");
            return false;
        }
        if (c.Handler != null && !c.Handler.Destructed &&
            i.HasFunction(c.Handler, c.OnConnect))
        {
            i.EvalCost = 0;
            var r = i.CallFunctionSafe(c.Handler, c.OnConnect,
                new LpcInt(c.Id), ConnInfo(c));
            if (r is LpcInt ri && ri.Value == -1)
            {
                Disconnect(i, c, "rejected");
                return false;
            }
        }
        return true;
    }

    static int FindHeaderEnd(List<byte> b)
    {
        for (int k = 0; k + 3 < b.Count; k++)
            if (b[k] == '\r' && b[k + 1] == '\n' && b[k + 2] == '\r' && b[k + 3] == '\n')
                return k + 4;
        return -1;
    }

    static void RawSend(Conn c, byte[] wire) => RawSend(c, wire, wire.Length);

    static void RawSend(Conn c, byte[] wire, int count)
    {
        int sent = 0;
        while (sent < count)
        {
            try { sent += c.Socket.Send(wire, sent, count - sent, SocketFlags.None); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock)
            {
                // 非阻塞 socket 大檔串流：等可寫再續傳，不整檔進記憶體
                if (!c.Socket.Poll(30_000_000, SelectMode.SelectWrite))
                    throw new TimeoutException("http send timeout");
            }
        }
        c.BytesOut += sent;
    }

    // Range: bytes=start-end / start- / -suffix（單段）；回 false=無 Range
    static bool TryParseRange(string header, long length, out long start, out long end)
    {
        start = 0; end = length - 1;
        if (string.IsNullOrWhiteSpace(header)) return false;
        header = header.Trim();
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        string spec = header[6..].Split(',')[0].Trim();
        int dash = spec.IndexOf('-');
        if (dash < 0) { start = length; return true; }
        string a = spec[..dash].Trim(), b = spec[(dash + 1)..].Trim();
        if (a.Length == 0)
        {
            if (!long.TryParse(b, out long suffix) || suffix <= 0) { start = length; return true; }
            start = Math.Max(0, length - suffix);
        }
        else
        {
            if (!long.TryParse(a, out start) || start < 0) { start = length; return true; }
            if (b.Length > 0 && (!long.TryParse(b, out end) || end < start)) { start = length; return true; }
        }
        if (end >= length) end = length - 1;
        return true;
    }


    static bool HttpPending(Conn c) =>
        c.HttpHeader != null || c.HttpStream != null;

    static void QueueHttp(Interpreter i, Conn c, Listener l, byte[] header,
        FileStream stream = null, long length = 0, string path = "")
    {
        c.HttpHeader = header; c.HttpHeaderOffset = 0;
        c.HttpStream = stream; c.HttpRemaining = length;
        c.HttpSent = 0; c.HttpTotal = length; c.HttpPath = path;
        c.HttpLastProgressMs = NowMs();
        PumpHttp(i, c, l);
    }

    // 每圈只送一小段：byte 上限 + 時間上限，先到先停，下一圈續傳。
    // socket WouldBlock 直接返回等下一圈，不 Poll 等待堵主迴圈。
    static int PumpHttp(Interpreter i, Conn c, Listener l)
    {
        if (c.Closed || !HttpPending(c)) return 0;
        HealthMonitor.SetPhase("http-stream",
            "conn=" + c.Id + " path=" + c.HttpPath
            + " sent=" + c.HttpSent + "/" + c.HttpTotal);
        // v21: GRF 串流每圈預算 4MB/5ms -> 1MB/2ms，
        // 大檔下載不餓死遊戲封包（頓挫主嫌疑之一）。
        long deadline = NowMs() + 2;
        long budget = 1 * 1024 * 1024;
        try
        {
            while (budget > 0 && NowMs() <= deadline)
            {
                if (c.HttpHeader != null)
                {
                    int want = c.HttpHeader.Length - c.HttpHeaderOffset;
                    int n;
                    try { n = c.Socket.Send(c.HttpHeader, c.HttpHeaderOffset, want, SocketFlags.None); }
                    catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock) { break; }
                    if (n <= 0) break;
                    c.HttpHeaderOffset += n; c.BytesOut += n; budget -= n;
                    c.HttpLastProgressMs = NowMs(); c.LastActivityMs = NowMs();
                    if (c.HttpHeaderOffset >= c.HttpHeader.Length) c.HttpHeader = null;
                    continue;
                }
                if (c.HttpStream == null || c.HttpRemaining <= 0)
                {
                    try { c.HttpStream?.Dispose(); } catch { }
                    c.HttpStream = null;
                    Disconnect(i, c, "http_done");
                    return 1;
                }
                var buf = new byte[65536];
                int read = c.HttpStream.Read(buf, 0,
                    (int)Math.Min(Math.Min(buf.Length, c.HttpRemaining), budget));
                if (read <= 0)
                {
                    try { c.HttpStream.Dispose(); } catch { }
                    c.HttpStream = null; c.HttpRemaining = 0;
                    Disconnect(i, c, "http_done");
                    return 1;
                }
                int sent = 0;
                while (sent < read)
                {
                    int n;
                    try { n = c.Socket.Send(buf, sent, read - sent, SocketFlags.None); }
                    catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock) { break; }
                    if (n <= 0) break;
                    sent += n;
                }
                if (sent < read)
                {
                    // 未送出的 bytes 不能丟：倒回檔案位置下一圈重讀。
                    c.HttpStream.Seek(-(read - sent), SeekOrigin.Current);
                }
                if (sent == 0) break;
                c.HttpRemaining -= sent; c.HttpSent += sent;
                c.BytesOut += sent; budget -= sent;
                c.HttpLastProgressMs = NowMs(); c.LastActivityMs = NowMs();
            }
        }
        catch (Exception e)
        {
            NotifyError(i, l, c, "http stream failed: " + e.Message);
            Disconnect(i, c, "http_error");
            return 1;
        }
        if (!c.Closed && HttpPending(c)
            && NowMs() - c.HttpLastProgressMs > 30000)
        {
            NotifyError(i, l, c, "http stream timeout path=" + c.HttpPath
                + " sent=" + c.HttpSent + "/" + c.HttpTotal);
            Disconnect(i, c, "http_timeout");
            return 1;
        }
        return 0;
    }

    // HTTP static file service (mudlib/www): GET/HEAD only, path is
    // canonicalised inside HttpRoot, directory -> index.html.
    static int ProcessHttp(Interpreter i, Conn c, Listener l)
    {
        int end = FindHeaderEnd(c.InBuffer);
        if (end < 0)
        {
            if (c.InBuffer.Count > 65536) Disconnect(i, c, "http_header_too_large");
            return 0;
        }
        string head = Encoding.ASCII.GetString(c.InBuffer.Take(end).ToArray());
        c.InBuffer.Clear();
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ');
        string method = parts.Length > 0 ? parts[0] : "";
        string rawPath = parts.Length > 1 ? parts[1] : "/";
        string query = "";
        int q = rawPath.IndexOf('?');
        if (q >= 0) { query = rawPath[q..]; rawPath = rawPath[..q]; }
        string path = Uri.UnescapeDataString(rawPath);
        string rangeHeader = null;
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("Range", StringComparison.OrdinalIgnoreCase))
                rangeHeader = line[(colon + 1)..].Trim();
        }
        if (method != "GET" && method != "HEAD")
        {
            QueueHttp(i, c, l, Encoding.ASCII.GetBytes(
                "HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            return 1;
        }
        string rel = path.TrimStart('/');
        if (rel.Length == 0 || rel.EndsWith("/")) rel += "index.html";
        string root = Path.GetFullPath(c.HttpRoot);
        string full = Path.GetFullPath(Path.Combine(root, rel));
        // Directory without trailing slash (/ro, /client) -> 301 to /ro/
        // Directly serving index.html breaks relative URLs in the page
        // (./Config.js resolves to /Config.js) and the page hangs on its
        // loading text (2027-01-02 RO PocketNT field report).
        if (!path.EndsWith("/") && Directory.Exists(full) &&
            full.StartsWith(root + Path.DirectorySeparatorChar))
        {
            string loc = rawPath + "/" + query;
            QueueHttp(i, c, l, Encoding.ASCII.GetBytes(
                "HTTP/1.1 301 Moved Permanently\r\nLocation: " + loc +
                "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            return 1;
        }
        if (!full.StartsWith(root + Path.DirectorySeparatorChar) || !File.Exists(full))
        {
            byte[] body = Encoding.UTF8.GetBytes("404 不存在\n");
            byte[] head404 = Encoding.ASCII.GetBytes(
                "HTTP/1.1 404 Not Found\r\nContent-Type: text/plain; charset=utf-8\r\n" +
                "Content-Length: " + body.Length + "\r\nConnection: close\r\n\r\n");
            QueueHttp(i, c, l, method == "GET"
                ? head404.Concat(body).ToArray() : head404);
            return 1;
        }
        long fileLength;
        try { fileLength = new FileInfo(full).Length; }
        catch (Exception e)
        {
            NotifyError(i, l, c, "http stat failed: " + e.Message);
            Disconnect(i, c, "http_error");
            return 1;
        }
        string mime = Path.GetExtension(full).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".svg" => "image/svg+xml",
            ".ico" => "image/x-icon",
            ".txt" or ".md" => "text/plain; charset=utf-8",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".glb" => "model/gltf-binary",
            ".gltf" => "model/gltf+json",
            ".wasm" => "application/wasm",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            ".ttf" => "font/ttf",
            _ => "application/octet-stream",
        };
        bool hasRange = TryParseRange(rangeHeader, fileLength, out long rangeStart, out long rangeEnd);
        if (hasRange && (fileLength == 0 || rangeStart >= fileLength))
        {
            QueueHttp(i, c, l, Encoding.ASCII.GetBytes(
                "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */" + fileLength +
                "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            return 1;
        }
        long sendLength = hasRange ? rangeEnd - rangeStart + 1 : fileLength;
        try
        {
            byte[] header = Encoding.ASCII.GetBytes(
                (hasRange ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n") +
                "Content-Type: " + mime +
                "\r\nContent-Length: " + sendLength +
                "\r\nAccept-Ranges: bytes" +
                (hasRange ? "\r\nContent-Range: bytes " + rangeStart + "-" + rangeEnd + "/" + fileLength : "") +
                "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n");
            FileStream fs = null;
            if (method == "GET" && sendLength > 0)
            {
                // 非阻塞串流：GRF 可超過 2GB；每圈 PumpHttp 只送一小段，
                // 下載期間主迴圈照常處理封包與心跳。
                fs = new FileStream(full, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 65536, FileOptions.SequentialScan);
                if (rangeStart > 0) fs.Seek(rangeStart, SeekOrigin.Begin);
            }
            if (sendLength >= 1024 * 1024)
                Console.WriteLine("[http] stream start conn=" + c.Id
                    + " path=" + LogSafe(path) + " bytes=" + sendLength);
            QueueHttp(i, c, l, header, fs,
                method == "GET" ? sendLength : 0, path);
        }
        catch (Exception e)
        {
            NotifyError(i, l, c, "http stream failed: " + e.Message);
            Disconnect(i, c, "http_error");
        }
        return 1;
    }

    // ws/wsproxy 握手診斷 log（driver console，與 LPC write 同出口）：
    // 成功帶 target/proto、forbidden 帶被拒 target、bad handshake
    // 帶 path。沒有這三行，瀏覽器連不上時 server 端完全無痕
    // （forbidden/bad 在 handler 設定前就斷線，on_disconnect 不觸發）。
    // path/target 是對端輸入：去控制字元並截斷，防 log 注入刷屏。
    static string LogSafe(string s)
    {
        if (string.IsNullOrEmpty(s)) return "-";
        var sb = new StringBuilder();
        foreach (char ch in s)
        {
            if (sb.Length >= 128) { sb.Append("..."); break; }
            sb.Append(ch > ' ' && ch < 0x7f ? ch : '?');
        }
        return sb.ToString();
    }

    static void WsLog(Conn c, string what) =>
        Console.WriteLine("[" + c.Kind + "] " + what +
            " conn=" + c.Id + " remote=" + LogSafe(c.Remote));

    // WebSocket upgrade (RFC 6455). Fixed ws: path ignored. wsproxy
    // (roBrowser shape): path "/<target host:port>" selects a whitelisted
    // route; anything else is refused -- never an open proxy.
    static int ProcessWsHandshake(Interpreter i, Conn c, Listener l)
    {
        int end = FindHeaderEnd(c.InBuffer);
        if (end < 0)
        {
            if (c.InBuffer.Count > 65536)
            {
                WsLog(c, "bad handshake: header too large");
                Disconnect(i, c, "ws_header_too_large");
            }
            return 0;
        }
        string head = Encoding.ASCII.GetString(c.InBuffer.Take(end).ToArray());
        c.InBuffer.RemoveRange(0, end);
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ');
        string path = parts.Length > 1 ? parts[1] : "/";
        string key = null;
        string protocol = null;
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string name = line[..colon].Trim();
            if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                key = line[(colon + 1)..].Trim();
            else if (name.Equals("Sec-WebSocket-Protocol", StringComparison.OrdinalIgnoreCase))
            {
                // 客戶端有要求子協定時 101 必須回選一個，否則瀏覽器斷握手
                string first = line[(colon + 1)..].Split(',')[0].Trim();
                if (first.Length > 0 && first.All(ch =>
                        char.IsLetterOrDigit(ch) || "!#$%&'*+-.^_`|~".Contains(ch)))
                    protocol = first;
            }
        }
        if (key == null)
        {
            WsLog(c, "bad handshake: no Sec-WebSocket-Key path=" + LogSafe(path));
            RawSend(c, Encoding.ASCII.GetBytes(
                "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            Disconnect(i, c, "ws_bad_handshake");
            return 1;
        }
        if (c.Kind == "wsproxy")
        {
            string target = Uri.UnescapeDataString(path.TrimStart('/'));
            int qq = target.IndexOf('?');
            if (qq >= 0) target = target[..qq];
            if (!c.Routes.TryGetValue(target, out var route))
            {
                WsLog(c, "forbidden target=" + LogSafe(target) +
                    " (not in whitelist, " + c.Routes.Count + " routes)");
                RawSend(c, Encoding.ASCII.GetBytes(
                    "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                Disconnect(i, c, "wsproxy_forbidden");
                return 1;
            }
            c.WsTarget = target;
            c.Proto = route.Proto;
            c.Handler = route.Handler;
        }
        string accept = Convert.ToBase64String(SHA1.HashData(
            Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        RawSend(c, Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
            "Connection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n" +
            (protocol != null ? "Sec-WebSocket-Protocol: " + protocol + "\r\n" : "") +
            "\r\n"));
        c.WsReady = true;
        WsLog(c, "handshake ok" +
            (c.WsTarget.Length > 0 ? " target=" + LogSafe(c.WsTarget) : "") +
            " proto=" + LogSafe(c.Proto));
        if (!StartSession(i, c, l)) return 1;
        // bytes already buffered past the header are ws frames
        return 1 + ProcessWsFrames(i, c, l);
    }

    static int ProcessWsFrames(Interpreter i, Conn c, Listener l)
    {
        int events = 0;
        while (!c.Closed)
        {
            if (c.InBuffer.Count < 2) break;
            int b0 = c.InBuffer[0], b1 = c.InBuffer[1];
            bool fin = (b0 & 0x80) != 0;
            int opcode = b0 & 0x0F;
            bool masked = (b1 & 0x80) != 0;
            long len = b1 & 0x7F;
            int off = 2;
            if (len == 126)
            {
                if (c.InBuffer.Count < off + 2) break;
                len = (c.InBuffer[off] << 8) | c.InBuffer[off + 1];
                off += 2;
            }
            else if (len == 127)
            {
                if (c.InBuffer.Count < off + 8) break;
                len = 0;
                for (int k = 0; k < 8; k++) len = (len << 8) | c.InBuffer[off + k];
                off += 8;
            }
            if (len > 16 * 1024 * 1024)
            {
                Disconnect(i, c, "ws_frame_too_large");
                return events + 1;
            }
            byte[] mask = null;
            if (masked)
            {
                if (c.InBuffer.Count < off + 4) break;
                mask = c.InBuffer.Skip(off).Take(4).ToArray();
                off += 4;
            }
            if (c.InBuffer.Count < off + len) break;
            byte[] payload = c.InBuffer.Skip(off).Take((int)len).ToArray();
            c.InBuffer.RemoveRange(0, off + (int)len);
            if (mask != null)
                for (int k = 0; k < payload.Length; k++)
                    payload[k] ^= mask[k & 3];
            events++;
            switch (opcode)
            {
                case 0x8: // close
                    try { RawSend(c, WsFrame(0x8, payload.Take(2).ToArray())); } catch { }
                    Disconnect(i, c, "ws_closed_by_peer");
                    return events;
                case 0x9: // ping -> pong
                    try { RawSend(c, WsFrame(0xA, payload)); } catch { }
                    break;
                case 0xA: // pong
                    break;
                case 0x1:
                case 0x2:
                    if (fin)
                    {
                        events += DispatchBytes(i, c, l, payload);
                    }
                    else
                    {
                        c.WsFragmentOpcode = opcode;
                        c.WsFragment.Clear();
                        c.WsFragment.AddRange(payload);
                    }
                    break;
                case 0x0: // continuation
                    if (c.WsFragmentOpcode < 0)
                    {
                        Disconnect(i, c, "ws_bad_fragment");
                        return events;
                    }
                    c.WsFragment.AddRange(payload);
                    if (fin)
                    {
                        var whole = c.WsFragment.ToArray();
                        c.WsFragment.Clear();
                        c.WsFragmentOpcode = -1;
                        events += DispatchBytes(i, c, l, whole);
                    }
                    break;
                default:
                    Disconnect(i, c, "ws_bad_opcode");
                    return events;
            }
        }
        return events;
    }

    /// <summary>
    /// One transport turn: accept pending connections, read available bytes,
    /// feed the protocol engine, dispatch packets, enforce idle timeouts.
    /// Called by the event loop; also exposed as mmorpg_transport_poll().
    /// Returns the number of events handled (accepts + packets + disconnects).
    /// </summary>
    public static int Poll(Interpreter i)
    {
        int events = 0;
        Listener[] listeners;
        Conn[] conns;
        lock (Lock)
        {
            listeners = Listeners.Values.Where(l => !l.Closed).ToArray();
            conns = Conns.Values.ToArray();
        }

        foreach (var l in listeners)
        {
            try
            {
                while (l.Tcp.Pending())
                {
                    var socket = l.Tcp.AcceptSocket();
                    socket.NoDelay = true;
                    socket.Blocking = false;
                    events++;
                    string remoteIp =
                        (socket.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";
                    lock (Lock)
                    {
                        int active = Conns.Values.Count(c => c.ListenerId == l.Id && !c.Closed);
                        if (l.MaxConnections > 0 && active >= l.MaxConnections)
                        {
                            try { socket.Close(); } catch { }
                            NotifyError(i, l, null, "max_connections reached");
                            continue;
                        }
                        // per-IP 連線限制（預設關）：同時連線數與
                        // 視窗內新連線速率，超限拒絕並計數。
                        string rateWhy = null;
                        if (l.IpMaxConnections > 0 &&
                            Conns.Values.Count(c => c.ListenerId == l.Id &&
                                !c.Closed && c.RemoteIp == remoteIp)
                                >= l.IpMaxConnections)
                            rateWhy = "ip_max_connections";
                        else if (l.IpConnectLimit > 0)
                        {
                            if (!l.ConnectTimes.TryGetValue(remoteIp, out var q))
                                l.ConnectTimes[remoteIp] = q = new Queue<long>();
                            if (WindowFull(q, NowMs(), l.IpConnectWindowMs,
                                    l.IpConnectLimit))
                                rateWhy = "ip_connect_limit";
                            else
                                q.Enqueue(NowMs());
                        }
                        if (rateWhy != null)
                        {
                            l.RateRejected++;
                            try { socket.Close(); } catch { }
                            NotifyError(i, l, null,
                                "rate_limit: " + rateWhy + " from " + remoteIp);
                            continue;
                        }
                    }
                    var conn = new Conn
                    {
                        Id = _nextConn++,
                        ListenerId = l.Id,
                        Proto = l.Proto,
                        Handler = l.Handler,
                        OnConnect = l.OnConnect,
                        OnPacket = l.OnPacket,
                        OnDisconnect = l.OnDisconnect,
                        OnError = l.OnError,
                        IdleTimeoutMs = l.IdleTimeoutMs,
                        Coalesce = l.Coalesce,
                        FlushBytes = l.FlushBytes,
                        Socket = socket,
                        Remote = socket.RemoteEndPoint?.ToString() ?? "",
                        ConnectedMs = NowMs(),
                        LastActivityMs = NowMs(),
                        Kind = l.Kind,
                        HttpRoot = l.HttpRoot,
                        Routes = l.Routes,
                        RemoteIp = remoteIp,
                        PacketLimit = l.IpPacketLimit,
                        PacketWindowMs = l.IpPacketWindowMs,
                        RateAction = l.IpRateAction,
                    };
                    lock (Lock) { Conns[conn.Id] = conn; l.Accepted++; }
                    // tcp: session + on_connect now. ws/wsproxy/http:
                    // deferred until the HTTP request/upgrade is parsed.
                    if (l.Kind == "tcp" && !StartSession(i, conn, l)) events++;
                }
            }
            catch (SocketException e) { NotifyError(i, l, null, "accept failed: " + e.Message); }
            catch (ObjectDisposedException) { }
        }

        // refresh: include connections accepted this turn
        lock (Lock) conns = Conns.Values.ToArray();
        foreach (var c in conns)
        {
            if (c.Closed) continue;
            Listener l;
            lock (Lock) Listeners.TryGetValue(c.ListenerId, out l);
            try
            {
                if (HttpPending(c))
                {
                    events += PumpHttp(i, c, l);
                    continue;
                }
                if (c.Socket.Poll(0, SelectMode.SelectRead))
                {
                    var buf = new byte[65536];
                    int n = c.Socket.Receive(buf);
                    if (n <= 0)
                    {
                        Disconnect(i, c, "closed_by_peer");
                        events++;
                        continue;
                    }
                    c.BytesIn += n;
                    c.LastActivityMs = NowMs();
                    if (c.Kind == "http")
                    {
                        c.InBuffer.AddRange(buf[..n]);
                        try { events += ProcessHttp(i, c, l); }
                        catch (Exception e)
                        {
                            NotifyError(i, l, c, "http failed: " + e.Message);
                            Disconnect(i, c, "http_error");
                            events++;
                        }
                    }
                    else if (c.Kind == "ws" || c.Kind == "wsproxy")
                    {
                        c.InBuffer.AddRange(buf[..n]);
                        events += c.WsReady
                            ? ProcessWsFrames(i, c, l)
                            : ProcessWsHandshake(i, c, l);
                    }
                    else
                    {
                        events += DispatchBytes(i, c, l, buf[..n]);
                    }
                }
                else if (c.IdleTimeoutMs > 0 &&
                         NowMs() - c.LastActivityMs > c.IdleTimeoutMs)
                {
                    Disconnect(i, c, "idle_timeout");
                    events++;
                }
            }
            catch (SocketException e)
            {
                NotifyError(i, l, c, "receive failed: " + e.Message);
                Disconnect(i, c, "receive_error");
                events++;
            }
            catch (ObjectDisposedException)
            {
                Disconnect(i, c, "closed");
                events++;
            }
        }
        FlushAll(i);
        return events;
    }

    public static void Register(EfunTable t)
    {
        // mmorpg_listen(port, proto, handler[, options]) -> listener id.
        // port 0 picks an ephemeral port (see mmorpg_listener_info).
        // options: address, on_connect, on_packet, on_disconnect, on_error,
        //          idle_timeout_ms, max_connections,
        //          flush ("immediate" default | "coalesce": queue sends and
        //          write once per event-loop turn), flush_bytes (coalesce
        //          buffer threshold for an early flush, default 8192).
        t.Add("mmorpg_listen", (i, a) =>
        {
            int port = (int)Values.ToLong(a[0]);
            string proto = Values.ToText(a[1]);
            if (!ProtocolEfuns.HasProto(proto))
                throw new LpcRuntimeException("mmorpg_listen: no such protocol: " + proto);
            var handler = i.Objects.ObjectFromValue(a[2])
                ?? throw new LpcRuntimeException("mmorpg_listen: handler must be an object");
            var opts = a.Length > 3 ? a[3] as LpcMapping : null;
            if (a.Length > 3 && opts == null)
                throw new LpcRuntimeException("mmorpg_listen: options must be a mapping");
            var l = new Listener
            {
                Proto = proto,
                Handler = handler,
                Address = GetStr(opts, "address", "0.0.0.0"),
                OnConnect = GetStr(opts, "on_connect", "on_connect"),
                OnPacket = GetStr(opts, "on_packet", "on_packet"),
                OnDisconnect = GetStr(opts, "on_disconnect", "on_disconnect"),
                OnError = GetStr(opts, "on_error", "on_error"),
                IdleTimeoutMs = GetInt(opts, "idle_timeout_ms", 0),
                MaxConnections = (int)GetInt(opts, "max_connections", 0),
                FlushBytes = (int)GetInt(opts, "flush_bytes", 8192),
            };
            string flush = GetStr(opts, "flush", "immediate");
            if (flush != "immediate" && flush != "coalesce")
                throw new LpcRuntimeException("mmorpg_listen: flush must be immediate|coalesce");
            if (l.FlushBytes <= 0)
                throw new LpcRuntimeException("mmorpg_listen: flush_bytes must be positive");
            l.Coalesce = flush == "coalesce";
            l.Kind = GetStr(opts, "transport", "tcp");
            if (l.Kind != "tcp" && l.Kind != "ws")
                throw new LpcRuntimeException(
                    "mmorpg_listen: transport must be tcp|ws");
            ApplyRateOptions(l, opts, "mmorpg_listen");
            var ip = l.Address is "0.0.0.0" or "" or "*"
                ? IPAddress.Any : IPAddress.Parse(l.Address);
            l.Tcp = new TcpListener(ip, port);
            try { l.Tcp.Start(); }
            catch (SocketException e)
            {
                throw new LpcRuntimeException("mmorpg_listen: cannot bind " +
                    l.Address + ":" + port + ": " + e.Message);
            }
            l.Port = ((IPEndPoint)l.Tcp.LocalEndpoint).Port;
            lock (Lock) { l.Id = _nextListener++; Listeners[l.Id] = l; }
            return new LpcInt(l.Id);
        });
        // mmorpg_http_listen(port, root[, options]) -> listener id:
        // generic static HTTP service (GET/HEAD, index.html, path
        // canonicalised inside root). root is a mudlib path ("/www").
        // options: address, idle_timeout_ms, max_connections.
        t.Add("mmorpg_http_listen", (i, a) =>
        {
            int port = (int)Values.ToLong(a[0]);
            string root = Values.ToText(a[1]);
            var opts = a.Length > 2 ? a[2] as LpcMapping : null;
            if (a.Length > 2 && opts == null)
                throw new LpcRuntimeException("mmorpg_http_listen: options must be a mapping");
            string full = Path.GetFullPath(Path.Combine(
                i.Config.MudlibDirectory, root.TrimStart('/')));
            if (!Directory.Exists(full))
                throw new LpcRuntimeException("mmorpg_http_listen: no such directory: " + root);
            var l = new Listener
            {
                Kind = "http",
                Proto = "",
                Handler = null,
                HttpRoot = full,
                Address = GetStr(opts, "address", "0.0.0.0"),
                IdleTimeoutMs = GetInt(opts, "idle_timeout_ms", 30000),
                MaxConnections = (int)GetInt(opts, "max_connections", 0),
            };
            ApplyRateOptions(l, opts, "mmorpg_http_listen");
            var ip = l.Address is "0.0.0.0" or "" or "*"
                ? IPAddress.Any : IPAddress.Parse(l.Address);
            l.Tcp = new TcpListener(ip, port);
            try { l.Tcp.Start(); }
            catch (SocketException e)
            {
                throw new LpcRuntimeException("mmorpg_http_listen: cannot bind " +
                    l.Address + ":" + port + ": " + e.Message);
            }
            l.Port = ((IPEndPoint)l.Tcp.LocalEndpoint).Port;
            lock (Lock) { l.Id = _nextListener++; Listeners[l.Id] = l; }
            return new LpcInt(l.Id);
        });
        // mmorpg_wsproxy_listen(port, routes[, options]) -> listener id:
        // roBrowser wsProxy shape, built in. The client connects
        // ws://host:port/<target host:port>; routes is a whitelist
        // mapping target -> ({ proto, handler }) (or
        // ([ "proto":, "handler": ])). Unlisted targets get 403 --
        // this is never an open proxy. Binary frames carry the routed
        // protocol's byte stream unchanged (ro packets included).
        t.Add("mmorpg_wsproxy_listen", (i, a) =>
        {
            int port = (int)Values.ToLong(a[0]);
            var routes = a[1] as LpcMapping ?? throw new LpcRuntimeException(
                "mmorpg_wsproxy_listen: routes must be a mapping");
            var opts = a.Length > 2 ? a[2] as LpcMapping : null;
            if (a.Length > 2 && opts == null)
                throw new LpcRuntimeException("mmorpg_wsproxy_listen: options must be a mapping");
            var l = new Listener
            {
                Kind = "wsproxy",
                Proto = "",
                Handler = null,
                Address = GetStr(opts, "address", "0.0.0.0"),
                OnConnect = GetStr(opts, "on_connect", "on_connect"),
                OnPacket = GetStr(opts, "on_packet", "on_packet"),
                OnDisconnect = GetStr(opts, "on_disconnect", "on_disconnect"),
                OnError = GetStr(opts, "on_error", "on_error"),
                IdleTimeoutMs = GetInt(opts, "idle_timeout_ms", 0),
                MaxConnections = (int)GetInt(opts, "max_connections", 0),
                FlushBytes = (int)GetInt(opts, "flush_bytes", 8192),
            };
            string flush = GetStr(opts, "flush", "immediate");
            if (flush != "immediate" && flush != "coalesce")
                throw new LpcRuntimeException("mmorpg_wsproxy_listen: flush must be immediate|coalesce");
            l.Coalesce = flush == "coalesce";
            ApplyRateOptions(l, opts, "mmorpg_wsproxy_listen");
            foreach (var kv in routes.Entries())
            {
                string target = Values.ToText(kv.Key);
                string proto; LpcObjectInstance handler;
                if (kv.Value is LpcArray arr && arr.Items.Length >= 2)
                {
                    proto = Values.ToText(arr.Items[0]);
                    handler = i.Objects.ObjectFromValue(arr.Items[1]);
                }
                else if (kv.Value is LpcMapping m)
                {
                    proto = GetStr(m, "proto", "");
                    handler = i.Objects.ObjectFromValue(Get(m, "handler"));
                }
                else throw new LpcRuntimeException(
                    "mmorpg_wsproxy_listen: route " + target + " must be ({proto, handler})");
                if (!ProtocolEfuns.HasProto(proto))
                    throw new LpcRuntimeException(
                        "mmorpg_wsproxy_listen: no such protocol: " + proto);
                if (handler == null)
                    throw new LpcRuntimeException(
                        "mmorpg_wsproxy_listen: route " + target + " handler must be an object");
                l.Routes[target] = (proto, handler);
            }
            if (l.Routes.Count == 0)
                throw new LpcRuntimeException("mmorpg_wsproxy_listen: routes must not be empty");
            var ip = l.Address is "0.0.0.0" or "" or "*"
                ? IPAddress.Any : IPAddress.Parse(l.Address);
            l.Tcp = new TcpListener(ip, port);
            try { l.Tcp.Start(); }
            catch (SocketException e)
            {
                throw new LpcRuntimeException("mmorpg_wsproxy_listen: cannot bind " +
                    l.Address + ":" + port + ": " + e.Message);
            }
            l.Port = ((IPEndPoint)l.Tcp.LocalEndpoint).Port;
            lock (Lock) { l.Id = _nextListener++; Listeners[l.Id] = l; }
            return new LpcInt(l.Id);
        });
        // mmorpg_connect(address, port, proto, handler[, options]) ->
        // conn id: outbound twin of mmorpg_listen, for inter-server
        // channels. Same options/callbacks; the packet table handler
        // names dispatch on the handler object exactly as inbound.
        // Connect is synchronous (loopback/LAN peers); a refused peer
        // throws, so LPC reconnect logic catches and retries.
        t.Add("mmorpg_connect", (i, a) =>
        {
            string address = Values.ToText(a[0]);
            int port = (int)Values.ToLong(a[1]);
            string proto = Values.ToText(a[2]);
            if (!ProtocolEfuns.HasProto(proto))
                throw new LpcRuntimeException("mmorpg_connect: no such protocol: " + proto);
            var handler = i.Objects.ObjectFromValue(a[3])
                ?? throw new LpcRuntimeException("mmorpg_connect: handler must be an object");
            var opts = a.Length > 4 ? a[4] as LpcMapping : null;
            if (a.Length > 4 && opts == null)
                throw new LpcRuntimeException("mmorpg_connect: options must be a mapping");
            string flush = GetStr(opts, "flush", "immediate");
            if (flush != "immediate" && flush != "coalesce")
                throw new LpcRuntimeException("mmorpg_connect: flush must be immediate|coalesce");
            var socket = new Socket(AddressFamily.InterNetwork,
                SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.Connect(address, port);
            }
            catch (Exception e)
            {
                try { socket.Close(); } catch { }
                throw new LpcRuntimeException("mmorpg_connect: cannot connect " +
                    address + ":" + port + ": " + e.Message);
            }
            socket.NoDelay = true;
            socket.Blocking = false;
            var conn = new Conn
            {
                Id = _nextConn++,
                ListenerId = 0,
                Proto = proto,
                Handler = handler,
                OnConnect = GetStr(opts, "on_connect", "on_connect"),
                OnPacket = GetStr(opts, "on_packet", "on_packet"),
                OnDisconnect = GetStr(opts, "on_disconnect", "on_disconnect"),
                OnError = GetStr(opts, "on_error", "on_error"),
                IdleTimeoutMs = GetInt(opts, "idle_timeout_ms", 0),
                Coalesce = flush == "coalesce",
                FlushBytes = (int)GetInt(opts, "flush_bytes", 8192),
                Socket = socket,
                Remote = socket.RemoteEndPoint?.ToString() ?? "",
                ConnectedMs = NowMs(),
                LastActivityMs = NowMs(),
            };
            if (conn.FlushBytes <= 0)
            {
                try { socket.Close(); } catch { }
                throw new LpcRuntimeException("mmorpg_connect: flush_bytes must be positive");
            }
            try { conn.SessionId = ProtocolEfuns.CreateSession(proto, LpcValue.Zero); }
            catch (Exception e)
            {
                try { socket.Close(); } catch { }
                throw new LpcRuntimeException("mmorpg_connect: session create failed: " + e.Message);
            }
            lock (Lock) Conns[conn.Id] = conn;
            if (!handler.Destructed && i.HasFunction(handler, conn.OnConnect))
            {
                i.EvalCost = 0;
                var r = i.CallFunctionSafe(handler, conn.OnConnect,
                    new LpcInt(conn.Id), ConnInfo(conn));
                if (r is LpcInt ri && ri.Value == -1)
                {
                    Disconnect(i, conn, "rejected");
                    return new LpcInt(0);
                }
            }
            return new LpcInt(conn.Id);
        });
        t.Add("mmorpg_listener_close", (i, a) =>
        {
            int id = (int)Values.ToLong(a[0]);
            Listener l;
            Conn[] mine;
            lock (Lock)
            {
                if (!Listeners.TryGetValue(id, out l)) return new LpcInt(0);
                Listeners.Remove(id);
                l.Closed = true;
                mine = Conns.Values.Where(c => c.ListenerId == id).ToArray();
            }
            try { l.Tcp?.Stop(); } catch { }
            foreach (var c in mine) Disconnect(i, c, "listener_closed");
            return new LpcInt(1);
        });
        t.Add("mmorpg_listener_info", (i, a) => ListenerInfo(GetListener(a[0])));
        // 事後調整 per-IP rate limit（同 listen options 形狀）；
        // 封包層設定同步套用到既有連線。回傳 listener_info。
        t.Add("mmorpg_listener_set_rate", (i, a) =>
        {
            var l = GetListener(a[0]);
            var opts = a.Length > 1 ? a[1] as LpcMapping : null;
            if (opts == null)
                throw new LpcRuntimeException(
                    "mmorpg_listener_set_rate: options must be a mapping");
            ApplyRateOptions(l, opts, "mmorpg_listener_set_rate");
            lock (Lock)
                foreach (var c in Conns.Values.Where(
                             c => c.ListenerId == l.Id && !c.Closed))
                {
                    c.PacketLimit = l.IpPacketLimit;
                    c.PacketWindowMs = l.IpPacketWindowMs;
                    c.RateAction = l.IpRateAction;
                }
            return ListenerInfo(l);
        });
        t.Add("mmorpg_listeners", (i, a) =>
        {
            lock (Lock)
                return new LpcArray(Listeners.Keys.OrderBy(x => x)
                    .Select(x => (LpcValue)new LpcInt(x)).ToArray());
        });
        t.Add("mmorpg_connections", (i, a) =>
        {
            lock (Lock)
            {
                var q = Conns.Values.Where(c => !c.Closed);
                if (a.Length > 0)
                {
                    int lid = (int)Values.ToLong(a[0]);
                    q = q.Where(c => c.ListenerId == lid);
                }
                return new LpcArray(q.OrderBy(c => c.Id)
                    .Select(c => (LpcValue)new LpcInt(c.Id)).ToArray());
            }
        });
        t.Add("mmorpg_conn_info", (i, a) => ConnInfo(GetConn(a[0])));
        // Encode with the connection's protocol session and write the socket.
        t.Add("mmorpg_conn_send", (i, a) =>
        {
            var c = GetConn(a[0]);
            var wire = ProtocolEfuns.EncodeSession(c.SessionId, Values.ToLong(a[1]), a[2]);
            return new LpcInt(SendBytes(i, c, wire));
        });
        // Broadcast one packet to many connections with encode-once
        // sharing (ProtocolEfuns.EncodeBroadcast): connections whose
        // session crypto state yields identical wire bytes share one
        // encode; divergent state encodes separately. Duplicate conn
        // ids are sent once; closed/unknown conns count as failed
        // instead of aborting delivery to the rest. Returns
        // ([ "sent":, "failed":, "encodes":, "groups":, "bytes": ]).
        t.Add("mmorpg_broadcast", (i, a) =>
        {
            var ids = (a[0] as LpcArray ?? throw new LpcRuntimeException(
                "mmorpg_broadcast: connections must be an array"))
                .Items.Select(v => (int)Values.ToLong(v)).Distinct().ToList();
            var live = new List<Conn>();
            int failed = 0;
            lock (Lock)
            {
                foreach (var id in ids)
                {
                    if (Conns.TryGetValue(id, out var c) && !c.Closed) live.Add(c);
                    else failed++;
                }
            }
            var info = new LpcMapping();
            if (live.Count == 0)
            {
                info[new LpcString("sent")] = new LpcInt(0);
                info[new LpcString("failed")] = new LpcInt(failed);
                info[new LpcString("encodes")] = new LpcInt(0);
                info[new LpcString("groups")] = new LpcInt(0);
                info[new LpcString("bytes")] = new LpcInt(0);
                return info;
            }
            var (results, encodes, groups) = ProtocolEfuns.EncodeBroadcast(
                live.Select(c => c.SessionId).ToList(),
                Values.ToLong(a[1]), a[2]);
            var wireOf = results.ToDictionary(r => r.SessionId, r => r.Wire);
            int sent = 0;
            long bytes = 0;
            foreach (var c in live)
            {
                try
                {
                    int n = SendBytes(i, c, wireOf[c.SessionId]);
                    if (n < 0) failed++;
                    else { sent++; bytes += n; }
                }
                catch (LpcRuntimeException) { failed++; } // already reported
            }
            info[new LpcString("sent")] = new LpcInt(sent);
            info[new LpcString("failed")] = new LpcInt(failed);
            info[new LpcString("encodes")] = new LpcInt(encodes);
            info[new LpcString("groups")] = new LpcInt(groups);
            info[new LpcString("bytes")] = new LpcInt(bytes);
            return info;
        });
        t.Add("mmorpg_conn_send_raw", (i, a) =>
        {
            var c = GetConn(a[0]);
            var wire = a[1] switch
            {
                LpcBuffer b => b.Bytes,
                LpcString s => s.Bytes,
                _ => throw new LpcRuntimeException("mmorpg_conn_send_raw: expected buffer or string"),
            };
            return new LpcInt(SendBytes(i, c, wire));
        });
        // Force out any coalesced bytes for one connection now.
        t.Add("mmorpg_conn_flush", (i, a) =>
        {
            var c = GetConn(a[0]);
            return new LpcInt(FlushConn(i, c));
        });
        t.Add("mmorpg_conn_close", (i, a) =>
        {
            int id = (int)Values.ToLong(a[0]);
            Conn c;
            lock (Lock) Conns.TryGetValue(id, out c);
            if (c == null || c.Closed) return new LpcInt(0);
            Disconnect(i, c, a.Length > 1 ? Values.ToText(a[1]) : "closed_by_server");
            return new LpcInt(1);
        });
        // Manual transport turn (event loop already polls every iteration).
        // Also polls the sockets package so LPC loopback clients progress.
        t.Add("mmorpg_transport_poll", (i, a) =>
        {
            SocketEfuns.Poll(i);
            return new LpcInt(Poll(i));
        });
    }
}
