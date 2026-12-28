using UnityEngine;
using UnityEngine.InputSystem;

namespace Alpha.Runtime
{
    /// <summary>
    /// Explicitly marked test driver (handoff chapter 14 step 2: "Mechanik zuerst — ein ausdrücklich
    /// markierter Testtreiber liefert kontrollierte Vorschläge"). While the simulation runs it
    /// executes a fixed script of ordinary BodyCommands (turn 90°, go 0.4 m, turn 180°, go 0.4 m,
    /// turn 90° — one loop returns to the start pose) so the body mechanics are visibly testable
    /// without any model. T toggles it. It never moves the rig itself and never touches the clock.
    /// </summary>
    public sealed class TestDriver : MonoBehaviour
    {
        public WorldController World;
        public BodyController Body;

        public bool Enabled { get; private set; }
        public string CurrentLabel { get; private set; } = "";

        private static readonly BodyCommand[] Script =
        {
            BodyCommand.Turn(90f),
            BodyCommand.Go(0.4f),
            BodyCommand.Turn(180f),
            BodyCommand.Go(0.4f),
            BodyCommand.Turn(90f),
        };

        private int _index;
        private bool _running;

        private void Update()
        {
            var kb = Keyboard.current;
            if (kb != null && kb.tKey.wasPressedThisFrame)
            {
                SetEnabled(!Enabled);
            }
            if (!Enabled || World == null || Body == null) return;

            if (!World.Running)
            {
                // Paused/stopped: the current BodyCommand stays as it is; nothing new starts.
                return;
            }

            CommandOutcome outcome;
            if (Body.TryTakeOutcome(out outcome))
            {
                _running = false;
                _index = (_index + 1) % Script.Length;
            }
            if (_running || Body.HasActiveCommand) return;
            string error;
            BodyCommand command = Script[_index];
            if (Body.TryStart(command, out error))
            {
                _running = true;
                CurrentLabel = Describe(command);
            }
        }

        public void SetEnabled(bool enabled)
        {
            Enabled = enabled;
            if (!enabled) CurrentLabel = "";
        }

        private static string Describe(BodyCommand command)
        {
            switch (command.Kind)
            {
                case BodyCommandKind.Turn: return "drehen " + command.Degrees.ToString("0.#") + "°";
                case BodyCommandKind.Go: return "gehen " + command.DistanceM.ToString("0.##") + " m";
                case BodyCommandKind.Glance: return "schauen";
                case BodyCommandKind.Interact: return "interagieren";
                default: return command.Kind.ToString();
            }
        }
    }
}
