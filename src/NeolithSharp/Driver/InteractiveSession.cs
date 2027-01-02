using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Security.Cryptography;
using NeolithSharp.Lpc;
using NeolithSharp.Core;

namespace NeolithSharp.Driver;

/// <summary>
/// 一個已連線的互動使用者：socket、輸入緩衝與指令分發。
/// telnet 連線走 IAC 協商狀態機（ECHO/SGA/TTYPE/NAWS），
/// input_to 的 no-echo flag 以 WILL ECHO 關閉客戶端本地回顯。
/// </summary>
public sealed class InteractiveSession
{
    public readonly Socket Socket;
    public readonly EventLoop Loop;
    public readonly ObjectManager Objects;
    public Interpreter Interp;
    public LpcObjectInstance UserObject;
    public readonly StringBuilder InputBuffer = new();
    public readonly Queue<string> CommandQueue = new();
    public bool Closed;
    public string Prompt = "";
    public LpcValue InputToFunction;
    public LpcObjectInstance InputOwner;
    public LpcValue[] InputToArgs;
    public bool InInput;
    public string Address;
    public int Port;        // 遠端（client）port
    public int LocalPort;   // 本地 external port（連入的監聽 port，master connect(port) 用）
    public string Kind = ""; // external port 類型：telnet / websocket / binary 等（config 約定）
    public long ConnectMillis = Environment.TickCount64;
    public long LastActivity = Environment.TickCount64;
    public bool CharMode;
    public readonly List<byte> PendingBytes = new();
    // ---- telnet IAC 協商狀態 ----
    public bool Telnet;               // DriverMain 對 telnet kind 連線開啟
    public bool NoEcho;               // 目前 input_to 是否關回顯（密碼輸入）
    public string TerminalType = "";  // 客戶端回報的 TERMINAL-TYPE
    public int WindowWidth;           // NAWS 視窗寬（欄）
    public int WindowHeight;          // NAWS 視窗高（列）
    enum TelnetState { Data, Iac, Will, Wont, Do, Dont, Sb, SbIac }
    TelnetState _telnetState = TelnetState.Data;
    int _sbOption = -1;
    readonly List<byte> _sbData = new();
    readonly HashSet<int> _announcedWill = new(); // 已送 WILL 的選項（防協商迴圈）
    readonly HashSet<int> _announcedDo = new();   // 已送 DO 的選項
    readonly HashSet<int> _refusedWill = new();   // 已回 WONT 的選項
    readonly HashSet<int> _refusedDo = new();     // 已回 DONT 的選項
    bool _ttypeRequested;
    readonly List<byte> _lineBytes = new();       // 行輸入的原始 byte（UTF-8 組裝）
    readonly List<byte> _charBytes = new();       // get_char 的 UTF-8 組裝緩衝
    const byte IAC = 255, DONT = 254, DO = 253, WONT = 252, WILL = 251,
               SB = 250, SE = 240, EC = 247, EL = 248;
    const int OPT_ECHO = 1, OPT_SGA = 3, OPT_TTYPE = 24, OPT_NAWS = 31;
    public Action<byte[]> RawHandler;
    readonly object _writeLock = new();
    public Action<string> ConsoleOutput;
    // FluffOS external_port websocket: plain HTTP GETs serve static files
    // from HttpRoot (config "websocket http dir"); upgraded connections
    // speak RFC6455 text frames carrying the same line protocol as telnet.
    public bool Websocket;
    public bool WsReady;
    public string HttpRoot;
    public Action<InteractiveSession> OnWsReady;
    readonly List<byte> _wsBuffer = new();
    readonly List<byte> _wsFragment = new();

    public void EnqueueLine(string line)
    {
        if (InInput) { InputBuffer.Clear(); InputBuffer.Append(line); }
        else CommandQueue.Enqueue(line);
    }

    public void DeliverInputNow(string line) => DeliverInput(line);

