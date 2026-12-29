using UnityEngine;
using UnityEngine.InputSystem;
using Alpha.Contract;

namespace Alpha.Runtime
{
    /// <summary>
    /// Explicitly marked synthetic proposal source (handoff chapter 14 step 2). It NEVER touches the
    /// body motor or the outcome queue: it only hands clearly synthetic actions to WorldLink, which
    /// passes them through the same gate path as proposals from the service/model adapter (durable
    /// accept reservation -> motor -> measured pose -> durable result -> service -> ACK).
    /// T toggles it; it is only allowed in the isolated test mode (own test profile), and T off,
    /// pause, stop or a link loss leave no pending action behind (the link voids/unfinished handling).
    /// </summary>
    public sealed class TestDriver : MonoBehaviour
    {
        public WorldLink Link;
        public bool Enabled { get; private set; }
        public string CurrentLabel { get; private set; } = "";
        public int Injected { get; private set; }

        private static readonly ActionSpec[] Script =
        {
            new ActionSpec { Kind = "drehen", Degrees = 90 },
            new ActionSpec { Kind = "gehen", DistanceM = 0.4 },
            new ActionSpec { Kind = "drehen", Degrees = 180 },
            new ActionSpec { Kind = "gehen", DistanceM = 0.4 },
            new ActionSpec { Kind = "drehen", Degrees = 90 },
        };

        private int _index;

        private void Update()
        {
            var kb = Keyboard.current;
            if (kb != null && kb.tKey.wasPressedThisFrame) SetEnabled(!Enabled);
            if (!Enabled || Link == null) return;
            if (!Link.AllowSynthetic || Link.State != WorldLink.LinkState.Ready) return;
            if (Link.Gate == null || Link.Gate.State != GateState.AwaitingChoice) return;

            ActionSpec action = Script[_index];
            string error;
            if (Link.InjectSyntheticAction(action, out error))
            {
                Injected++;
                CurrentLabel = "SYNTHETISCH · " + Describe(action);
                _index = (_index + 1) % Script.Length;
            }
        }

        public void SetEnabled(bool enabled)
        {
            bool was = Enabled;
            Enabled = enabled;
            if (!enabled)
            {
                CurrentLabel = "";
                string note;
                if (was && Link != null) Link.CancelSyntheticOp(out note); // pending synthetic op is aborted measured
            }
        }

        private static string Describe(ActionSpec action)
        {
            switch (action.Kind)
            {
                case "drehen": return "drehen " + action.Degrees.ToString("0.#") + "°";
                case "gehen": return "gehen " + action.DistanceM.ToString("0.##") + " m";
                case "schauen": return "schauen";
                case "interagieren": return "interagieren";
                default: return action.Kind;
            }
        }
    }
}
