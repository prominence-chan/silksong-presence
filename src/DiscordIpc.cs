using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Mono.Unix;

namespace SilksongPresence
{
    /// <summary>
    /// Minimal Discord RPC client over the local unix socket ($TMPDIR/discord-ipc-N).
    /// Runs on its own thread; the game only hands it the latest activity JSON.
    /// Frames are: int32 LE opcode, int32 LE length, UTF-8 JSON.
    /// </summary>
    internal sealed class DiscordIpc : IDisposable
    {
        private const int OpHandshake = 0, OpFrame = 1, OpClose = 2, OpPing = 3, OpPong = 4;
        private static readonly TimeSpan MinGap = TimeSpan.FromSeconds(5); // Discord allows 5 updates / 20s

        private readonly string _clientId;
        private readonly Action<string> _info;
        private readonly Action<string> _debug;
        private readonly int _pid = System.Diagnostics.Process.GetCurrentProcess().Id;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly object _gate = new object();
        private readonly Thread _thread;
        private volatile bool _running = true;
        private string _pending;   // activity JSON (or "null" to clear) wanted by the game
        private Socket _sock;
        private int _nonce;

        public DiscordIpc(string clientId, Action<string> info, Action<string> debug)
        {
            _clientId = clientId;
            _info = info;
            _debug = debug;
            _thread = new Thread(Run) { IsBackground = true, Name = "SilksongPresence.DiscordIpc" };
            _thread.Start();
        }

        public void SetActivity(string activityJson)
        {
            lock (_gate) _pending = activityJson;
            _wake.Set();
        }

        public void Dispose()
        {
            _running = false;
            _wake.Set();
            _thread.Join(1000);
            Close();
        }

        private void Run()
        {
            string lastSent = null;
            DateTime lastSend = DateTime.MinValue, nextConnect = DateTime.MinValue;
            bool announcedMissing = false;

            while (_running)
            {
                _wake.WaitOne(1000);
                if (!_running) break;
                try
                {
                    if (_sock == null)
                    {
                        if (DateTime.UtcNow < nextConnect) continue;
                        if (!Connect())
                        {
                            nextConnect = DateTime.UtcNow.AddSeconds(15);
                            if (!announcedMissing) _info("Discord not running (no discord-ipc socket), retrying every 15s");
                            announcedMissing = true;
                            continue;
                        }
                        announcedMissing = false;
                        lastSent = null;
                    }

                    Drain();

                    string want;
                    lock (_gate) want = _pending;
                    if (want != null && want != lastSent && DateTime.UtcNow - lastSend >= MinGap)
                    {
                        string nonce = (++_nonce).ToString();
                        Write(OpFrame, "{\"cmd\":\"SET_ACTIVITY\",\"args\":{\"pid\":" + _pid + ",\"activity\":" + want + "},\"nonce\":\"" + nonce + "\"}");
                        lastSent = want;
                        lastSend = DateTime.UtcNow;
                        _debug("SET_ACTIVITY " + want);
                    }
                }
                catch (Exception e)
                {
                    _info("Discord IPC dropped (" + e.GetType().Name + ": " + e.Message + "), reconnecting");
                    Close();
                    nextConnect = DateTime.UtcNow.AddSeconds(e is DiscordClosedException ? 60 : 5);
                }
            }
            Close();
        }

        private bool Connect()
        {
            foreach (string dir in new[] { Environment.GetEnvironmentVariable("TMPDIR"), Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), "/tmp" })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                for (int i = 0; i < 10; i++)
                {
                    string path = Path.Combine(dir, "discord-ipc-" + i);
                    if (!File.Exists(path)) continue;
                    var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        s.ReceiveTimeout = 5000;
                        s.SendTimeout = 5000;
                        s.Connect(new UnixEndPoint(path));
                        _sock = s;
                        Write(OpHandshake, "{\"v\":1,\"client_id\":\"" + Json.Escape(_clientId) + "\"}");
                        var (op, body) = Read();
                        if (op == OpClose) throw new DiscordClosedException(body);
                        if (op != OpFrame || !body.Contains("\"READY\"")) throw new IOException("unexpected handshake reply: " + body);
                        _info("Connected to Discord via " + path);
                        _debug("READY " + body);
                        return true;
                    }
                    catch (DiscordClosedException) { throw; }
                    catch (Exception e)
                    {
                        _debug("connect " + path + " failed: " + e.Message);
                        _sock = null;
                        s.Close();
                    }
                }
            }
            return false;
        }

        /// <summary>Handle whatever Discord sent us (acks, errors, pings) without blocking.</summary>
        private void Drain()
        {
            while (_sock != null && _sock.Available >= 8)
            {
                var (op, body) = Read();
                switch (op)
                {
                    case OpPing: Write(OpPong, body); break;
                    case OpClose: throw new DiscordClosedException(body);
                    case OpFrame:
                        if (body.Contains("\"evt\":\"ERROR\"")) _info("Discord rejected activity: " + body);
                        break;
                }
            }
        }

        private void Write(int op, string json)
        {
            byte[] payload = Encoding.UTF8.GetBytes(json);
            byte[] frame = new byte[8 + payload.Length];
            BitConverter.GetBytes(op).CopyTo(frame, 0);       // little-endian on x86/arm
            BitConverter.GetBytes(payload.Length).CopyTo(frame, 4);
            payload.CopyTo(frame, 8);
            int sent = 0;
            while (sent < frame.Length) sent += _sock.Send(frame, sent, frame.Length - sent, SocketFlags.None);
        }

        private (int op, string body) Read()
        {
            byte[] header = ReadExact(8);
            int op = BitConverter.ToInt32(header, 0);
            int len = BitConverter.ToInt32(header, 4);
            if (len < 0 || len > 1 << 20) throw new IOException("bad frame length " + len);
            return (op, Encoding.UTF8.GetString(ReadExact(len)));
        }

        private byte[] ReadExact(int n)
        {
            byte[] buf = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = _sock.Receive(buf, got, n - got, SocketFlags.None);
                if (r <= 0) throw new IOException("socket closed");
                got += r;
            }
            return buf;
        }

        private void Close()
        {
            try { _sock?.Close(); } catch { /* ignore */ }
            _sock = null;
        }

        private sealed class DiscordClosedException : Exception
        {
            public DiscordClosedException(string body) : base("Discord closed the connection: " + body) { }
        }
    }

    internal static class Json
    {
        public static string Escape(string s)
        {
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': break;
                    case '\t': sb.Append(' '); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        public static string Str(string s) => s == null ? "null" : "\"" + Escape(s) + "\"";
    }
}