    public InteractiveSession(Socket socket, EventLoop loop, ObjectManager objects)
    {
        Socket = socket;
        Loop = loop;
        Objects = objects;
        Address = (socket?.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "local";
        Port = (socket?.RemoteEndPoint as IPEndPoint)?.Port ?? 0;
        // 連入的本地 port 即 config external_port；DriverMain 會再以
        // config 值覆寫確認（兩者應一致），console 模式為 0。
        LocalPort = (socket?.LocalEndPoint as IPEndPoint)?.Port ?? 0;
    }

    public void Send(string text) => SendBytes(Encoding.UTF8.GetBytes(text ?? ""));
    public void SendFormatted(string text) => Send(text);
    public void SendLine(string text) => Send((text ?? "") + "\n");

    public void SendBytes(byte[] bytes)
    {
        if (ConsoleOutput != null) { ConsoleOutput(System.Text.Encoding.UTF8.GetString(bytes)); return; }
        if (Closed || Socket == null) return;
        if (Websocket)
        {
            if (!WsReady) return;
            bytes = WsFrame(0x1, bytes);
        }
        else if (Telnet && Array.IndexOf(bytes, IAC) >= 0)
        {
            // telnet 資料中的 0xFF 必須雙寫跳脫，否則客戶端當 IAC 命令吃掉
            var escaped = new List<byte>(bytes.Length + 8);
            foreach (byte b in bytes) { escaped.Add(b); if (b == IAC) escaped.Add(IAC); }
            bytes = escaped.ToArray();
        }
        lock (_writeLock)
        {
            try
            {
                int sent = 0;
                while (sent < bytes.Length)
                    sent += Socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None);
            }
            catch (Exception) { Closed = true; }
        }
    }

    /// <summary>Read available bytes into the buffer; split complete lines into commands.</summary>
    public void PollRead()
    {
        if (Closed || Socket == null) return;
        try
        {
            if (!Socket.Connected) { Closed = true; return; }
            if (!Socket.Poll(0, SelectMode.SelectRead)) return;
            var buf = new byte[4096];
            int n = Socket.Receive(buf);
            if (n <= 0) { Closed = true; return; }
            LastActivity = Environment.TickCount64;
            if (Websocket) { ProcessWsBytes(buf.AsSpan(0, n).ToArray()); return; }
            if (RawHandler != null) { RawHandler(buf.AsSpan(0, n).ToArray()); return; }
            for (int i = 0; i < n; i++)
                ProcessInputByte(buf[i]);
        }
        catch (SocketException) { Closed = true; }
        catch (ObjectDisposedException) { Closed = true; }
    }

    void DeliverInput(string line)
    {
        var fn = InputToFunction;
        var owner = InputOwner ?? UserObject;
        var extra = InputToArgs ?? Array.Empty<LpcValue>();
        InInput = false;
        CharMode = false;
        SetNoEcho(false); // 先恢復回顯，回呼可再設下一個 no-echo input_to
        InputToFunction = null;
        InputOwner = null;
        InputToArgs = null;
        if (fn == null || owner == null) return;
        var args = new LpcValue[extra.Length + 1];
        args[0] = new Core.LpcString(line);
        Array.Copy(extra, 0, args, 1, extra.Length);
        var prevPlayer = Loop.Interp.ThisPlayer;
        Loop.Interp.ThisPlayer = UserObject;
        try
        {
            if (fn is LpcFunction lf) Loop.Interp.CallFunctionValue(lf, args);
            else Loop.Interp.CallFunctionSafe(owner, Values.ToText(fn), args);
        }
        catch (LpcRuntimeException e) { Objects.ReportRuntimeError(e.Message, owner, Values.ToText(fn)); }
        finally { Loop.Interp.ThisPlayer = prevPlayer; }
    }

    /// <summary>input_to(): 下一行（或 get_char 的下一個字元）改送函式，不經指令解析。
    /// noEcho 對齊 FluffOS input_to flag 非零語意：該行不回顯（密碼輸入）。</summary>
    public void InputTo(LpcValue fn, LpcValue[] args, bool charMode = false,
                        LpcObjectInstance owner = null, bool noEcho = false)
    {
        InputOwner = owner;
        InputToFunction = fn;
        InputToArgs = args;
        InInput = true;
        CharMode = charMode;
        _charBytes.Clear();
        SetNoEcho(noEcho);
    }

    /// <summary>remove_get_char(): 取消進行中的 input_to/get_char 並恢復回顯。</summary>
    public bool CancelInput()
    {
        if (!InInput) return false;
        InInput = false;
        CharMode = false;
        InputToFunction = null;
        InputOwner = null;
        InputToArgs = null;
        _charBytes.Clear();
        SetNoEcho(false);
        return true;
    }

    // ---- telnet IAC 協商 ----
    // 開場協商：請客戶端回報終端機類型與視窗大小，並宣告抑制 Go-Ahead。
    // ECHO 不在開場宣告 WILL（那會關掉客戶端本地回顯、改由 server 回顯）；
    // 只有密碼輸入期間才 WILL ECHO 佔住回顯且不實際回顯，結束 WONT 恢復。
    public void StartTelnet()
    {
        if (!Telnet || Socket == null || ConsoleOutput != null) return;
        SendNegotiation(WILL, OPT_SGA);
        SendNegotiation(DO, OPT_TTYPE);
        SendNegotiation(DO, OPT_NAWS);
    }

