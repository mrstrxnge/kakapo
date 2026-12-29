using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Alpha.Contract
{
    public enum MessageKind
    {
        Observe,
        Propose,
        Accept,
        Result,
        Progress,
        Tick,
        Ack,
        Reconcile,
        Replay,
    }

    public static class MessageTypes
    {
        public const string Observe = "observe";
        public const string Propose = "propose";
        public const string Accept = "accept";
        public const string Result = "result";
        public const string Progress = "progress";
        public const string Tick = "tick";
        public const string Ack = "ack";
        public const string Reconcile = "reconcile";
        public const string Replay = "replay";

        public static string Wire(MessageKind kind)
        {
            switch (kind)
            {
                case MessageKind.Observe: return Observe;
                case MessageKind.Propose: return Propose;
                case MessageKind.Accept: return Accept;
                case MessageKind.Result: return Result;
                case MessageKind.Progress: return Progress;
                case MessageKind.Tick: return Tick;
                case MessageKind.Ack: return Ack;
                case MessageKind.Reconcile: return Reconcile;
                case MessageKind.Replay: return Replay;
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }

        public static bool TryWire(string wire, out MessageKind kind)
        {
            switch (wire)
            {
                case Observe: kind = MessageKind.Observe; return true;
                case Propose: kind = MessageKind.Propose; return true;
                case Accept: kind = MessageKind.Accept; return true;
                case Result: kind = MessageKind.Result; return true;
                case Progress: kind = MessageKind.Progress; return true;
                case Tick: kind = MessageKind.Tick; return true;
                case Ack: kind = MessageKind.Ack; return true;
                case Reconcile: kind = MessageKind.Reconcile; return true;
                case Replay: kind = MessageKind.Replay; return true;
                default: kind = default; return false;
            }
        }
    }

    public sealed class ImageInfo
    {
        public string Format;
        public int Width;
        public int Height;
    }

    public sealed class ActionSpec
    {
        public string Kind;      // schauen | drehen | gehen | interagieren
        public double YawDeg;    // schauen
        public double PitchDeg;  // schauen
        public double Degrees;   // drehen
        public double DistanceM; // gehen

        public ActionSpec Clone()
        {
            return new ActionSpec { Kind = Kind, YawDeg = YawDeg, PitchDeg = PitchDeg, Degrees = Degrees, DistanceM = DistanceM };
        }

        public bool SameAs(ActionSpec other)
        {
            if (other == null || Kind != other.Kind) return false;
            switch (Kind)
            {
                case "schauen": return YawDeg == other.YawDeg && PitchDeg == other.PitchDeg;
                case "drehen": return Degrees == other.Degrees;
                case "gehen": return DistanceM == other.DistanceM;
                case "interagieren": return true;
                default: return false;
            }
        }
    }

    public sealed class Sensed
    {
        public bool? Contact;
        public string Load; // none | present

        public Sensed Clone() => new Sensed { Contact = Contact, Load = Load };
    }

    /// <summary>
    /// Physical facts measured together with a confirmed result (feet position, body/head angles).
    /// Optional on the wire (`result.pose`), persisted atomically with the result in the world journal;
    /// they are the world's own evidence, not something the model has to be given.
    /// </summary>
    public sealed class PoseFact
    {
        public double X, Y, Z, BodyYawDeg, HeadYawDeg, HeadPitchDeg;

        public PoseFact Clone() => new PoseFact { X = X, Y = Y, Z = Z, BodyYawDeg = BodyYawDeg, HeadYawDeg = HeadYawDeg, HeadPitchDeg = HeadPitchDeg };
    }

    public sealed class WorldMessage
    {
        public int V = 1;
        public MessageKind Kind;
        public string Session, World, Revision, Line;
        public long Generation;

        // world event / capture binding
        public long Seq;
        public string Frame, Op;
        public long PoseSeq, SimMs, FromMs, BaseSeq, RemainingMs, AfterSeq;
        public bool HasOp;
        public ImageInfo Image;
        public ActionSpec Action;
        public string Status;
        public Sensed Sensed;
        public PoseFact Pose;
        public WorldMessage Record;

        public string Type => MessageTypes.Wire(Kind);
        public bool IsWorldEvent => Kind == MessageKind.Accept || Kind == MessageKind.Result || Kind == MessageKind.Progress || Kind == MessageKind.Tick;

        public WorldMessage ShallowCopy()
        {
            return (WorldMessage)MemberwiseClone();
        }

        /// <summary>Deep copy: nested payloads are copied too, so no mutable state is shared across the gate boundary.</summary>
        public WorldMessage Clone()
        {
            var copy = (WorldMessage)MemberwiseClone();
            copy.Image = Image != null ? new ImageInfo { Format = Image.Format, Width = Image.Width, Height = Image.Height } : null;
            copy.Action = Action != null ? Action.Clone() : null;
            copy.Sensed = Sensed != null ? Sensed.Clone() : null;
            copy.Pose = Pose != null ? Pose.Clone() : null;
            copy.Record = Record != null ? Record.Clone() : null;
            return copy;
        }
    }

    public static class ContractLimits
    {
        public const int MaxIdLength = 32;
        public const int MinImageSide = 16;
        public const int MaxImageSide = 4096;
        public const long MaxSafeInteger = 9007199254740991L; // 2^53 - 1
        public const long MinRemainingMs = 1;
        public const long MaxRemainingMs = 600000;
        public const double MaxGlanceYawDeg = 60.0;
        public const double MaxGlancePitchDeg = 30.0;
        public const double MinTurnDeg = 0.5;
        public const double MaxTurnDeg = 180.0;
        public const double MinGoMeters = 0.05;
        public const double MaxGoMeters = 2.0;
    }

    public static class MessageParser
    {
        public const int Version = 1;

        public static readonly string[] ActionKinds = { "schauen", "drehen", "gehen", "interagieren" };
        public static readonly string[] Statuses = { "applied", "no_effect", "aborted" };
        public static readonly string[] Loads = { "none", "present" };
        public static readonly string[] ImageFormats = { "png" };

        public static bool TryParse(string json, out WorldMessage message, out ContractError error)
        {
            message = null;
            JsonValue root;
            if (!StrictJson.TryParse(json, out root, out error)) return false;
            return TryFromJson(root, false, out message, out error);
        }

        internal static bool TryFromJson(JsonValue root, bool embedded, out WorldMessage msg, out ContractError error)
        {
            msg = null;
            error = default;
            if (!(root is JsonObject o)) return Fail(out error, ErrorCode.MalformedJson, "root must be an object");

            // v
            JsonValue vVal;
            if (!o.TryGet("v", out vVal)) return Fail(out error, ErrorCode.MissingField, "v");
            if (!(vVal is JsonNumber vNum)) return Fail(out error, ErrorCode.WrongType, "v must be an integer");
            if (!vNum.IsInteger) return Fail(out error, ErrorCode.WrongType, "v must be an integer");
            if (vNum.Value != Version) return Fail(out error, ErrorCode.UnknownVersion, "unsupported version " + vNum.Raw);

            // type
            JsonValue tVal;
            if (!o.TryGet("type", out tVal)) return Fail(out error, ErrorCode.MissingField, "type");
            if (!(tVal is JsonString tStr)) return Fail(out error, ErrorCode.WrongType, "type must be a string");
            MessageKind kind;
            if (!MessageTypes.TryWire(tStr.Value, out kind)) return Fail(out error, ErrorCode.UnknownType, "unknown type '" + tStr.Value + "'");
            if (embedded && kind != MessageKind.Result && kind != MessageKind.Progress && kind != MessageKind.Tick && kind != MessageKind.Accept)
                return Fail(out error, ErrorCode.BadValue, "embedded record must be a world event, got '" + tStr.Value + "'");

            var r = new Reader(o, "message");

            string[] specific;
            switch (kind)
            {
                case MessageKind.Observe: specific = new[] { "seq", "frame", "pose_seq", "op", "sim_ms", "remaining_ms", "image" }; break;
                case MessageKind.Propose: specific = new[] { "frame", "pose_seq", "op", "action", "base_seq" }; break;
                case MessageKind.Accept: specific = new[] { "seq", "sim_ms", "from_ms", "op", "base_seq", "frame", "pose_seq", "action" }; break;
                case MessageKind.Result: specific = new[] { "frame", "op", "seq", "status", "sim_ms", "sensed", "pose_seq", "base_seq", "from_ms", "pose" }; break;
                case MessageKind.Progress: specific = new[] { "frame", "op", "seq", "sim_ms", "from_ms", "pose_seq", "sensed" }; break;
                case MessageKind.Tick: specific = new[] { "seq", "sim_ms", "from_ms", "pose", "pose_seq" }; break;
                case MessageKind.Ack: specific = new[] { "op", "seq" }; break;
                case MessageKind.Reconcile: specific = new[] { "after_seq", "op" }; break;
                case MessageKind.Replay: specific = new[] { "record" }; break;
                default: return Fail(out error, ErrorCode.UnknownType, "unknown type");
            }
            r.Only(Concat(new[] { "v", "type", "session", "world", "revision", "line", "generation" }, specific));
            if (r.Error.HasValue) return Fail(out error, r.Error.Value.Code, r.Error.Value.Detail);

            var m = new WorldMessage { V = Version, Kind = kind };
            m.Session = r.ReqId("session");
            m.World = r.ReqId("world");
            m.Revision = r.ReqId("revision");
            m.Line = r.ReqId("line");
            m.Generation = r.ReqInt("generation", 0, ContractLimits.MaxSafeInteger);

            switch (kind)
            {
                case MessageKind.Observe:
                    m.Seq = r.ReqInt("seq", 0, ContractLimits.MaxSafeInteger);
                    m.Frame = r.ReqId("frame");
                    m.PoseSeq = r.ReqInt("pose_seq", 0, ContractLimits.MaxSafeInteger);
                    m.Op = r.ReqId("op");
                    m.SimMs = r.ReqInt("sim_ms", 0, ContractLimits.MaxSafeInteger);
                    m.RemainingMs = r.ReqInt("remaining_ms", ContractLimits.MinRemainingMs, ContractLimits.MaxRemainingMs);
                    m.Image = ParseImage(r, "image");
                    break;
                case MessageKind.Propose:
                    m.Frame = r.ReqId("frame");
                    m.PoseSeq = r.ReqInt("pose_seq", 0, ContractLimits.MaxSafeInteger);
                    m.Op = r.ReqId("op");
                    m.Action = ParseAction(r, "action");
                    m.BaseSeq = r.ReqInt("base_seq", 0, ContractLimits.MaxSafeInteger);
                    break;
                case MessageKind.Accept:
                    m.Seq = r.ReqInt("seq", 0, ContractLimits.MaxSafeInteger);
                    m.SimMs = r.ReqInt("sim_ms", 0, ContractLimits.MaxSafeInteger);
                    m.FromMs = r.ReqInt("from_ms", 0, ContractLimits.MaxSafeInteger);
                    m.Op = r.ReqId("op");
                    m.BaseSeq = r.ReqInt("base_seq", 0, ContractLimits.MaxSafeInteger);
                    m.Frame = r.ReqId("frame");
                    m.PoseSeq = r.ReqInt("pose_seq", 0, ContractLimits.MaxSafeInteger);
                    m.Action = ParseAction(r, "action");
                    if (r.Error == null && m.FromMs > m.SimMs) r.BadValue("from_ms must not exceed sim_ms");
                    if (r.Error == null && m.BaseSeq >= m.Seq) r.BadValue("base_seq must be lower than seq");
                    break;
                case MessageKind.Result:
                    m.Frame = r.ReqId("frame");
                    m.Op = r.ReqId("op");
                    m.Seq = r.ReqInt("seq", 0, ContractLimits.MaxSafeInteger);
                    m.Status = r.ReqEnum("status", Statuses);
                    m.SimMs = r.ReqInt("sim_ms", 0, ContractLimits.MaxSafeInteger);
                    m.Sensed = ParseSensed(r, "sensed");
                    m.PoseSeq = r.ReqInt("pose_seq", 0, ContractLimits.MaxSafeInteger);
                    m.BaseSeq = r.ReqInt("base_seq", 0, ContractLimits.MaxSafeInteger);
                    m.FromMs = r.ReqInt("from_ms", 0, ContractLimits.MaxSafeInteger);
                    if (r.Error == null && m.FromMs > m.SimMs) r.BadValue("from_ms must not exceed sim_ms");
                    if (r.Error == null && m.BaseSeq >= m.Seq) r.BadValue("base_seq must be lower than seq");
                    {
                        JsonValue poseVal;
                        if (o.TryGet("pose", out poseVal)) m.Pose = ParsePose(r, poseVal);
                    }
                    break;
                case MessageKind.Progress:
                    m.Frame = r.ReqId("frame");
                    m.Op = r.ReqId("op");
                    m.Seq = r.ReqInt("seq", 0, ContractLimits.MaxSafeInteger);
                    m.SimMs = r.ReqInt("sim_ms", 0, ContractLimits.MaxSafeInteger);
                    m.FromMs = r.ReqInt("from_ms", 0, ContractLimits.MaxSafeInteger);
                    m.PoseSeq = r.ReqInt("pose_seq", 0, ContractLimits.MaxSafeInteger);
                    m.Sensed = ParseSensed(r, "sensed");
                    if (r.Error == null && m.FromMs > m.SimMs) r.BadValue("from_ms must not exceed sim_ms");
                    break;
                case MessageKind.Tick:
                    m.Seq = r.ReqInt("seq", 0, ContractLimits.MaxSafeInteger);
                    m.SimMs = r.ReqInt("sim_ms", 0, ContractLimits.MaxSafeInteger);
                    m.FromMs = r.ReqInt("from_ms", 0, ContractLimits.MaxSafeInteger);
                    if (r.Error == null && m.FromMs > m.SimMs) r.BadValue("from_ms must not exceed sim_ms");
                    {
                        JsonValue poseVal, seqVal;
                        bool hasPose = o.TryGet("pose", out poseVal);
                        bool hasSeq = o.TryGet("pose_seq", out seqVal);
                        if (hasPose != hasSeq) r.BadValue("tick requires pose and pose_seq together");
                        if (hasPose && hasSeq)
                        {
                            m.Pose = ParsePose(r, poseVal);
                            m.PoseSeq = r.ReqInt("pose_seq", 1, ContractLimits.MaxSafeInteger);
                        }
                    }
                    break;
                case MessageKind.Ack:
                    m.Op = r.ReqId("op");
                    m.Seq = r.ReqInt("seq", 0, ContractLimits.MaxSafeInteger);
                    break;
                case MessageKind.Reconcile:
                    m.AfterSeq = r.ReqInt("after_seq", 0, ContractLimits.MaxSafeInteger);
                    JsonValue opVal;
                    if (o.TryGet("op", out opVal))
                    {
                        if (!(opVal is JsonString opStr)) r.WrongType("op must be a string");
                        else if (!IsValidId(opStr.Value)) r.BadValue("op is not a valid id");
                        else { m.Op = opStr.Value; m.HasOp = true; }
                    }
                    break;
                case MessageKind.Replay:
                    JsonValue recVal;
                    if (!o.TryGet("record", out recVal)) r.Missing("record");
                    else if (!(recVal is JsonObject recObj)) r.WrongType("record must be an object");
                    else
                    {
                        WorldMessage record;
                        ContractError recErr;
                        if (!TryFromJson(recObj, true, out record, out recErr))
                        {
                            return Fail(out error, recErr.Code, "record." + recErr.Detail);
                        }
                        if (record.World != m.World || record.Revision != m.Revision || record.Line != m.Line)
                            return Fail(out error, ErrorCode.BindingMismatch, "record binding differs from outer binding");
                        m.Record = record;
                    }
                    break;
            }

            if (r.Error.HasValue) return Fail(out error, r.Error.Value.Code, r.Error.Value.Detail);
            msg = m;
            return true;
        }

        private static string[] Concat(string[] a, string[] b)
        {
            var result = new string[a.Length + b.Length];
            Array.Copy(a, result, a.Length);
            Array.Copy(b, 0, result, a.Length, b.Length);
            return result;
        }

        private static ImageInfo ParseImage(Reader r, string name)
        {
            var o = r.ReqObject(name);
            if (o == null) return null;
            var sub = new Reader(o, name);
            sub.Only(new[] { "format", "width", "height" });
            var info = new ImageInfo
            {
                Format = sub.ReqEnum("format", ImageFormats),
                Width = (int)sub.ReqInt("width", ContractLimits.MinImageSide, ContractLimits.MaxImageSide),
                Height = (int)sub.ReqInt("height", ContractLimits.MinImageSide, ContractLimits.MaxImageSide),
            };
            if (sub.Error.HasValue && !r.Error.HasValue) r.SetError(sub.Error.Value);
            return info;
        }

        private static Sensed ParseSensed(Reader r, string name)
        {
            var o = r.ReqObject(name);
            if (o == null) return null;
            var sub = new Reader(o, name);
            sub.Only(new[] { "contact", "load" });
            var s = new Sensed();
            JsonValue v;
            if (o.TryGet("contact", out v))
            {
                var b = v as JsonBool;
                if (b == null) sub.WrongType("contact must be a boolean");
                else s.Contact = b.Value;
            }
            if (o.TryGet("load", out v))
            {
                var str = v as JsonString;
                if (str == null) sub.WrongType("load must be a string");
                else if (Array.IndexOf(Loads, str.Value) < 0) sub.BadValue("load must be one of " + string.Join(",", Loads));
                else s.Load = str.Value;
            }
            if (sub.Error.HasValue && !r.Error.HasValue) r.SetError(sub.Error.Value);
            return s;
        }

        private static PoseFact ParsePose(Reader r, JsonValue value)
        {
            var o = value as JsonObject;
            if (o == null) { r.WrongType("pose must be an object"); return null; }
            var sub = new Reader(o, "pose");
            sub.Only(new[] { "x", "y", "z", "body_yaw_deg", "head_yaw_deg", "head_pitch_deg" });
            var p = new PoseFact
            {
                X = sub.ReqNumber("x", -1e6, 1e6),
                Y = sub.ReqNumber("y", -1e6, 1e6),
                Z = sub.ReqNumber("z", -1e6, 1e6),
                BodyYawDeg = sub.ReqNumber("body_yaw_deg", -1e6, 1e6),
                HeadYawDeg = sub.ReqNumber("head_yaw_deg", -1e6, 1e6),
                HeadPitchDeg = sub.ReqNumber("head_pitch_deg", -1e6, 1e6),
            };
            if (sub.Error.HasValue && !r.Error.HasValue) r.SetError(sub.Error.Value);
            return p;
        }

        private static ActionSpec ParseAction(Reader r, string name)
        {
            var o = r.ReqObject(name);
            if (o == null) return null;
            var sub = new Reader(o, name);
            var kind = sub.ReqString("kind");
            if (sub.Error == null && Array.IndexOf(ActionKinds, kind) < 0)
                sub.BadValue("unknown action kind '" + kind + "'");
            if (sub.Error.HasValue) { r.SetError(sub.Error.Value); return null; }

            var a = new ActionSpec { Kind = kind };
            switch (kind)
            {
                case "schauen":
                    sub.Only(new[] { "kind", "yaw_deg", "pitch_deg" });
                    a.YawDeg = sub.ReqNumber("yaw_deg", -ContractLimits.MaxGlanceYawDeg, ContractLimits.MaxGlanceYawDeg);
                    a.PitchDeg = sub.ReqNumber("pitch_deg", -ContractLimits.MaxGlancePitchDeg, ContractLimits.MaxGlancePitchDeg);
                    if (sub.Error == null && Math.Abs(a.YawDeg) < 1e-9 && Math.Abs(a.PitchDeg) < 1e-9)
                        sub.BadValue("glance must change the view");
                    break;
                case "drehen":
                    sub.Only(new[] { "kind", "degrees" });
                    a.Degrees = sub.ReqNumber("degrees", -ContractLimits.MaxTurnDeg, ContractLimits.MaxTurnDeg);
                    if (sub.Error == null && Math.Abs(a.Degrees) < ContractLimits.MinTurnDeg)
                        sub.BadValue("turn must be at least " + ContractLimits.MinTurnDeg.ToString(CultureInfo.InvariantCulture) + " degrees");
                    break;
                case "gehen":
                    sub.Only(new[] { "kind", "distance_m" });
                    a.DistanceM = sub.ReqNumber("distance_m", ContractLimits.MinGoMeters, ContractLimits.MaxGoMeters);
                    break;
                case "interagieren":
                    sub.Only(new[] { "kind" });
                    break;
            }
            if (sub.Error.HasValue) { r.SetError(sub.Error.Value); return null; }
            return a;
        }

        public static bool IsValidId(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > ContractLimits.MaxIdLength) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool alphaNum = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
                if (i == 0)
                {
                    if (!alphaNum) return false;
                }
                else
                {
                    if (!alphaNum && c != '_' && c != '-') return false;
                }
            }
            return true;
        }

        private static bool Fail(out ContractError error, ErrorCode code, string detail)
        {
            error = new ContractError(code, detail);
            return false;
        }

        private sealed class Reader
        {
            private readonly JsonObject _o;
            private readonly string _path;
            public ContractError? Error;

            public Reader(JsonObject o, string path) { _o = o; _path = path; }

            public void Only(IEnumerable<string> allowed)
            {
                var set = new HashSet<string>(allowed, StringComparer.Ordinal);
                foreach (string key in _o.Keys)
                {
                    if (!set.Contains(key))
                    {
                        Bad(ErrorCode.UnknownField, "unknown field '" + _path + "." + key + "'");
                        return;
                    }
                }
            }

            public void SetError(ContractError e) { if (Error == null) Error = e; }
            public void BadValue(string detail) => Bad(ErrorCode.BadValue, _path + "." + detail);
            public void WrongType(string detail) => Bad(ErrorCode.WrongType, _path + "." + detail);
            public void Missing(string detail) => Bad(ErrorCode.MissingField, _path + "." + detail);

            private void Bad(ErrorCode code, string detail) { if (Error == null) Error = new ContractError(code, detail); }

            private JsonValue Req(string name)
            {
                JsonValue v;
                if (!_o.TryGet(name, out v)) { Missing(name); return null; }
                return v;
            }

            public string ReqString(string name)
            {
                var v = Req(name);
                if (v == null) return null;
                var s = v as JsonString;
                if (s == null) { WrongType(name + " must be a string"); return null; }
                if (s.Value.Length > Constant.MaxStringChars) { Bad(ErrorCode.TooLarge, name + " too long"); return null; }
                return s.Value;
            }

            public string ReqId(string name)
            {
                var s = ReqString(name);
                if (s == null) return null;
                if (!IsValidId(s)) { Bad(ErrorCode.BadValue, _path + "." + name + " is not a valid id"); return null; }
                return s;
            }

            public string ReqEnum(string name, string[] allowed)
            {
                var s = ReqString(name);
                if (s == null) return null;
                if (Array.IndexOf(allowed, s) < 0) { Bad(ErrorCode.BadValue, _path + "." + name + " must be one of " + string.Join(",", allowed)); return null; }
                return s;
            }

            public long ReqInt(string name, long min, long max)
            {
                var v = Req(name);
                if (v == null) return 0;
                return ReadInt(name, v, min, max);
            }

            private long ReadInt(string name, JsonValue v, long min, long max)
            {
                var n = v as JsonNumber;
                if (n == null) { WrongType(name + " must be an integer"); return 0; }
                if (!n.IsInteger) { WrongType(name + " must be an integer, got '" + n.Raw + "'"); return 0; }
                long value;
                if (!long.TryParse(n.Raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
                {
                    Bad(ErrorCode.BadValue, _path + "." + name + " out of range");
                    return 0;
                }
                if (value < min || value > max)
                {
                    Bad(ErrorCode.BadValue, _path + "." + name + " out of range [" + min + "," + max + "]");
                    return 0;
                }
                return value;
            }

            public double ReqNumber(string name, double min, double max)
            {
                var v = Req(name);
                if (v == null) return 0;
                var n = v as JsonNumber;
                if (n == null) { WrongType(name + " must be a number"); return 0; }
                if (double.IsNaN(n.Value) || double.IsInfinity(n.Value)) { Bad(ErrorCode.NonFiniteNumber, _path + "." + name + " is not finite"); return 0; }
                if (n.Value < min || n.Value > max) { Bad(ErrorCode.BadValue, _path + "." + name + " out of range [" + min + "," + max + "]"); return 0; }
                return n.Value;
            }

            public JsonObject ReqObject(string name)
            {
                var v = Req(name);
                if (v == null) return null;
                var o = v as JsonObject;
                if (o == null) { WrongType(name + " must be an object"); return null; }
                return o;
            }
        }
    }

    public static class MessageWriter
    {
        public static string ToJson(WorldMessage m)
        {
            if (m == null) throw new ArgumentNullException(nameof(m));
            var sb = new StringBuilder(256);
            sb.Append('{');
            Field(sb, "v", JsonOut.Int(m.V)).Append(',');
            Field(sb, "type", JsonOut.Str(m.Type)).Append(',');
            Field(sb, "session", JsonOut.Str(m.Session)).Append(',');
            Field(sb, "world", JsonOut.Str(m.World)).Append(',');
            Field(sb, "revision", JsonOut.Str(m.Revision)).Append(',');
            Field(sb, "line", JsonOut.Str(m.Line)).Append(',');
            Field(sb, "generation", JsonOut.Int(m.Generation));

            switch (m.Kind)
            {
                case MessageKind.Observe:
                    sb.Append(',');
                    Field(sb, "seq", JsonOut.Int(m.Seq)).Append(',');
                    Field(sb, "frame", JsonOut.Str(m.Frame)).Append(',');
                    Field(sb, "pose_seq", JsonOut.Int(m.PoseSeq)).Append(',');
                    Field(sb, "op", JsonOut.Str(m.Op)).Append(',');
                    Field(sb, "sim_ms", JsonOut.Int(m.SimMs)).Append(',');
                    Field(sb, "remaining_ms", JsonOut.Int(m.RemainingMs)).Append(',');
                    sb.Append("\"image\":{\"format\":").Append(JsonOut.Str(m.Image.Format))
                      .Append(",\"width\":").Append(JsonOut.Int(m.Image.Width))
                      .Append(",\"height\":").Append(JsonOut.Int(m.Image.Height)).Append('}');
                    break;
                case MessageKind.Propose:
                    sb.Append(',');
                    Field(sb, "frame", JsonOut.Str(m.Frame)).Append(',');
                    Field(sb, "pose_seq", JsonOut.Int(m.PoseSeq)).Append(',');
                    Field(sb, "op", JsonOut.Str(m.Op)).Append(',');
                    sb.Append("\"action\":").Append(ActionJson(m.Action)).Append(',');
                    Field(sb, "base_seq", JsonOut.Int(m.BaseSeq));
                    break;
                case MessageKind.Accept:
                    sb.Append(',');
                    Field(sb, "seq", JsonOut.Int(m.Seq)).Append(',');
                    Field(sb, "sim_ms", JsonOut.Int(m.SimMs)).Append(',');
                    Field(sb, "from_ms", JsonOut.Int(m.FromMs)).Append(',');
                    Field(sb, "op", JsonOut.Str(m.Op)).Append(',');
                    Field(sb, "base_seq", JsonOut.Int(m.BaseSeq)).Append(',');
                    Field(sb, "frame", JsonOut.Str(m.Frame)).Append(',');
                    Field(sb, "pose_seq", JsonOut.Int(m.PoseSeq)).Append(',');
                    sb.Append("\"action\":").Append(ActionJson(m.Action));
                    break;
                case MessageKind.Result:
                    sb.Append(',');
                    Field(sb, "frame", JsonOut.Str(m.Frame)).Append(',');
                    Field(sb, "op", JsonOut.Str(m.Op)).Append(',');
                    Field(sb, "seq", JsonOut.Int(m.Seq)).Append(',');
                    Field(sb, "status", JsonOut.Str(m.Status)).Append(',');
                    Field(sb, "sim_ms", JsonOut.Int(m.SimMs)).Append(',');
                    Field(sb, "sensed", SensedJson(m.Sensed)).Append(',');
                    Field(sb, "pose_seq", JsonOut.Int(m.PoseSeq)).Append(',');
                    Field(sb, "base_seq", JsonOut.Int(m.BaseSeq)).Append(',');
                    Field(sb, "from_ms", JsonOut.Int(m.FromMs));
                    if (m.Pose != null)
                    {
                        sb.Append(",\"pose\":{\"x\":").Append(JsonOut.Num(m.Pose.X))
                          .Append(",\"y\":").Append(JsonOut.Num(m.Pose.Y))
                          .Append(",\"z\":").Append(JsonOut.Num(m.Pose.Z))
                          .Append(",\"body_yaw_deg\":").Append(JsonOut.Num(m.Pose.BodyYawDeg))
                          .Append(",\"head_yaw_deg\":").Append(JsonOut.Num(m.Pose.HeadYawDeg))
                          .Append(",\"head_pitch_deg\":").Append(JsonOut.Num(m.Pose.HeadPitchDeg))
                          .Append('}');
                    }
                    break;
                case MessageKind.Progress:
                    sb.Append(',');
                    Field(sb, "frame", JsonOut.Str(m.Frame)).Append(',');
                    Field(sb, "op", JsonOut.Str(m.Op)).Append(',');
                    Field(sb, "seq", JsonOut.Int(m.Seq)).Append(',');
                    Field(sb, "sim_ms", JsonOut.Int(m.SimMs)).Append(',');
                    Field(sb, "from_ms", JsonOut.Int(m.FromMs)).Append(',');
                    Field(sb, "pose_seq", JsonOut.Int(m.PoseSeq)).Append(',');
                    Field(sb, "sensed", SensedJson(m.Sensed));
                    break;
                case MessageKind.Tick:
                    sb.Append(',');
                    Field(sb, "seq", JsonOut.Int(m.Seq)).Append(',');
                    Field(sb, "sim_ms", JsonOut.Int(m.SimMs)).Append(',');
                    Field(sb, "from_ms", JsonOut.Int(m.FromMs));
                    if (m.Pose != null)
                    {
                        sb.Append(',');
                        Field(sb, "pose_seq", JsonOut.Int(m.PoseSeq));
                        sb.Append(",\"pose\":{\"x\":").Append(JsonOut.Num(m.Pose.X))
                          .Append(",\"y\":").Append(JsonOut.Num(m.Pose.Y))
                          .Append(",\"z\":").Append(JsonOut.Num(m.Pose.Z))
                          .Append(",\"body_yaw_deg\":").Append(JsonOut.Num(m.Pose.BodyYawDeg))
                          .Append(",\"head_yaw_deg\":").Append(JsonOut.Num(m.Pose.HeadYawDeg))
                          .Append(",\"head_pitch_deg\":").Append(JsonOut.Num(m.Pose.HeadPitchDeg))
                          .Append('}');
                    }
                    break;
                case MessageKind.Ack:
                    sb.Append(',');
                    Field(sb, "op", JsonOut.Str(m.Op)).Append(',');
                    Field(sb, "seq", JsonOut.Int(m.Seq));
                    break;
                case MessageKind.Reconcile:
                    sb.Append(',');
                    Field(sb, "after_seq", JsonOut.Int(m.AfterSeq));
                    if (m.HasOp)
                    {
                        sb.Append(',');
                        Field(sb, "op", JsonOut.Str(m.Op));
                    }
                    break;
                case MessageKind.Replay:
                    sb.Append(',');
                    sb.Append("\"record\":").Append(ToJson(m.Record));
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static StringBuilder Field(StringBuilder sb, string name, string rawValue)
        {
            sb.Append('"').Append(name).Append("\":").Append(rawValue);
            return sb;
        }

        private static string ActionJson(ActionSpec a)
        {
            var sb = new StringBuilder();
            sb.Append('{');
            Field(sb, "kind", JsonOut.Str(a.Kind));
            switch (a.Kind)
            {
                case "schauen":
                    sb.Append(','); Field(sb, "yaw_deg", JsonOut.Num(a.YawDeg));
                    sb.Append(','); Field(sb, "pitch_deg", JsonOut.Num(a.PitchDeg));
                    break;
                case "drehen":
                    sb.Append(','); Field(sb, "degrees", JsonOut.Num(a.Degrees));
                    break;
                case "gehen":
                    sb.Append(','); Field(sb, "distance_m", JsonOut.Num(a.DistanceM));
                    break;
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static string SensedJson(Sensed s)
        {
            var sb = new StringBuilder();
            sb.Append('{');
            bool first = true;
            if (s != null)
            {
                if (s.Contact.HasValue)
                {
                    Field(sb, "contact", JsonOut.Bool(s.Contact.Value));
                    first = false;
                }
                if (s.Load != null)
                {
                    if (!first) sb.Append(',');
                    Field(sb, "load", JsonOut.Str(s.Load));
                }
            }
            sb.Append('}');
            return sb.ToString();
        }
    }
}
