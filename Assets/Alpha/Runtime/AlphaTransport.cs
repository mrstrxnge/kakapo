using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Security.Cryptography;
using Alpha.Contract;

namespace Alpha.Runtime
{
    /// <summary>
    /// Line-delimited loopback TCP transport to the local life service (docs/TRANSPORT.md).
    /// Bounded framing: frames are UTF-8 JSON lines up to MaxFrameBytes; an oversize or malformed
    /// inbound frame is dropped and counted (never executed, never journaled). A background reader
    /// thread only splits the socket stream into lines; all protocol logic runs on the main thread.
    /// </summary>
    public sealed class LoopbackChannel : IDisposable
    {
        public const int WireVersion = 1; // independent of durable WorldMessage schema
        public const int MaxFrameBytes = 65536;
        public const int MaxQueuedFrames = 128;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private volatile bool _connected;
        public bool Connected { get => _connected; private set => _connected = value; }
        public string LastError { get; private set; }
        public int DroppedInboundFrames { get; private set; }
        public int OversizeInboundFrames { get; private set; }
        public long BytesSent { get; private set; }
        public long BytesReceived { get; private set; }

        private TcpClient _client;
        private NetworkStream _stream;
        private Thread _reader;
        private sealed class Inbound
        {
            public readonly ConcurrentQueue<string> Queue = new ConcurrentQueue<string>();
            public int Count;
        }
        private Inbound _inbound = new Inbound();
        private readonly object _writeLock = new object();
        private int _connectionEpoch;


        public bool Connect(string host, int port, int timeoutMs)
        {
            Disconnect();
            LastError = null;
            try
            {
                var client = new TcpClient();
                IAsyncResult ar = client.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                {
                    client.Close();
                    LastError = "connect timeout";
                    return false;
                }
                client.EndConnect(ar);
                client.NoDelay = true;
                _client = client;
                _stream = client.GetStream();
                _stream.WriteTimeout = Math.Max(1, timeoutMs);
                int epoch = Interlocked.Increment(ref _connectionEpoch);
                NetworkStream stream = _stream;
                Connected = true;
                var inbound = new Inbound();
                _inbound = inbound;
                _reader = new Thread(() => ReadLoop(stream, epoch, inbound)) { IsBackground = true, Name = "KakapoLoopbackReader" };
                _reader.Start();
                return true;
            }
            catch (Exception ex)
            {
                LastError = "connect failed: " + ex.Message;
                Disconnect();
                return false;
            }
        }

