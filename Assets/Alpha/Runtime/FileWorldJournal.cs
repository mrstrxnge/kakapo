using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using Alpha.Contract;

namespace Alpha.Runtime
{
    /// <summary>
    /// Durable world journal for the Unity side: one canonical JSON record per line in
    /// world_journal.jsonl. The append + fsync of a newline-terminated line is the single commit
    /// point of the world: the gate only acts on a record after TryAppend returned true.
    ///
    /// Crash/fault rules (STOP review 29.12.2026):
    ///  - Exclusive writer: the file is opened with FileShare.None and a native exclusive lock held for the
    ///    whole writer lifetime; a second writer fails to open. Recovery and appends happen under
    ///    this lock, on the same open descriptor.
    ///  - Only newline-terminated lines are committed. Recovery scans the file, parses every
    ///    complete line (a complete invalid line is corruption -> open fails, nothing is modified),
    ///    then removes the uncommitted tail after the last newline (SetLength + fsync) before any
    ///    further append. An unterminated line is never read as a record, even if it parses.
    ///  - No OpenOrCreate: a new journal is created with CreateNew; an existing journal is opened
    ///    with Open (a missing file with createIfMissing=false is an error, never an empty journal).
    ///  - A failed append rolls the file back to the previous length (SetLength + fsync); if the
    ///    rollback itself fails the writer is poisoned and refuses all further appends.
    /// </summary>
    public sealed class FileWorldJournal : IWorldJournalSink, IDisposable
    {
        public const string FileName = "world_journal.jsonl";

        public string Path { get; }
        public bool Poisoned { get; private set; }
        public string LastError { get; private set; }
        /// <summary>Bytes removed as an uncommitted torn tail during Open (0 if clean).</summary>
        public long TornBytesDiscarded { get; private set; }
        /// <summary>Committed records read during Open (recovered prefix, in order).</summary>
        public IReadOnlyList<WorldMessage> LoadedRecords { get; private set; } = new List<WorldMessage>();

        private FileStream _stream;
        private long _ownedLength;
        private FileStamp _stamp;
        private struct FileStamp
        {
            public long MtimeSec, MtimeNsec, CtimeSec, CtimeNsec;
            public bool Same(FileStamp other) => MtimeSec == other.MtimeSec && MtimeNsec == other.MtimeNsec &&
                CtimeSec == other.CtimeSec && CtimeNsec == other.CtimeNsec;
        }
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        // Linux statx has a documented fixed 256-byte UAPI. Darwin stat64 on 64-bit
        // macOS uses the platform SDK's stat64 ABI. Keep OS details in the file adapter.
        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct DarwinStat64
        {
            [FieldOffset(0)] public uint Device;
            [FieldOffset(4)] public ushort Mode;
            [FieldOffset(8)] public ulong Inode;
            [FieldOffset(48)] public long MtimeSec;
            [FieldOffset(56)] public long MtimeNsec;
            [FieldOffset(64)] public long CtimeSec;
            [FieldOffset(72)] public long CtimeNsec;
            [FieldOffset(96)] public long Size;
        }
        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct LinuxStatx
        {
            [FieldOffset(0)] public uint Mask;
            [FieldOffset(28)] public ushort Mode;
            [FieldOffset(32)] public ulong Inode;
            [FieldOffset(40)] public ulong Size;
            [FieldOffset(96)] public long CtimeSec;
            [FieldOffset(104)] public uint CtimeNsec;
            [FieldOffset(112)] public long MtimeSec;
            [FieldOffset(120)] public uint MtimeNsec;
            [FieldOffset(136)] public uint DevMajor;
            [FieldOffset(140)] public uint DevMinor;
        }
        [DllImport("libSystem.B.dylib", EntryPoint = "flock", SetLastError = true)]
        private static extern int DarwinFlock(int fd, int operation);
        [DllImport("libSystem.B.dylib", EntryPoint = "stat64", SetLastError = true)]
        private static extern int DarwinStat(string path, out DarwinStat64 stat);
        [DllImport("libSystem.B.dylib", EntryPoint = "fstat64", SetLastError = true)]
        private static extern int DarwinFstat(int fd, out DarwinStat64 stat);
        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int LinuxFlock(int fd, int operation);
        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        private static extern int Statx(int fd, string path, int flags, uint mask, out LinuxStatx stat);

