using Alpha.Contract;
using UnityEngine;

namespace Alpha.Runtime
{
    /// <summary>Build stamp embedded as Resources/BuildStamp.txt before a player build (no git needed at runtime).</summary>
    public static class BuildStamp
    {
        public const string ExpectedVersion = "0.0.1";
        public static string Version = "0.0.1";
        public static string Git = "dev";
        public static bool Dirty = true;
        public static string BuiltUtc = "unknown";
        public static bool Found;

        private static bool _loaded;

        public static void Load()
        {
            if (_loaded) return;
            _loaded = true;
            var asset = Resources.Load<TextAsset>("BuildStamp");
            if (asset == null) return;
            JsonValue root;
            ContractError err;
            if (!StrictJson.TryParse(asset.text, out root, out err)) return;
            var o = root as JsonObject;
            if (o == null) return;
            JsonValue v;
            if (o.TryGet("version", out v) && v is JsonString vs) Version = vs.Value;
            if (o.TryGet("git", out v) && v is JsonString gs) Git = gs.Value;
            if (o.TryGet("dirty", out v) && v is JsonBool db) Dirty = db.Value;
            if (o.TryGet("built_utc", out v) && v is JsonString bs) BuiltUtc = bs.Value;
            Found = true;
        }

        public static string Summary()
        {
            Load();
            return "Alpha " + Version + " · git " + Git + (Dirty ? "+dirty" : "") + " · " + BuiltUtc +
                   (Found ? string.Empty : " (unbuilt editor default)");
        }
    }
}
