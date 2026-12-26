using System.Net;
using System.Net.Sockets;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>FluffOS sockets package: stream/datagram sockets with LPC callbacks.</summary>
public static class SocketEfuns
{
    sealed class Sock
    {
        public int Fd;
        public int Mode;
        public Socket Socket;
        public LpcObjectInstance Owner;
        public string ReadCb, CloseCb, ListenCb, WriteCb;
        public bool Bound, Listening, Connected, Closed;
        public Dictionary<int, LpcValue> Options = new();
        public Socket PendingAccept;
    }

    static readonly Dictionary<int, Sock> Socks = new();
    static int _nextFd = 0;

    const int EESUCCESS = 1, EEFDRANGE = -5, EEBADF = -6, EEISBOUND = -8, EEBIND = -10,
        EEMODENOTSUPP = -12, EENOADDR = -13, EELISTEN = -15, EEACCEPT = -19,
        EEBADADDR = -21, EECONNREFUSED = -23, EECONNECT = -24, EENOTCONN = -25, EESEND = -28;

    static Sock Get(LpcValue v)
    {
        long fd = Values.ToLong(v);
        return fd >= 0 && fd <= int.MaxValue && Socks.TryGetValue((int)fd, out var s) && !s.Closed ? s : null;
    }

    static (string Host, int Port)? ParseAddr(string addr)
    {
        int sp = addr.LastIndexOf(' ');
        if (sp < 0 || !int.TryParse(addr[(sp + 1)..], out int port)) return null;
        return (addr[..sp], port);
    }