        private static int Fd(FileStream stream) => stream.SafeFileHandle.DangerousGetHandle().ToInt32();
        private static bool IsMac => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
        private static bool IsLinux => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

        private static void LockWriter(FileStream stream)
        {
            // FileShare.None plus POSIX flock works on Mono and modern .NET on Unix;
            // FileStream.Lock is unsupported by .NET on macOS. Closing the owned
            // descriptor releases flock, including on process death.
            if (IsMac || IsLinux)
            {
                int rc = IsMac ? DarwinFlock(Fd(stream), 6) : LinuxFlock(Fd(stream), 6); // LOCK_EX|LOCK_NB
                if (rc != 0) throw new IOException("exclusive flock failed (errno " + Marshal.GetLastWin32Error() + ")");
            }
            else if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                throw new PlatformNotSupportedException("exclusive world journal ownership unverified on this OS");
            // Windows FileShare.None excludes other opens/deletes for the held handle.
        }

        private static bool OwnsPath(FileStream stream, string path, long expectedLength, out FileStamp stamp)
        {
            stamp = default;
            if (expectedLength < 0 || !File.Exists(path) || stream.Length != expectedLength) return false;
            if (IsMac)
            {
                DarwinStat64 fd, named;
                bool owns = DarwinFstat(Fd(stream), out fd) == 0 && DarwinStat(path, out named) == 0 &&
                    (fd.Mode & 0xF000) == 0x8000 && (named.Mode & 0xF000) == 0x8000 &&
                    fd.Device == named.Device && fd.Inode == named.Inode && fd.Size == expectedLength && named.Size == expectedLength;
                if (owns) stamp = new FileStamp { MtimeSec=fd.MtimeSec, MtimeNsec=fd.MtimeNsec, CtimeSec=fd.CtimeSec, CtimeNsec=fd.CtimeNsec };
                return owns;
            }
            if (IsLinux)
            {
                LinuxStatx fd, named;
                const uint required = 0x3C1; // type, inode, size, mtime, ctime
                bool owns = Statx(Fd(stream), "", 0x1000, required, out fd) == 0 && // AT_EMPTY_PATH
                    Statx(-100, path, 0, required, out named) == 0 && // AT_FDCWD
                    (fd.Mask & required) == required && (named.Mask & required) == required &&
                    (fd.Mode & 0xF000) == 0x8000 && (named.Mode & 0xF000) == 0x8000 &&
                    fd.Inode == named.Inode && fd.DevMajor == named.DevMajor && fd.DevMinor == named.DevMinor &&
                    fd.Size == (ulong)expectedLength && named.Size == (ulong)expectedLength;
                if (owns) stamp = new FileStamp { MtimeSec=fd.MtimeSec, MtimeNsec=fd.MtimeNsec, CtimeSec=fd.CtimeSec, CtimeNsec=fd.CtimeNsec };
                return owns;
            }
            // FileShare.None denies write/delete on Windows; use the handle length
            // and named-file length and last-write stamp as an extra guard.
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) stamp.MtimeSec = File.GetLastWriteTimeUtc(path).Ticks;
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && new FileInfo(path).Length == expectedLength;
        }

        private FileWorldJournal(string path)
        {
            Path = path;
        }