    void SetNoEcho(bool on)
    {
        if (NoEcho == on) return;
        NoEcho = on;
        if (!Telnet || Socket == null || ConsoleOutput != null) return;
        if (on) SendNegotiation(WILL, OPT_ECHO);
        else SendNegotiation(WONT, OPT_ECHO);
    }

    void SendNegotiation(byte cmd, int opt)
    {
        if (cmd == WILL) { _announcedWill.Add(opt); _refusedWill.Remove(opt); }
        if (cmd == WONT) { _announcedWill.Remove(opt); _refusedWill.Add(opt); }
        if (cmd == DO) { _announcedDo.Add(opt); _refusedDo.Remove(opt); }
        if (cmd == DONT) { _announcedDo.Remove(opt); _refusedDo.Add(opt); }
        RawSocketSend(new[] { IAC, cmd, (byte)opt });
    }

    // 輸入 byte 總入口：telnet 先過 IAC 狀態機，資料 byte 再組行/字元。
    // 行以原始 byte 累積、整行 UTF-8 解碼，中文多 byte 不會被逐 byte 拆壞。
    void ProcessInputByte(byte b)
    {
        if (Telnet)
        {
            switch (_telnetState)
            {
                case TelnetState.Iac:
                    _telnetState = TelnetState.Data;
                    switch (b)
                    {
                        case IAC: break; // IAC IAC：跳脫的資料 byte 0xFF，落到下方資料處理
                        case WILL: _telnetState = TelnetState.Will; return;
                        case WONT: _telnetState = TelnetState.Wont; return;
                        case DO: _telnetState = TelnetState.Do; return;
                        case DONT: _telnetState = TelnetState.Dont; return;
                        case SB: _telnetState = TelnetState.Sb; _sbOption = -1; _sbData.Clear(); return;
                        case EC: EraseLastChar(); return;   // Erase Character
                        case EL: _lineBytes.Clear(); InputBuffer.Clear(); return; // Erase Line
                        default: return; // NOP/GA/AYT/BRK 等單 byte 命令：忽略不崩
                    }
                    break;
                case TelnetState.Will:
                    _telnetState = TelnetState.Data;
                    if (b == OPT_TTYPE || b == OPT_NAWS)
                    {
                        if (!_announcedDo.Contains(b)) SendNegotiation(DO, b);
                        if (b == OPT_TTYPE && !_ttypeRequested)
                        {
                            _ttypeRequested = true;
                            RawSocketSend(new[] { IAC, SB, (byte)OPT_TTYPE, (byte)1, IAC, SE }); // SEND
                        }
                    }
                    else if (!_refusedDo.Contains(b)) SendNegotiation(DONT, b);
                    return;
                case TelnetState.Wont:
                    _telnetState = TelnetState.Data;
                    _announcedDo.Remove(b);
                    return;
                case TelnetState.Do:
                    _telnetState = TelnetState.Data;
                    if (b == OPT_ECHO || b == OPT_SGA)
                    {
                        // ECHO 只在 no-echo 期間真的 WILL；平時回 WONT 讓客戶端本地回顯
                        if (b == OPT_ECHO && !NoEcho)
                        { if (!_refusedWill.Contains(b)) SendNegotiation(WONT, b); }
                        else if (!_announcedWill.Contains(b)) SendNegotiation(WILL, b);
                    }
                    else if (!_refusedWill.Contains(b)) SendNegotiation(WONT, b);
                    return;
                case TelnetState.Dont:
                    _telnetState = TelnetState.Data;
                    _announcedWill.Remove(b);
                    return;
                case TelnetState.Sb:
                    if (b == IAC) { _telnetState = TelnetState.SbIac; return; }
                    if (_sbOption < 0) _sbOption = b; else _sbData.Add(b);
                    return;
                case TelnetState.SbIac:
                    if (b == SE) { _telnetState = TelnetState.Data; HandleSubnegotiation(); }
                    else if (b == IAC) { _telnetState = TelnetState.Sb; _sbData.Add(IAC); } // SB 內跳脫
                    else { _telnetState = TelnetState.Data; } // 異常結尾：丟棄子協商不崩
                    return;
                case TelnetState.Data:
                    if (b == IAC) { _telnetState = TelnetState.Iac; return; }
                    break;
            }
        }
        ProcessDataByte(b);
    }

