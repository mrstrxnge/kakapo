using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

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
        public const int MaxFrameBytes = 65536;

        public bool Connected { get; private set; }
        public string LastError { get; private set; }
        public int DroppedInboundFrames { get; private set; }
        public int OversizeInboundFrames { get; private set; }
        public long BytesSent { get; private set; }
        public long BytesReceived { get; private set; }

        private TcpClient _client;
        private NetworkStream _stream;
        private Thread _reader;
        private readonly ConcurrentQueue<string> _incoming = new ConcurrentQueue<string>();
        private readonly object _writeLock = new object();
        private volatile bool _closing;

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
                _closing = false;
                Connected = true;
                _reader = new Thread(ReadLoop) { IsBackground = true, Name = "KakapoLoopbackReader" };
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

        private void ReadLoop()
        {
            var buf = new byte[4096];
            var line = new MemoryStream();
            try
            {
                while (!_closing)
                {
                    int n = _stream.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    BytesReceived += n;
                    for (int i = 0; i < n; i++)
                    {
                        byte b = buf[i];
                        if (b == (byte)'\n')
                        {
                            if (line.Length > 0)
                            {
                                _incoming.Enqueue(Encoding.UTF8.GetString(line.ToArray()));
                                line.SetLength(0);
                            }
                            continue;
                        }
                        line.WriteByte(b);
                        if (line.Length > MaxFrameBytes)
                        {
                            // bounded framing: oversize frame is discarded, not reassembled
                            OversizeInboundFrames++;
                            DroppedInboundFrames++;
                            line.SetLength(0);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // socket closed / reset
            }
            if (!_closing) LastError = LastError ?? "connection closed by peer";
            Connected = false;
        }

        public bool TryDequeue(out string line)
        {
            return _incoming.TryDequeue(out line);
        }

        public bool Send(string line)
        {
            if (!Connected || _stream == null) return false;
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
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

        public void Disconnect()
        {
            _closing = true;
            Connected = false;
            try { if (_stream != null) _stream.Dispose(); } catch (Exception) { }
            try { if (_client != null) _client.Close(); } catch (Exception) { }
            _stream = null;
            _client = null;
        }

        public void Dispose()
        {
            Disconnect();
        }
    }
}
