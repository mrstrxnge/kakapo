# Handoff — Kakapo Alpha 0.0.1 (Stand 2026-12-28)

Ziel: Clean-Room-Neubau eines autonomen Agenten in Unity nach `docs/UNITY_ALPHA_HANDOFF.md`
(Vorgänger BlenderMind, `6ddc3477`). A + B umgesetzt, D-Kern (Python) umgesetzt; C, D-Verdrahtung, E, F offen.

## Jetzt
- Repo: https://github.com/mrstrxnge/kakapo · `main` (dieses Doc ist der jüngste Commit).
- Arbeitsort: `~/Developer/kakapo` (nicht iCloud). Arbeitsbaum sauber.
- Verifiziert zuletzt: EditMode **50/50**, PlayMode **18/18** (Editor + Metal), Service **48/48** (unittest, 0,5 s).
- Härtung nach unabhängiger Fundament-Abnahme (28.12.2026): **P0-1…P0-6 umgesetzt** (C# + Python, Tests oben).
  Player `out/player/Kakapo.app` ist mit Stamp `54fd026` (dirty=false) neu gebaut und läuft.
- Beobachter ist ein Erste-Person-Läufer (Input System 6.7 Projekt-Actions Move/Look/Sprint, CharacterController, Shift = Sprint),
  HUD oben links: „Kakapo 0.0.1 · BEREIT/LÄUFT/PAUSIERT · sim … s · seq … · pose …" + Build-Stamp. App-Start geprüft, Log ohne Fehler.
  GUI-Bedienung im Player (WASD/Maus/Shift/P) noch nicht abgenommen.
- Alle Angaben waren beim Schreiben wahr und sind vor erneutem Handeln zu prüfen.

## Architektur (Loop)
```
Editor/Szene → Unity (Welt, Körper, Sensoren) → WorldGate/Weltjournal ──(Phase D: Transport)── Lebensdienst (Python) ↔ Modelladapter (Phase E)
               Beobachter ← separate Kamera + Diagnose
```
- `Assets/Alpha/Contract` (engine-frei): `StrictJson.cs`, `Messages.cs` (Vertrag v1), `WorldGate.cs` (Zustandsmaschine, Journal in-memory).
- `Assets/Alpha/Runtime`: `SimClock.cs` (+PoseSample), `BodyRig.cs`, `BodyController.cs`, `EyeSensor.cs` (+CaptureUtil), `PoseCheckpoint.cs`, `WorldController.cs`, `PathTrail.cs`, `ObserverCameraController.cs`, `SmallRoom.cs` (Factory), `BuildStamp.cs`.
- `Assets/Alpha/Editor`: `AlphaCommands.cs` (Szene aus Factory), `BuildTools.cs` (Stamp + macOS-Player).
- `Assets/Alpha/Scenes/SmallRoom.unity` (aus Factory erzeugt), Tests in `Assets/Alpha/Tests/{EditMode,PlayMode}`.
- `service/alpha_life/` (Python 3.13 stdlib): `strict_json.py`, `contract.py`, `journal.py` (`LifeJournal`).
- `docs/contract/`: 13 valide + 33 invalide Fixtures (`manifest.json`) = gemeinsamer Vertragstest C#/Python.
- `docs/DECISIONS.md` (Entscheidungen, Vertrag, Grenzen), `docs/ALPHA_STATE.md` (Phasen, T01–T25-Matrix), `docs/UNITY_ALPHA_HANDOFF.md` (Spezifikation).

## Befehle
```
tools/run_editmode_tests.sh     # 40 Tests, headless (~40 s)
tools/run_playmode_tests.sh     # 11 Tests, Editor + Metal (~1–2 min)
tools/build_scene.sh            # SmallRoom.unity neu erzeugen (nur bei Szenenänderung; macht Git dirty)
tools/build_player.sh           # out/player/Kakapo.app + BuildStamp.txt (vorher committen → Stamp dirty=false)
cd service && python3 -m unittest discover -s tests -v   # 35 Tests
export PATH="$HOME/.unity/bin:$PATH"                    # Unity CLI 1.0.1 (~/.unity/bin/unity)
```
Offizielle Unity-Skills (Unity-Technologies/skills, Unity Companion License) liegen unter `~/.hermes/skills/unity/`.

## Verifizierte Ergebnisse
- **Review-Härtung** (28.12.2026): P0-1 zentrale Gate-Sperre (`GateState.Locked`), P0-2 kein Wiederaufnehmen
  unfertiger Aufträge (`ConfirmReconciled` verweigert bis `CompleteOperation`), `ServicePaused` beachtet,
  P0-3 terminaler Python-Schreiber + Registry, P0-4 ein Endergebnis je op + Start-Tick `seq 0` (0→0 ms),
  P0-5 ACK nur für `result`, Lost-ACK-Replay auch bei späteren Ticks, P0-6 unveränderliche Ablage/Klone;
  P1: Checkpoint atomar/validiert, Readback-Lifecycle, Physik-Pause (`simulationMode=Script`),
  Abschluss-Pose, Gate-Validierung ausgehender Nachrichten. Details: `docs/DECISIONS.md` Abschnitt „Härtung".
- **A**: Vertrag v1 + Fixtures + Gate; 50/50 EditMode.
- **B**: 16/16 PlayMode — u. a. POV nach 90°-Drehung ≠ Beobachterbild; Stop bei 0,4 m eines 2,0-m-Auftrags → Checkpoint enthält nur Pose/Zeit/Seq (kein Ziel), Restore stellt Pose/`pose_seq`/Uhr/`world_seq` wieder her; Debug-Marker 0 Pixel im POV, > 10 im Beobachterbild; async/sync-Readback bytegleich; dünne Wand blockiert (`aborted`, `blocked`); Pause friert Zeit/Pose/Bild und dynamische Kisten; CancelPending verwirft laufende Aufnahmen; Checkpoint-Backup/Fremdbindung/yaw-Augenpose.
- **Player**: `BUILD_RESULT Succeeded errors=0`, Bundle `com.mrstrxnge.Kakapo`, Version 0.0.1, Stamp `54fd026` (dirty=false). GUI-Bedienung im Player noch nicht abgenommen.
- **Service**: 48/48 (Vertrag inkl. aller Fixtures; Journal: Lücke/Duplikat/Konflikt/Zeitkonto 200 ms/Reconcile/atomare Ablage/Corruption/flock+Registry/terminale Schließung/op-Ende/Start-Tick/Immutable/Lost-ACK).

## Entscheidungen (nicht neu verhandeln)
- Unity **6000.7.1f1** (LTS, `d6f3d73be958`), Built-in-RP, Gamma, Legacy Input, `test-framework` 1.9.0, `ai.navigation` 2.0.17.
- Produktname **Kakapo**, Bundle `com.mrstrxnge.Kakapo`, Repo `mrstrxnge/kakapo`, Arbeitsort `~/Developer/kakapo`.
- Vertrag: zusätzlich `progress` und `tick`; Start-Tick `seq 0`; `observe.seq` = letzte gesicherte Seq; Aktionen relativ (`schauen` ±60/±30, `drehen` 0,5..180, `gehen` 0,05..2,0, `interagieren` ohne Felder); Frist lokal; `generation` +1 bei Pause/Resume/Stop; op nie wiederverwendbar; Konflikt sperrt bis neuer Handshake.
- Körper: CC 1,70/0,30 (Mitte 0,85, skin 0,02), Auge 1,60/0,08, Kopfgrenzen ±70°/±45°; Glance/Turn 90°/s, Go 0,8 m/s; Blockade < 25 % des Schritts × 3.
- Uhr: Step 20 ms; Tick alle 5 Schritte; Pause = eigenes Flag (nicht `timeScale`); Checkpoint ohne Ziel.
- `EyeSensor`: 448×336, async primär (RGBA kommt ohne Flip wie `ReadPixels`), sync Fallback, max 2 pending / 4 ready; Auge sieht nur Layer 0, Body=8, ObserverDebug=9.
- Lebensdienst: Bindung (profile, world, revision, line); Zeit nur aus bestätigten Intervallen; flock-Einzelschreiber; Korruption → letzter intakter Stand + Sperre, nie stiller Reset.
- Build-Stamp vor Build aus `git status`/`rev-parse`; Szene nie im Player-Build neu erzeugen.
- Subagenten erlaubt; deren Ergebnis-Turns blockieren `git push` (unattended) → lokal committen, Push im User-Turn.

## Offene Fäden / nächster Schritt
1. **H3 (P0-7)**: minimaler End-to-End-Durchstich Unity ↔ Python über einen simplen lokalen Transport:
   `WorldGate` in `WorldController` verdrahten (Start-Tick, Fenster → `BodyCommand`, `progress`/`result`,
   ACK, Pause/Resume/Stop), Weltjournal/op-Reservierung persistent (vor Motorstart op sichern), erst dann senden;
   Kill/Restart an definierten Grenzen, verlorene ACKs, falsche Bindung, veraltete Vorschläge einspeisen.
2. **P1-5/P1-6 (Python)**: Profilidentität gegen Journal binden; Commit-Punkt/Snapshot-Fehlerfälle (evtl. sqlite3).
3. **P2-Hygiene**: explizite Welt-Layer (Default-only-EyeMask blendet User-Layer aus), Builder nur Testszene,
   CI-Exit/Skip/Kommazahl-Prüfung, Modul-Docstrings „BlenderMind" bereinigen.
4. GUI-Starttest im Player: WASD laufen, Maus umsehen, Shift sprinten, P = Simulation starten (HUD zeigt LÄUFT + sim-Zeit).
5. Danach erst **Phase C**: Gegenstand beweglich/fest (sichtgleich), generische Interaktion, Tragen/Ablage; T06/T07.
   Dann E (Modelladapter/Chat/Kontextbudget) und F (Abnahme, H4: frischer Checkout, alle Tests, 20-min-Lauf).

## Skills
`unity-cli-project` (+ `references/blendermind-alpha.md`), `unity-cli`, `unity-pipeline`, `fix-3d-physics-collisions`, `light-scene`, `initialize-ai-navigation`, `create-ui`, `new-unity-project`; für neue Features `superpowers:brainstorming`/`test-driven-development`.