        /// <summary>
        /// Opens the journal for exclusive writing, recovering an uncommitted tail first.
        /// createIfMissing=true: create a new file atomically (CreateNew) or open an existing one.
        /// createIfMissing=false: the file must already exist.
        /// </summary>
        public static bool Open(string path, bool createIfMissing, out FileWorldJournal journal, out string error)
        {
            journal = null;
            error = null;
            FileStream fs = null;
            try
            {
                string dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                if (createIfMissing)
                {
                    try
                    {
                        fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                    }
                    catch (IOException)
                    {
                        // already exists -> fall through to exclusive open below
                    }
                }
                if (fs == null)
                {
                    if (!File.Exists(path))
                    {
                        error = "world journal does not exist: " + path;
                        return false;
                    }
                    fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }

                try
                {
                    LockWriter(fs);
                }
                catch (Exception lockEx)
                {
                    fs.Dispose();
                    error = "world journal is locked by another writer: " + lockEx.Message;
                    return false;
                }

                long len = fs.Length;
                if (!OwnsPath(fs, path, len, out _)) throw new IOException("journal path no longer names the owned file");
                byte[] bytes = new byte[len];
                int read = 0;
                while (read < len)
                {
                    int n = fs.Read(bytes, read, (int)Math.Min(len - read, int.MaxValue));
                    if (n <= 0) break;
                    read += n;
                }

                int validEnd = 0;
                int start = 0;
                int lineNo = 0;
                var parsedRecords = new List<WorldMessage>();
                for (int i = 0; i < read; i++)
                {
                    if (bytes[i] != (byte)'\n') continue;
                    lineNo++;
                    int lineLen = i - start;
                    {
                        string line = StrictUtf8.GetString(bytes, start, lineLen);
                        WorldMessage msg;
                        ContractError cerr;
                        if (!MessageParser.TryParse(line, out msg, out cerr) || !msg.IsWorldEvent)
                        {
                            fs.Dispose();
                            error = "world journal line " + lineNo + " is corrupt" +
                                    (cerr.Code != ErrorCode.None ? " (" + cerr.Code + ": " + cerr.Detail + ")" : " (not a world event)");
                            return false;
                        }
                        parsedRecords.Add(msg);
                    }
                    start = i + 1;
                    validEnd = start;
                }

                long torn = read - validEnd;
                if (torn > 0)
                {
                    if (!OwnsPath(fs, path, len, out _)) throw new IOException("journal replaced during recovery");
                    // uncommitted tail after the last newline: remove it durably before writing again
                    fs.SetLength(validEnd);
                    fs.Flush(true);
                }
                if (!OwnsPath(fs, path, validEnd, out var stamp)) throw new IOException("journal replaced during recovery");
                fs.Seek(0, SeekOrigin.End);
                journal = new FileWorldJournal(path) { _stream = fs, _ownedLength = validEnd, _stamp = stamp, TornBytesDiscarded = torn, LoadedRecords = parsedRecords };
                return true;
            }
            catch (Exception ex)
            {
                try { if (fs != null) fs.Dispose(); } catch (Exception) { }
                error = "world journal open failed: " + ex.Message;
                return false;
            }
        }

