using System;
using System.Globalization;
using System.Text;
using Alpha.Contract;
using UnityEngine;

namespace Alpha.Runtime
{
    /// <summary>Temporary pose checkpoint: only measured pose, time and sequence — no goal, no target.</summary>
    public sealed class PoseCheckpoint
    {
        public int V = 1;
        public string Kind = "pose_checkpoint";
        public string World = "alpha01";
        public string Line = "b1";
        public long SimMs;
        public long Seq;
        public long PoseSeq;
        public Vector3 Feet;
        public float BodyYawDeg;
        public float HeadYawDeg;
        public float HeadPitchDeg;

        public string ToJson()
        {
            var sb = new StringBuilder(256);
            sb.Append('{');
            sb.Append("\"v\":").Append(JsonOut.Int(V)).Append(',');
            sb.Append("\"kind\":").Append(JsonOut.Str(Kind)).Append(',');
            sb.Append("\"world\":").Append(JsonOut.Str(World)).Append(',');
            sb.Append("\"line\":").Append(JsonOut.Str(Line)).Append(',');
            sb.Append("\"sim_ms\":").Append(JsonOut.Int(SimMs)).Append(',');
            sb.Append("\"seq\":").Append(JsonOut.Int(Seq)).Append(',');
            sb.Append("\"pose_seq\":").Append(JsonOut.Int(PoseSeq)).Append(',');
            sb.Append("\"feet\":{\"x\":").Append(JsonOut.Num(Feet.x))
              .Append(",\"y\":").Append(JsonOut.Num(Feet.y))
              .Append(",\"z\":").Append(JsonOut.Num(Feet.z)).Append("},");
            sb.Append("\"body_yaw_deg\":").Append(JsonOut.Num(BodyYawDeg)).Append(',');
            sb.Append("\"head_yaw_deg\":").Append(JsonOut.Num(HeadYawDeg)).Append(',');
            sb.Append("\"head_pitch_deg\":").Append(JsonOut.Num(HeadPitchDeg));
            sb.Append('}');
            return sb.ToString();
        }

        public static bool TryParse(string json, out PoseCheckpoint cp, out string error)
        {
            cp = null;
            error = null;
            JsonValue root;
            ContractError perr;
            if (!StrictJson.TryParse(json, out root, out perr)) { error = perr.ToString(); return false; }
            var o = root as JsonObject;
            if (o == null) { error = "root must be an object"; return false; }

            var allowed = new[] { "v", "kind", "world", "line", "sim_ms", "seq", "pose_seq", "feet", "body_yaw_deg", "head_yaw_deg", "head_pitch_deg" };
            foreach (string key in o.Keys)
            {
                if (Array.IndexOf(allowed, key) < 0) { error = "unknown field " + key; return false; }
            }

            var c = new PoseCheckpoint();
            if (!ReadLong(o, "v", out var v) || v != 1) { error = "bad checkpoint version"; return false; }
            string kind, world, line;
            if (!ReadString(o, "kind", out kind) || kind != "pose_checkpoint") { error = "bad checkpoint kind"; return false; }
            if (!ReadString(o, "world", out world)) { error = "missing world"; return false; }
            if (!ReadString(o, "line", out line)) { error = "missing line"; return false; }
            if (!Alpha.Contract.MessageParser.IsValidId(world) || !Alpha.Contract.MessageParser.IsValidId(line)) { error = "bad world or line id"; return false; }
            if (!ReadLong(o, "sim_ms", out var simMs) || simMs < 0) { error = "bad sim_ms"; return false; }
            if (!ReadLong(o, "seq", out var seq) || seq < 0) { error = "bad seq"; return false; }
            if (!ReadLong(o, "pose_seq", out var poseSeq) || poseSeq < 0) { error = "bad pose_seq"; return false; }
            if (!ReadDouble(o, "body_yaw_deg", out var bodyYaw)) { error = "bad body_yaw_deg"; return false; }
            if (!ReadDouble(o, "head_yaw_deg", out var headYaw)) { error = "bad head_yaw_deg"; return false; }
            if (!ReadDouble(o, "head_pitch_deg", out var headPitch)) { error = "bad head_pitch_deg"; return false; }

            JsonValue feetVal;
            if (!o.TryGet("feet", out feetVal) || !(feetVal is JsonObject feetObj)) { error = "bad feet"; return false; }
            double fx, fy, fz;
            if (!ReadDouble(feetObj, "x", out fx) || !ReadDouble(feetObj, "y", out fy) || !ReadDouble(feetObj, "z", out fz)) { error = "bad feet values"; return false; }

            c.World = world;
            c.Line = line;
            c.SimMs = simMs;
            c.Seq = seq;
            c.PoseSeq = poseSeq;
            c.Feet = new Vector3((float)fx, (float)fy, (float)fz);
            c.BodyYawDeg = (float)bodyYaw;
            c.HeadYawDeg = (float)headYaw;
            c.HeadPitchDeg = (float)headPitch;
            cp = c;
            return true;
        }

        private static bool ReadString(JsonObject o, string key, out string value)
        {
            value = null;
            JsonValue v;
            if (!o.TryGet(key, out v)) return false;
            var s = v as JsonString;
            if (s == null) return false;
            value = s.Value;
            return true;
        }

        private static bool ReadLong(JsonObject o, string key, out long value)
        {
            value = 0;
            JsonValue v;
            if (!o.TryGet(key, out v)) return false;
            var n = v as JsonNumber;
            if (n == null || !n.IsInteger) return false;
            if (!long.TryParse(n.Raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value)) return false;
            return true;
        }

        private static bool ReadDouble(JsonObject o, string key, out double value)
        {
            value = 0;
            JsonValue v;
            if (!o.TryGet(key, out v)) return false;
            var n = v as JsonNumber;
            if (n == null || double.IsNaN(n.Value) || double.IsInfinity(n.Value)) return false;
            if (Math.Abs(n.Value) > 1e6) return false; // would overflow or lose all meaning as float
            value = n.Value;
            return true;
        }
    }
}