        private void ReadLoop(NetworkStream stream, int epoch, Inbound inbound)
        {
            var buf = new byte[4096];
            using (var line = new MemoryStream())
            try
            {
                while (epoch == Volatile.Read(ref _connectionEpoch))
                {
                    int n = stream.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    BytesReceived += n;
                    for (int i = 0; i < n; i++)
                    {
                        if (epoch != Volatile.Read(ref _connectionEpoch)) return;
                        byte b = buf[i];
                        if (b == (byte)'\n')
                        {
                            if (line.Length > 0)
                            {
                                string decoded = StrictUtf8.GetString(line.ToArray());
                                if (Interlocked.Increment(ref inbound.Count) > MaxQueuedFrames)
                                {
                                    Interlocked.Decrement(ref inbound.Count);
                                    DroppedInboundFrames++;
                                    throw new IOException("inbound frame backlog exceeded");
                                }
                                inbound.Queue.Enqueue(decoded);
                            }
                            line.SetLength(0);
                            continue;
                        }
                        line.WriteByte(b);
                        if (line.Length >= MaxFrameBytes)
                        {
                            OversizeInboundFrames++;
                            DroppedInboundFrames++;
                            throw new IOException("inbound frame too large");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (epoch == Volatile.Read(ref _connectionEpoch))
                    LastError = "read failed: " + ex.Message;
            }
            finally
            {
                if (epoch == Volatile.Read(ref _connectionEpoch))
                {
                    LastError = LastError ?? "connection closed by peer";
                    Connected = false;
                    try { stream.Dispose(); } catch (Exception) { }
                }
            }
        }

        public bool TryDequeue(out string line)
        {
            var inbound = _inbound;
            if (!inbound.Queue.TryDequeue(out line)) return false;
            Interlocked.Decrement(ref inbound.Count);
            return true;
        }

        public bool Send(string line)
        {
            if (!Connected || _stream == null) return false;
            try
            {
                byte[] bytes = StrictUtf8.GetBytes(line + "\n");
                if (bytes.Length > MaxFrameBytes)
                {
                    LastError = "outgoing frame too large";
                    return false;
                }
                lock (_writeLock)
                {
                    _stream.Write(bytes, 0, bytes.Length);
                    _stream.Flush();
                }
                BytesSent += bytes.Length;
                return true;
            }
            catch (Exception ex)
            {
                LastError = "send failed: " + ex.Message;
                Connected = false;
                return false;
            }
        }

        public const int MaxImageBytes = 2 * 1024 * 1024;
        public const int ImageChunkBytes = 3072; // base64 <= strict JSON's 4096-char limit
#if KAKAPO_AUDIT_PROBE
        internal Action AuditAfterFirstImageChunk;
#endif

        private bool ObservationDeadlineExceeded()
        {
            // A partial observation is scoped to the current connection. It
            // cannot be retried on that connection or relabelled; break the
            // session so the gate performs ordinary link-loss reconciliation.
            LastError = "image transfer deadline";
            Disconnect();
            return false;
        }

        /// <summary>Send one complete image bound to its observation, then the observation itself.
        /// The receiving service must not propose until all bytes and their SHA256 match.</summary>
        public bool SendObservation(WorldMessage observe, byte[] png)
        {
            if (observe == null || observe.Kind != MessageKind.Observe || observe.Image == null ||
                png == null || png.Length < 33 || png.Length > MaxImageBytes)
            { LastError = "invalid observation image size"; return false; }
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(png)).Replace("-", "").ToLowerInvariant();
            string binding = "\"session\":" + JsonOut.Str(observe.Session) + ",\"generation\":" + JsonOut.Int(observe.Generation) +
                ",\"frame\":" + JsonOut.Str(observe.Frame);
            string begin = "{\"ctl\":\"image_begin\"," + binding + ",\"op\":" + JsonOut.Str(observe.Op) +
                ",\"seq\":" + JsonOut.Int(observe.Seq) + ",\"pose_seq\":" + JsonOut.Int(observe.PoseSeq) +
                ",\"sim_ms\":" + JsonOut.Int(observe.SimMs) + ",\"width\":" + JsonOut.Int(observe.Image.Width) +
                ",\"height\":" + JsonOut.Int(observe.Image.Height) + ",\"length\":" + JsonOut.Int(png.Length) +
                ",\"sha256\":" + JsonOut.Str(hash) + "}";
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            lock (_writeLock)
            {
                if (!Send(begin)) return false;
                for (int offset = 0; offset < png.Length; offset += ImageChunkBytes)
                {
                    if (deadline.ElapsedMilliseconds > 2000) return ObservationDeadlineExceeded();
                    int count = Math.Min(ImageChunkBytes, png.Length - offset);
                    string data = Convert.ToBase64String(png, offset, count);
                    if (!Send("{\"ctl\":\"image_chunk\"," + binding + ",\"offset\":" + JsonOut.Int(offset) +
                              ",\"data\":" + JsonOut.Str(data) + "}")) return false;
#if KAKAPO_AUDIT_PROBE
                    if (offset == 0 && AuditAfterFirstImageChunk != null)
                    {
                        var probe = AuditAfterFirstImageChunk;
                        AuditAfterFirstImageChunk = null;
                        probe();
                    }
#endif
                }
                if (deadline.ElapsedMilliseconds > 2000) return ObservationDeadlineExceeded();
                return Send(MessageWriter.ToJson(observe));
            }
        }

        public void Disconnect()
        {
            Interlocked.Increment(ref _connectionEpoch);
            Connected = false;
            try { if (_stream != null) _stream.Dispose(); } catch (Exception) { }
            try { if (_client != null) _client.Close(); } catch (Exception) { }
            _stream = null;
            _client = null;
            // Do not admit queued messages from a previous socket to a new connection.
            if (_reader != null && _reader != Thread.CurrentThread)
                _reader.Join(500);
            _reader = null;
            _inbound = new Inbound();
        }

        public void Dispose()
        {
            Disconnect();
        }
    }
}