    public static void Poll(Interpreter i)
    {
        foreach (var s in Socks.Values.ToArray())
        {
            if (s.Closed || s.Socket == null) continue;
            try
            {
                if (s.Listening && s.Socket.Poll(0, SelectMode.SelectRead))
                {
                    s.PendingAccept = s.Socket.Accept();
                    if (s.ListenCb != null && s.Owner != null && !s.Owner.Destructed)
                        i.CallFunctionSafe(s.Owner, s.ListenCb, new LpcInt(s.Fd));
                }
                else if (s.Connected && s.Socket.Poll(0, SelectMode.SelectRead))
                {
                    var buf = new byte[65536];
                    int n = s.Mode is 2 or 4
                        ? s.Socket.Receive(buf)
                        : s.Socket.Receive(buf);
                    if (n == 0)
                    {
                        var cb = s.CloseCb; var owner = s.Owner; int fd = s.Fd;
                        CloseSock(s);
                        if (cb != null && owner != null && !owner.Destructed)
                            i.CallFunctionSafe(owner, cb, new LpcInt(fd));
                    }
                    else if (s.ReadCb != null && s.Owner != null && !s.Owner.Destructed)
                    {
                        LpcValue msg = s.Mode is 3 or 4 or 6
                            ? new LpcBuffer(buf[..n])
                            : new LpcString(buf[..n]);
                        i.CallFunctionSafe(s.Owner, s.ReadCb, new LpcInt(s.Fd), msg);
                    }
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }
    }

    static void CloseSock(Sock s)
    {
        s.Closed = true;
        try { s.Socket?.Close(); } catch { }
    }

    public static void CloseOwnedBy(LpcObjectInstance owner)
    {
        foreach (var s in Socks.Values.Where(s => !s.Closed && s.Owner == owner).ToArray())
            CloseSock(s);
    }

    static string EndPointText(Sock s, bool local)
    {
        try { return (local ? s.Socket?.LocalEndPoint : s.Socket?.RemoteEndPoint)?.ToString() ?? ""; }
        catch { return ""; }
    }

    public static void Register(EfunTable t)
    {
        t.Add("socket_create", (i, a) =>
        {
            int mode = (int)Values.ToLong(a[0]);
            if (mode < 0 || mode > 6) return new LpcInt(EEMODENOTSUPP);
            var sock = new Socket(AddressFamily.InterNetwork,
                mode is 2 or 4 ? SocketType.Dgram : SocketType.Stream,
                mode is 2 or 4 ? ProtocolType.Udp : ProtocolType.Tcp);
            sock.Blocking = false;
            int fd = _nextFd++;
            Socks[fd] = new Sock
            {
                Fd = fd, Mode = mode, Socket = sock, Owner = i.CurrentObject,
                ReadCb = a.Length > 1 ? Values.ToText(a[1]) : null,
                CloseCb = a.Length > 2 ? Values.ToText(a[2]) : null,
            };
            return new LpcInt(fd);
        });
        t.Add("socket_close", (i, a) =>
        {
            var s = Get(a[0]);
            if (s == null) return new LpcInt(EEBADF);
            CloseSock(s);
            return new LpcInt(EESUCCESS);
        });
        t.Add("socket_bind", (i, a) =>
        {
            var s = Get(a[0]);
            if (s == null) return new LpcInt(EEBADF);
            if (s.Bound) return new LpcInt(EEISBOUND);
            try
            {
                if (a[1] is LpcString addrStr)
                {
                    var parsed = ParseAddr(Values.ToText(a[1]));
                    if (parsed == null || parsed.Value.Host.Length > 255) return new LpcInt(EEBADADDR);
                    s.Socket.Bind(new IPEndPoint(IPAddress.Parse(parsed.Value.Host), parsed.Value.Port));
                }
                else s.Socket.Bind(new IPEndPoint(IPAddress.Any, (int)Values.ToLong(a[1])));
                s.Bound = true;
                return new LpcInt(EESUCCESS);
            }
            catch { return new LpcInt(EEBIND); }
        });
        t.Add("socket_listen", (i, a) =>
        {
            var s = Get(a[0]);
            if (s == null) return new LpcInt(EEBADF);
            if (!s.Bound) return new LpcInt(EENOADDR);
            try
            {
                s.Socket.Listen(16);
                s.Listening = true;
                s.ListenCb = a.Length > 1 ? Values.ToText(a[1]) : null;
                return new LpcInt(EESUCCESS);
            }
            catch { return new LpcInt(EELISTEN); }
        });
        t.Add("socket_accept", (i, a) =>
        {
            var s = Get(a[0]);
            if (s == null || s.PendingAccept == null) return new LpcInt(EEACCEPT);
            var accepted = s.PendingAccept;
            s.PendingAccept = null;
            accepted.Blocking = false;
            int fd = _nextFd++;
            Socks[fd] = new Sock
            {
                Fd = fd, Mode = s.Mode, Socket = accepted, Owner = i.CurrentObject,
                ReadCb = a.Length > 1 ? Values.ToText(a[1]) : null,
                WriteCb = a.Length > 2 ? Values.ToText(a[2]) : null,
                CloseCb = s.CloseCb,
                Bound = true, Connected = true,
            };
            return new LpcInt(fd);
        });
        t.Add("socket_connect", (i, a) =>
        {
            var s = Get(a[0]);
            if (s == null) return new LpcInt(EEBADF);
            var parsed = ParseAddr(Values.ToText(a[1]));
            if (parsed == null || parsed.Value.Host.Length > 255) return new LpcInt(EEBADADDR);
            if (s.Options.TryGetValue(1, out var verify) && verify.IsTrue &&
                (!s.Options.TryGetValue(2, out var sni) || Values.ToText(sni).Length == 0))
                return new LpcInt(-7);
            try
            {
                s.Socket.Blocking = true;
                s.Socket.Connect(parsed.Value.Host, parsed.Value.Port);
                s.Socket.Blocking = false;
                s.Connected = true;
                if (a.Length > 2) s.ReadCb = Values.ToText(a[2]);
                if (a.Length > 3) s.CloseCb = Values.ToText(a[3]);
                return new LpcInt(EESUCCESS);
            }
            catch (SocketException e)
            {
                return new LpcInt(e.SocketErrorCode == SocketError.ConnectionRefused ? EECONNREFUSED : EECONNECT);
            }
        });
        t.Add("socket_write", (i, a) =>
        {
            var s = Get(a[0]);
            if (s == null) return new LpcInt(EEBADF);
            var bytes = a[1] is LpcBuffer b ? b.Bytes : (a[1] as LpcString)?.Bytes ?? Array.Empty<byte>();
            try
            {
                if (a.Length > 2)
                {
                    var parsed = ParseAddr(Values.ToText(a[2]));
                    if (parsed == null || parsed.Value.Host.Length > 255) return new LpcInt(EEBADADDR);
                    if (!s.Bound && s.Mode is 2 or 4)
                    {
                        s.Socket.Bind(new IPEndPoint(IPAddress.Any, 0));
                        s.Bound = true;
                    }
                    s.Socket.SendTo(bytes, new IPEndPoint(IPAddress.Parse(parsed.Value.Host), parsed.Value.Port));
                }
                else
                {
                    if (!s.Connected) return new LpcInt(EENOTCONN);
                    s.Socket.Send(bytes);
                }
                return new LpcInt(EESUCCESS);
            }
            catch { return new LpcInt(EESEND); }
        });
        t.Add("socket_address", (i, a) =>
        {
            var s = Get(a[0]);
            IPEndPoint ep = null;
            try { ep = s?.Socket?.LocalEndPoint as IPEndPoint; } catch { }
            if (ep == null) return new LpcString("");
            string ip = ep.Address.Equals(IPAddress.Any) ? "127.0.0.1" : ep.Address.ToString();
            return new LpcString(ip + " " + ep.Port);
        });
        t.Add("socket_error", (i, a) =>
        {
            long code = Values.ToLong(a[0]);
            return new LpcString(code switch
            {
                1 => "Success", -5 => "Descriptor out of range", -6 => "Descriptor is invalid",
                -8 => "Socket is already bound", -10 => "Problem with bind", -13 => "Socket not bound",
                -15 => "Problem with listen", -19 => "Problem with accept", -23 => "Connection refused",
                -24 => "Problem with connect", -25 => "Socket not connected", _ => "Socket error " + code,
            });
        });
        t.Add("socket_status", (i, a) =>
        {
            LpcValue Row(Sock s) => new LpcArray(new LpcValue[]
            {
                new LpcInt(s.Fd),
                new LpcString(s.Closed ? "CLOSED" : s.Listening ? "LISTEN" : s.Connected ? "CONNECTED" : "OPEN"),
                new LpcString(EndPointText(s, true)),
                new LpcString(EndPointText(s, false)),
                new LpcInt(s.Mode),
                s.Owner?.Value ?? LpcValue.Zero,
            });
            if (a.Length == 0) return new LpcArray(Socks.Values.Where(x => !x.Closed).Select(Row).ToArray());
            var s = Socks.TryGetValue((int)Values.ToLong(a[0]), out var raw) ? raw : null;
            return s == null ? LpcArray.Empty : Row(s);
        });
        t.Add("socket_set_option", (i, a) =>
        {
            var s = Get(a[0]);
            if (s == null) throw new LpcRuntimeException("socket_set_option: bad descriptor");
            int opt = (int)Values.ToLong(a[1]);
            if (opt < 1 || opt > 4) throw new LpcRuntimeException("socket_set_option: unknown option");
            s.Options[opt] = a[2];
            return new LpcInt(EESUCCESS);
        });
        t.Add("socket_get_option", (i, a) =>
        {
            var s = Get(a[0]);
            if (s == null) throw new LpcRuntimeException("socket_get_option: bad descriptor");
            int opt = (int)Values.ToLong(a[1]);
            if (opt < 1 || opt > 4) throw new LpcRuntimeException("socket_get_option: unknown option");
            return s.Options.TryGetValue(opt, out var v) ? v : LpcValue.Zero;
        });
        t.Add("socket_release", (i, a) =>
        {
            var s = Get(a[0]);
            if (s == null) return new LpcInt(EEBADF);
            var target = i.Objects.ObjectFromValue(a[1]);
            string cb = a.Length > 2 ? Values.ToText(a[2]) : null;
            if (target != null && cb != null)
                i.CallFunctionSafe(target, cb, new LpcInt(s.Fd), s.Owner?.Value ?? LpcValue.Zero);
            if (target != null) s.Owner = target;
            return new LpcInt(EESUCCESS);
        });
        t.Add("socket_acquire", (i, a) =>
        {
            var s = Get(a[0]);
            if (s == null) return new LpcInt(EEBADF);
            s.Owner = i.CurrentObject;
            if (a.Length > 1) s.ReadCb = Values.ToText(a[1]);
            if (a.Length > 2) s.CloseCb = Values.ToText(a[2]);
            return new LpcInt(EESUCCESS);
        });
    }
}
