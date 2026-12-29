using UnityEngine;
using UnityEngine.InputSystem;

namespace Alpha.Runtime
{
    /// <summary>
    /// Observer-only status HUD (IMGUI on the screen). The eye camera renders into a private
    /// RenderTexture, so nothing drawn here can ever appear in the POV. Shows build, state,
    /// simulation time and sequences so start/pause/stop are visible at a glance.
    /// </summary>
    public sealed class ObserverHud : MonoBehaviour
    {
        public WorldController World;
        public ObserverCameraController Observer;
        public TestDriver Driver;
        public WorldLink Link;
        public bool Visible = true;

        public string StatusLine()
        {
            if (World == null) return "Kakapo — kein Welt-Controller";
            string state;
            if (World.Running) state = "LÄUFT";
            else if (World.Paused) state = "PAUSIERT";
            else if (World.Stopped) state = "GESTOPPT";
            else state = "BEREIT (P = Start)";
            float seconds = World.Clock.SimMs / 1000f;
            long poseSeq = World.Rig != null ? World.Rig.PoseSeq : 0;
            return "Kakapo " + BuildStamp.Version + " · Welt " + (Link != null ? Link.Revision : "lokal") + " · " + state + " · sim " + seconds.ToString("0.00") +
                   " s · seq " + World.WorldSeq + " · pose " + poseSeq;
        }

        public string HelpLine()
        {
            return "Build " + BuildStamp.Summary() + " · WASD = Laufen · Shift = Sprint · Maus = Umsehen · Esc = Maus lösen · " +
                   "P = Start/Pause · T = Testtreiber · F3 = Pfad · F1 = HUD";
        }

        public string DriverLine()
        {
            if (Driver == null) return "TESTTREIBER (T): nicht verdrahtet";
            if (!Driver.Enabled) return "TESTTREIBER (T): aus";
            string what = string.IsNullOrEmpty(Driver.CurrentLabel) ? "wartet …" : Driver.CurrentLabel;
            return "TESTTREIBER (T): AN · " + what;
        }

        public string LinkLine()
        {
            if (Link == null || !Link.Active) return "LINK: aus";
            switch (Link.State)
            {
                case WorldLink.LinkState.Ready:
                    return "LINK: verbunden · seq " + (Link.Gate != null ? Link.Gate.LastSeq : -1) +
                           " · ops " + Link.AcceptedOps + "/" + Link.CompletedOps + "/" + Link.AckedOps +
                           " · Vorschläge Dienst " + Link.ServiceProposals + " / T " + Link.SyntheticProposals +
                           " · zuletzt: " + Link.LastProposalSource;
                case WorldLink.LinkState.Blocked:
                    return "LINK: GESPERRT – " + Link.LastError;
                case WorldLink.LinkState.LinkLost:
                    return "LINK: Verbindung weg – Simulation steht";
                case WorldLink.LinkState.Handshaking:
                    return "LINK: verbinde …";
                default:
                    return "LINK: kein Dienst (" + Link.LastStatus + ")";
            }
        }

        private void Update()
        {
            var kb = Keyboard.current;
            if (kb != null && kb.f1Key.wasPressedThisFrame) Visible = !Visible;
        }

        private void OnGUI()
        {
            if (!Visible) return;
            var style = new GUIStyle(GUI.skin.label) { fontSize = 16 };
            style.normal.textColor = Color.white;
            GUI.Label(new Rect(16f, 12f, 1600f, 24f), StatusLine(), style);
            style.fontSize = 12;
            style.normal.textColor = new Color(0.86f, 0.86f, 0.86f);
            GUI.Label(new Rect(16f, 36f, 1600f, 20f), HelpLine(), style);
            style.normal.textColor = Driver != null && Driver.Enabled ? new Color(1f, 0.85f, 0.2f) : new Color(0.7f, 0.7f, 0.7f);
            GUI.Label(new Rect(16f, 56f, 1600f, 20f), DriverLine(), style);
            style.normal.textColor = new Color(0.65f, 0.9f, 1f);
            GUI.Label(new Rect(16f, 76f, 1600f, 20f), LinkLine(), style);
        }
    }
}