        /// <summary>Read-only inspection: only newline-terminated lines count; a torn final tail is ignored; a complete invalid line is an error.</summary>
        public static bool TryLoad(string path, out List<WorldMessage> records, out string error)
        {
            records = new List<WorldMessage>();
            error = null;
            if (!File.Exists(path)) return true;
            byte[] bytes;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    bytes = new byte[fs.Length];
                    int got = 0;
                    while (got < bytes.Length)
                    {
                        int n = fs.Read(bytes, got, bytes.Length - got);
                        if (n <= 0) break;
                        got += n;
                    }
                }
            }
            catch (Exception ex) { error = "journal read failed: " + ex.Message; return false; }
            int lastNl = Array.LastIndexOf(bytes, (byte)'\n');
            if (lastNl < 0) return true; // nothing committed yet
            string text;
            try { text = StrictUtf8.GetString(bytes, 0, lastNl); }
            catch (Exception ex) { error = "journal UTF-8 invalid: " + ex.Message; return false; }
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                WorldMessage msg;
                ContractError perr;
                if (!MessageParser.TryParse(lines[i], out msg, out perr) || !msg.IsWorldEvent)
                {
                    error = "journal line " + (i + 1) + " is corrupt: " +
                            (perr.Code != ErrorCode.None ? perr.ToString() : "not a world event");
                    records.Clear();
                    return false;
                }
                records.Add(msg);
            }
            return true;
        }

        /// <summary>Reads all committed (newline-terminated) records through this writer's own handle.</summary>
        public List<WorldMessage> SnapshotRecords()
        {
            var list = new List<WorldMessage>();
            if (_stream == null) return list;
            try
            {
                long end = _stream.Length;
                _stream.Seek(0, SeekOrigin.Begin);
                byte[] bytes = new byte[end];
                int got = 0;
                while (got < end)
                {
                    int n = _stream.Read(bytes, got, (int)(end - got));
                    if (n <= 0) break;
                    got += n;
                }
                _stream.Seek(0, SeekOrigin.End);
                int lastNl = Array.LastIndexOf(bytes, (byte)'\n');
                if (lastNl < 0) return list;
                string text = Encoding.UTF8.GetString(bytes, 0, lastNl);
                string[] lines = text.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].Length == 0) continue;
                    WorldMessage msg;
                    ContractError err;
                    if (MessageParser.TryParse(lines[i], out msg, out err)) list.Add(msg);
                }
            }
            catch (Exception) { }
            return list;
        }

        /// <summary>Test helper: raw file content (even while the writer is open).</summary>
        public string ReadAllTextForTests()
        {
            using (var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        public bool TryAppend(WorldMessage record, out string error)
        {
            error = null;
            if (_stream == null || Poisoned)
            {
                error = Poisoned ? "world journal is poisoned after a failed rollback: " + LastError : "world journal is not open";
                LastError = error;
                return false;
            }
            long before = _ownedLength;
            // Never append to an orphan or to a file changed under the writer.
            try
            {
                if (!OwnsPath(_stream, Path, before, out var current) || !_stamp.Same(current))
                    throw new IOException("journal was removed, replaced or modified");
            }
            catch (Exception ex)
            {
                Poisoned = true; LastError = error = "journal ownership lost: " + ex.Message; return false;
            }
            try
            {
                string line = MessageWriter.ToJson(record) + "\n";
                byte[] bytes = new UTF8Encoding(false).GetBytes(line);
                _stream.Seek(0, SeekOrigin.End);
                _stream.Write(bytes, 0, bytes.Length);
                _stream.Flush(true); // fsync = commit point, conditional on owned path
                long expected = before + bytes.Length;
                if (!OwnsPath(_stream, Path, expected, out var committedStamp))
                {
                    Poisoned = true; LastError = error = "journal ownership lost during append"; return false;
                }
                _ownedLength = expected;
                _stamp = committedStamp;
                return true;
            }
            catch (Exception ex)
            {
                string note = "";
                try
                {
                    // If ownership changed, do not attempt to repair another file.
                    if (!OwnsPath(_stream, Path, _stream.Length, out _)) throw new IOException("journal path no longer owned");
                    _stream.SetLength(before);
                    _stream.Flush(true);
                    if (!OwnsPath(_stream, Path, before, out _stamp)) throw new IOException("journal ownership lost during rollback");
                }
                catch (Exception rollbackEx)
                {
                    Poisoned = true;
                    note = " (rollback failed, writer poisoned: " + rollbackEx.Message + ")";
                }
                error = "journal append failed: " + ex.Message + note;
                LastError = error;
                return false;
            }
        }

        public void Close()
        {
            if (_stream == null) return;
            try
            {
                if (!Poisoned) _stream.Flush(true);
            }
            catch (Exception) { }
            _stream.Dispose();
            _stream = null;
        }

        public void Dispose()
        {
            Close();
        }
    }
}
