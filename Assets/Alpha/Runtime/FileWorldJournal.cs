using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Alpha.Contract;

namespace Alpha.Runtime
{
    /// <summary>
    /// Durable world journal for the Unity side: one canonical JSON record per line in
    /// world_journal.jsonl. The append + fsync of a newline-terminated line is the single commit
    /// point of the world: the gate only acts on a record after TryAppend returned true.
    ///
    /// Crash/fault rules (STOP review 29.12.2026):
    ///  - Exclusive writer: the file is opened with FileShare.None and an fcntl lock held for the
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

        private FileStream _stream;
        private bool _locked;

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
                    fs.Lock(0, long.MaxValue);
                }
                catch (Exception lockEx)
                {
                    fs.Dispose();
                    error = "world journal is locked by another writer: " + lockEx.Message;
                    return false;
                }

                long len = fs.Length;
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
                for (int i = 0; i < read; i++)
                {
                    if (bytes[i] != (byte)'\n') continue;
                    lineNo++;
                    int lineLen = i - start;
                    if (lineLen > 0)
                    {
                        string line = Encoding.UTF8.GetString(bytes, start, lineLen);
                        WorldMessage msg;
                        ContractError cerr;
                        if (!MessageParser.TryParse(line, out msg, out cerr) || !msg.IsWorldEvent)
                        {
                            try { fs.Unlock(0, long.MaxValue); } catch (Exception) { }
                            fs.Dispose();
                            error = "world journal line " + lineNo + " is corrupt" +
                                    (cerr.Code != ErrorCode.None ? " (" + cerr.Code + ": " + cerr.Detail + ")" : " (not a world event)");
                            return false;
                        }
                    }
                    start = i + 1;
                    validEnd = start;
                }

                long torn = read - validEnd;
                if (torn > 0)
                {
                    // uncommitted tail after the last newline: remove it durably before writing again
                    fs.SetLength(validEnd);
                    fs.Flush(true);
                }
                fs.Seek(0, SeekOrigin.End);
                journal = new FileWorldJournal(path) { _stream = fs, _locked = true, TornBytesDiscarded = torn };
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
            try { bytes = File.ReadAllBytes(path); }
            catch (Exception ex) { error = "journal read failed: " + ex.Message; return false; }
            int lastNl = Array.LastIndexOf(bytes, (byte)'\n');
            if (lastNl < 0) return true; // nothing committed yet
            string text = Encoding.UTF8.GetString(bytes, 0, lastNl);
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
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
            long before = _stream.Length;
            try
            {
                string line = MessageWriter.ToJson(record) + "\n";
                byte[] bytes = new UTF8Encoding(false).GetBytes(line);
                _stream.Seek(0, SeekOrigin.End);
                _stream.Write(bytes, 0, bytes.Length);
                _stream.Flush(true); // fsync = commit point
                return true;
            }
            catch (Exception ex)
            {
                string note = "";
                try
                {
                    _stream.SetLength(before);
                    _stream.Flush(true);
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
                if (_locked)
                {
                    try { _stream.Unlock(0, long.MaxValue); } catch (Exception) { }
                    _locked = false;
                }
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
