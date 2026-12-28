using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Alpha.Contract;

namespace Alpha.Runtime
{
    /// <summary>
    /// Durable world journal for the Unity side: one canonical JSON record per line in
    /// world_journal.jsonl. The append + fsync of a line is the single commit point of the world:
    /// the gate only acts on a record after TryAppend returned true.
    /// Load rules: a torn final line (no trailing newline after a crash mid-append) is discarded;
    /// a complete line that does not parse, or any corruption before the last line, fails the load
    /// and leaves the world locked (never a silent reset).
    /// </summary>
    public sealed class FileWorldJournal : IWorldJournalSink
    {
        public const string FileName = "world_journal.jsonl";

        public string Path { get; }
        public string LastError { get; private set; }

        private FileStream _stream;

        public FileWorldJournal(string path)
        {
            Path = path ?? throw new ArgumentNullException(nameof(path));
        }

        public static FileWorldJournal OpenIn(string directory)
        {
            Directory.CreateDirectory(directory);
            var journal = new FileWorldJournal(System.IO.Path.Combine(directory, FileName));
            journal.Open();
            return journal;
        }

        public void Open()
        {
            string dir = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _stream = new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            _stream.Seek(0, SeekOrigin.End);
        }

        public bool TryAppend(WorldMessage record, out string error)
        {
            error = null;
            if (_stream == null) { error = "world journal is not open"; LastError = error; return false; }
            try
            {
                string line = MessageWriter.ToJson(record) + "\n";
                byte[] bytes = new UTF8Encoding(false).GetBytes(line);
                _stream.Write(bytes, 0, bytes.Length);
                _stream.Flush(true); // fsync = commit point
                return true;
            }
            catch (Exception ex)
            {
                error = "journal append failed: " + ex.Message;
                LastError = error;
                return false;
            }
        }

        public void Close()
        {
            if (_stream == null) return;
            try { _stream.Flush(true); } catch (Exception) { }
            _stream.Dispose();
            _stream = null;
        }

        /// <summary>
        /// Loads all durable records. Returns false with an error on any corruption that is not a
        /// torn final write; records is the durable prefix in file order.
        /// </summary>
        public static bool TryLoad(string path, out List<WorldMessage> records, out string error)
        {
            records = new List<WorldMessage>();
            error = null;
            if (!File.Exists(path)) return true;
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (Exception ex) { error = "journal read failed: " + ex.Message; return false; }
            string text = Encoding.UTF8.GetString(bytes);
            if (text.Length == 0) return true;

            bool tornTail = !text.EndsWith("\n", StringComparison.Ordinal);
            string[] lines = text.Split('\n');
            int last = lines.Length - 1;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                bool isFinal = i == last;
                if (line.Length == 0) continue;
                WorldMessage msg;
                ContractError perr;
                if (!MessageParser.TryParse(line, out msg, out perr) || !msg.IsWorldEvent)
                {
                    if (isFinal && tornTail)
                    {
                        // crash during append: the uncommitted tail is discarded
                        break;
                    }
                    error = "journal line " + (i + 1) + " is corrupt: " + (perr.Code != ErrorCode.None ? perr.ToString() : "not a world event");
                    records.Clear();
                    return false;
                }
                records.Add(msg);
            }
            return true;
        }
    }
}