    void HandleSubnegotiation()
    {
        if (_sbOption == OPT_TTYPE && _sbData.Count > 1 && _sbData[0] == 0) // IS
            TerminalType = Encoding.ASCII.GetString(_sbData.Skip(1).ToArray());
        else if (_sbOption == OPT_NAWS && _sbData.Count >= 4)
        {
            WindowWidth = (_sbData[0] << 8) | _sbData[1];
            WindowHeight = (_sbData[2] << 8) | _sbData[3];
        }
        // 其他子協商（GMCP/MSDP 等）解析跳過，不崩、不回應
        _sbOption = -1;
        _sbData.Clear();
    }

    void EraseLastChar()
    {
        // 退格刪一個完整 UTF-8 字元（往回跳過 continuation bytes）
        if (_lineBytes.Count == 0) return;
        int i = _lineBytes.Count - 1;
        while (i > 0 && (_lineBytes[i] & 0xC0) == 0x80) i--;
        _lineBytes.RemoveRange(i, _lineBytes.Count - i);
        InputBuffer.Clear();
        InputBuffer.Append(Encoding.UTF8.GetString(_lineBytes.ToArray()));
    }

    void ProcessDataByte(byte b)
    {
        if (CharMode && InputToFunction != null)
        {
            // get_char：組滿一個 UTF-8 字元才交付（ASCII 立即交付）
            _charBytes.Add(b);
            int need = _charBytes[0] < 0x80 ? 1
                : (_charBytes[0] & 0xE0) == 0xC0 ? 2
                : (_charBytes[0] & 0xF0) == 0xE0 ? 3
                : (_charBytes[0] & 0xF8) == 0xF0 ? 4 : 1;
            if (_charBytes.Count < need) return;
            string ch = Encoding.UTF8.GetString(_charBytes.ToArray());
            _charBytes.Clear();
            DeliverInput(ch);
            return;
        }
        if (b == '\r') return;
        if (b == '\n')
        {
            string line = Encoding.UTF8.GetString(_lineBytes.ToArray());
            _lineBytes.Clear();
            InputBuffer.Clear();
            if (InInput) DeliverInput(line);
            else CommandQueue.Enqueue(line);
        }
        else if (b == 0x7F || b == 0x08) EraseLastChar(); // DEL/BS 退格
        else
        {
            _lineBytes.Add(b);
            InputBuffer.Append((char)b); // 相容舊欄位（EnqueueLine 路徑仍用）
        }
    }


    static byte[] WsFrame(int opcode, byte[] payload)
    {
        using var ms = new System.IO.MemoryStream();
        ms.WriteByte((byte)(0x80 | opcode));
        if (payload.Length < 126) ms.WriteByte((byte)payload.Length);
        else if (payload.Length <= 65535)
        { ms.WriteByte(126); ms.WriteByte((byte)(payload.Length >> 8)); ms.WriteByte((byte)payload.Length); }
        else
        {
            ms.WriteByte(127);
            for (int k = 7; k >= 0; k--) ms.WriteByte((byte)((long)payload.Length >> (8 * k)));
        }
        ms.Write(payload, 0, payload.Length);
        return ms.ToArray();
    }

    void RawSocketSend(byte[] bytes) => RawSocketSend(bytes, bytes.Length);

