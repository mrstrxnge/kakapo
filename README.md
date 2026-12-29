# Kakapo — Alpha 0.0.1

Neues Unity-Projekt nach `docs/UNITY_ALPHA_HANDOFF.md` (Vorgänger: BlenderMind, Commit `6ddc3477`).
Clean-Room: keine alten Python-Module, Karten, Profile, Prompts oder Assets übernommen.
Repo: https://github.com/mrstrxnge/kakapo

## Stand

- Editor fixiert: **Unity 6000.7.1f1** (Revision `d6f3d73be958`, LTS, 2026-12-17)
- Renderpipeline: **Built-in** (kein URP/HDRP), Farbe: Gamma (`m_ActiveColorSpace: 0`)
- Pakete: `com.unity.test-framework` (1.9.0 aufgelöst), `com.unity.ai.navigation 2.0.17`
- Plattform: macOS Standalone (arm64), Editor PlayMode-Tests mit Metal
- `Alpha.Contract` (engine-frei): Vertrag v1, striktes JSON, Gate-Zustandsmaschine
- `Alpha.Runtime` (Unity): kleiner Raum, Körper, Augenbild, Beobachter, Pause/Stop, Checkpoint, Pfad
- `service/` (Python, stdlib): Lebensdienst-Kern — Vertrag v1 gegen die Fixtures, `LifeJournal` (Zeitkonto, Reconcile, atomare Ablage, Einzelschreiber)

Neu: [Phase C1 – erste physische Weltinteraktion](docs/PHASE_C_INTERACTION.md) (Weltrevision r2). Die statische Referenz r1 bleibt erhalten.

Optional: [C2 – Wahrnehmung und selbst erlernte Skills](docs/EXPERIENTIAL_LEARNING_PLAN.md). Das Lernmodul läuft separat vom Core; standardmäßig bleibt die synthetische Test-Policy unverändert.

Phasenstand, Abnahmematrix und offene Punkte: `docs/ALPHA_STATE.md`.
Entscheidungen und Vertragsdetails: `docs/DECISIONS.md`.

## Tests und Werkzeuge

```
tools/run_editmode_tests.sh   # Vertrag/Fixtures/Gate, headless (67 Tests)
tools/run_playmode_tests.sh   # Raum/Physik/Rendering im Editor (mindestens 36 Tests)
tools/build_scene.sh          # Assets/Alpha/Scenes/SmallRoom.unity neu erzeugen
tools/build_player.sh         # out/player/Kakapo.app mit Build-Stamp
cd service && python3 -m unittest discover -s tests -v   # Lebensdienst-Kern (mindestens 115 Tests)
```