    void RawSocketSend(byte[] bytes, int count)
    {
        lock (_writeLock)
        {
            try
            {
                int sent = 0;
                while (sent < count)
                {
                    try { sent += Socket.Send(bytes, sent, count - sent, SocketFlags.None); }
                    catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock)
                    {
                        if (!Socket.Poll(30_000_000, SelectMode.SelectWrite))
                            throw new TimeoutException("http send timeout");
                    }
                }
            }
            catch (Exception) { Closed = true; }
        }
    }

    void ProcessWsBytes(byte[] data)
    {
        _wsBuffer.AddRange(data);
        if (!WsReady)
        {
            int end = -1;
            for (int k = 0; k + 3 < _wsBuffer.Count; k++)
                if (_wsBuffer[k] == '\r' && _wsBuffer[k+1] == '\n' && _wsBuffer[k+2] == '\r' && _wsBuffer[k+3] == '\n')
                { end = k + 4; break; }
            if (end < 0)
            {
                if (_wsBuffer.Count > 65536) Closed = true;
                return;
            }
            string head = Encoding.ASCII.GetString(_wsBuffer.Take(end).ToArray());
            _wsBuffer.RemoveRange(0, end);
            var lines = head.Split("\r\n");
            var parts = lines[0].Split(' ');
            string method = parts.Length > 0 ? parts[0] : "";
            string path = parts.Length > 1 ? parts[1] : "/";
            string key = null;
            string protocol = null;
            string rangeHeader = null;
            foreach (var line in lines.Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string name = line[..colon].Trim();
                if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                    key = line[(colon + 1)..].Trim();
                else if (name.Equals("Range", StringComparison.OrdinalIgnoreCase))
                    rangeHeader = line[(colon + 1)..].Trim();
                else if (name.Equals("Sec-WebSocket-Protocol", StringComparison.OrdinalIgnoreCase))
                {
                    // 客戶端有要求子協定（如 FluffOS 慣例的 binary）時，
                    // 101 必須回選一個，否則瀏覽器依 RFC 6455 直接斷握手。
                    string first = line[(colon + 1)..].Split(',')[0].Trim();
                    if (first.Length > 0 && first.All(ch =>
                            char.IsLetterOrDigit(ch) || "!#$%&'*+-.^_`|~".Contains(ch)))
                        protocol = first;
                }
            }
            if (key == null)
            {
                ServeHttp(method, path, rangeHeader);
                Closed = true;
                try { Socket?.Close(); } catch { }
                return;
            }
            string accept = Convert.ToBase64String(SHA1.HashData(
                Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            RawSocketSend(Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
                "Connection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n" +
                (protocol != null ? "Sec-WebSocket-Protocol: " + protocol + "\r\n" : "") +
                "\r\n"));
            WsReady = true;
            OnWsReady?.Invoke(this);
            if (_wsBuffer.Count == 0) return;
        }
        // RFC6455 frames
        while (!Closed)
        {
            if (_wsBuffer.Count < 2) return;
            int b0 = _wsBuffer[0], b1 = _wsBuffer[1];
            bool fin = (b0 & 0x80) != 0;
            int opcode = b0 & 0x0F;
            bool masked = (b1 & 0x80) != 0;
            long len = b1 & 0x7F;
            int off = 2;
            if (len == 126)
            {
                if (_wsBuffer.Count < off + 2) return;
                len = (_wsBuffer[off] << 8) | _wsBuffer[off + 1]; off += 2;
            }
            else if (len == 127)
            {
                if (_wsBuffer.Count < off + 8) return;
                len = 0;
                for (int k = 0; k < 8; k++) len = (len << 8) | _wsBuffer[off + k];
                off += 8;
            }
            if (len > 16 * 1024 * 1024) { Closed = true; return; }
            byte[] mask = null;
            if (masked)
            {
                if (_wsBuffer.Count < off + 4) return;
                mask = _wsBuffer.Skip(off).Take(4).ToArray(); off += 4;
            }
            if (_wsBuffer.Count < off + len) return;
            byte[] payload = _wsBuffer.Skip(off).Take((int)len).ToArray();
            _wsBuffer.RemoveRange(0, off + (int)len);
            if (mask != null)
                for (int k = 0; k < payload.Length; k++) payload[k] ^= mask[k & 3];
            switch (opcode)
            {
                case 0x8:
                    RawSocketSend(WsFrame(0x8, payload.Take(2).ToArray()));
                    Closed = true; return;
                case 0x9:
                    RawSocketSend(WsFrame(0xA, payload)); break;
                case 0xA: break;
                case 0x1: case 0x2: case 0x0:
                    _wsFragment.AddRange(payload);
                    if (fin)
                    {
                        string text = Encoding.UTF8.GetString(_wsFragment.ToArray());
                        _wsFragment.Clear();
                        var splitLines = text.Split('\n');
                        int lineCount = text.EndsWith("\n") ? splitLines.Length - 1 : splitLines.Length;
                        for (int li = 0; li < lineCount; li++)
                        {
                            var rawLine = splitLines[li];
                            string line = rawLine.TrimEnd('\r');
                            if (InInput) DeliverInput(line);
                            else CommandQueue.Enqueue(line);
                        }
                    }
                    break;
                default: Closed = true; return;
            }
        }
    }

    void ServeHttp(string method, string rawPath, string rangeHeader = null)
    {
        if ((method != "GET" && method != "HEAD") || string.IsNullOrEmpty(HttpRoot))
        {
            RawSocketSend(Encoding.ASCII.GetBytes(
                "HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            return;
        }
        string query = "";
        int q = rawPath.IndexOf('?');
        if (q >= 0) { query = rawPath[q..]; rawPath = rawPath[..q]; }
        string rel = Uri.UnescapeDataString(rawPath).TrimStart('/');
        string root = System.IO.Path.GetFullPath(HttpRoot);
        string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, rel));
        // Directory without trailing slash -> 301 (relative URLs in the
        // page would otherwise resolve against the parent directory).
        if (rel.Length > 0 && !rel.EndsWith("/") &&
            System.IO.Directory.Exists(full) &&
            full.StartsWith(root + System.IO.Path.DirectorySeparatorChar))
        {
            RawSocketSend(Encoding.ASCII.GetBytes(
                "HTTP/1.1 301 Moved Permanently\r\nLocation: " + rawPath + "/" + query +
                "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            return;
        }
        if (rel.Length == 0 || rel.EndsWith("/")) rel += "index.html";
        full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, rel));
        if (!full.StartsWith(root + System.IO.Path.DirectorySeparatorChar) ||
            !System.IO.File.Exists(full))
        {
            byte[] body = Encoding.UTF8.GetBytes("404 \u4e0d\u5b58\u5728\n");
            RawSocketSend(Encoding.ASCII.GetBytes(
                "HTTP/1.1 404 Not Found\r\nContent-Type: text/plain; charset=utf-8\r\n" +
                "Content-Length: " + body.Length + "\r\nConnection: close\r\n\r\n"));
            if (method == "GET") RawSocketSend(body);
            return;
        }
        long fileLength;
        try { fileLength = new System.IO.FileInfo(full).Length; }
        catch (Exception) { Closed = true; return; }
        string mime = System.IO.Path.GetExtension(full).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" or ".mjs" => "text/javascript; charset=utf-8",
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
        long rangeStart = 0, rangeEnd = fileLength - 1;
        bool hasRange = false;
        if (!string.IsNullOrWhiteSpace(rangeHeader) &&
            rangeHeader.Trim().StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            hasRange = true;
            string spec = rangeHeader.Trim()[6..].Split(',')[0].Trim();
            int dash = spec.IndexOf('-');
            if (dash < 0) rangeStart = fileLength;
            else
            {
                string a = spec[..dash].Trim(), b = spec[(dash + 1)..].Trim();
                if (a.Length == 0)
                {
                    if (!long.TryParse(b, out long suffix) || suffix <= 0) rangeStart = fileLength;
                    else rangeStart = Math.Max(0, fileLength - suffix);
                }
                else if (!long.TryParse(a, out rangeStart) || rangeStart < 0) rangeStart = fileLength;
                else if (b.Length > 0 && (!long.TryParse(b, out rangeEnd) || rangeEnd < rangeStart)) rangeStart = fileLength;
            }
            if (rangeEnd >= fileLength) rangeEnd = fileLength - 1;
        }
        if (hasRange && (fileLength == 0 || rangeStart >= fileLength))
        {
            RawSocketSend(Encoding.ASCII.GetBytes(
                "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */" + fileLength +
                "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            return;
        }
        long sendLength = hasRange ? rangeEnd - rangeStart + 1 : fileLength;
        try
        {
            RawSocketSend(Encoding.ASCII.GetBytes(
                (hasRange ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n") +
                "Content-Type: " + mime +
                "\r\nContent-Length: " + sendLength +
                "\r\nAccept-Ranges: bytes" +
                (hasRange ? "\r\nContent-Range: bytes " + rangeStart + "-" + rangeEnd + "/" + fileLength : "") +
                "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n"));
            if (method == "GET" && sendLength > 0)
            {
                // 串流分塊：GRF 可超過 2GB，不整檔進記憶體，例外只斷連線
                using var fs = new System.IO.FileStream(full, System.IO.FileMode.Open,
                    System.IO.FileAccess.Read, System.IO.FileShare.Read, 65536,
                    System.IO.FileOptions.SequentialScan);
                if (rangeStart > 0) fs.Seek(rangeStart, System.IO.SeekOrigin.Begin);
                var buf = new byte[65536];
                long remaining = sendLength;
                while (remaining > 0 && !Closed)
                {
                    int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, remaining));
                    if (n <= 0) break;
                    RawSocketSend(buf, n);
                    remaining -= n;
                }
            }
        }
        catch (Exception) { Closed = true; }
    }

    public void Close()
    {
        Closed = true;
        try { Socket?.Shutdown(SocketShutdown.Both); } catch { }
        try { Socket?.Close(); } catch { }
    }
}
