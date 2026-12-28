# Handoff — Kakapo Alpha 0.0.1 (Stand 2026-12-29)

Ziel: Clean-Room-Neubau eines autonomen Agenten in Unity nach `docs/UNITY_ALPHA_HANDOFF.md`
(Vorgänger BlenderMind `6ddc3477`). **Dieser Chat startete mit genau diesem Dokument**; unten steht,
was davon umgesetzt ist. Kurzstand: **A + B umgesetzt, D-Kern (Python) gehärtet umgesetzt;
C, D-Verdrahtung, E, F offen.**

## Jetzt
- Repo: https://github.com/mrstrxnge/kakapo · `main` (dieser Commit ist der jüngste). Arbeitsbaum sauber.
- Arbeitsort: `~/Developer/kakapo` (nicht iCloud).
- Verifiziert zuletzt: EditMode **57/57**, PlayMode **22/22** (Editor + Metal), Service **77/77** (Pflicht-Minima in den Skripten).
- Player `out/player/Kakapo.app`: Stamp `2a2b781`, dirty=false, 75 MB, Bundle `com.mrstrxnge.Kakapo` 0.0.1
  — gebaut, gestartet (open -g), Log ohne Fehler. Bedienung: WASD/Maus/Shift/P (Simulation), **T = Testtreiber**
  (festes Skript: drehen 90° → gehen 0,4 m → drehen 180° → gehen 0,4 m → drehen 90°, nur bei laufender Sim), F3 Pfad,
  F1 HUD. HUD: Zeile 1 Status/sim/seq/pose · Zeile 2 Build-Stamp + Tasten · Zeile 3 TESTTREIBER (gelb wenn AN).
- Alle Angaben waren beim Schreiben wahr und sind vor erneutem Handeln zu prüfen.

## Auftrag aus UNITY_ALPHA_HANDOFF.md → was umgesetzt ist

| Punkt im Eröffnungsdokument | Stand | Beleg |
| --- | --- | --- |
| Kap. 1 · Eine Welt in Unity, Agent + Beobachter in derselben Szene, getrennte Kameras | umgesetzt | `SmallRoom.Build()` → `Assets/Alpha/Scenes/SmallRoom.unity` (Editor-Menü `Alpha/Build Small Room Scene`); `EyeCamera` + `ObserverCamera`; `Turn90_…PovDiffersFromObserverView`, `ObserverMovement_DoesNotChangePov_OrSimulation` |
| Kap. 1 · Kontinuität ohne vorgegebene Identität (Profil ohne Name/Geschlecht, stabiler technischer Schlüssel) | teilweise | Python `LifeJournal`: frisches Profil nur mit undurchsichtigem `profile_key`, Bindung `(profile, world, revision, line)`; Selbstbezeichnung T22 offen |
| Kap. 1 · „Erst Raum, Körper, Bild, Gegenstand, Pause und Neustart" | teilweise | Raum/Körper/Bild/Pause/Checkpoint-Neustart ✓; Gegenstand bisher nur statischer Kubus auf dem Tisch (Phase C) |
| Kap. 3–4 Entscheidungen/Zuständigkeiten (engine-freier Vertrag, Dienst ohne Unity-Zugriff) | umgesetzt | `Assets/Alpha/Contract` ohne UnityEngine-Bezug; `service/alpha_life` nur Python-stdlib |
| Kap. 5 Weltbau (Mensch baut im Editor, eine Szene, Revision) | teilweise | Szenen-Factory + Editor-Menü; Prefab mit Inspector-Eigenschaft (beweglich/fest) offen (C) |
| Kap. 6 Körper/Kamera/Messung (gemessene Teilbewegung, Augenpose, Kollision) | umgesetzt | `BodyController` (CharacterController; `Achieved` gemessen; `aborted`/`blocked`/`no_effect`; Blockade < 25 % × 3), `BodyRig.Measure`, `EyeSensor` 448×336; Gefälle/zweite Etage/NavMesh offen |
| Kap. 7 Welche Entscheidungen offenstehen; Gegenstand als erste Weltfolge | offen | Phase C (T06/T07) |
| Kap. 8 Uhren/Pause/Unterbrechung | teilweise | `SimClock` 20 ms-Step, Tick alle 5 Schritte, `WorldGate` Pause/Resume/Stop/Reconciling; Modellanfrage/Zeitbudget offen (E) |
| Kap. 9 Vertrag (Kanalgrenzen, Zustandsautomat, Wiederverbindung) | umgesetzt (C#) / teilweise (Python) | `StrictJson.cs`, `Messages.cs`, `WorldGate.cs`; 13 valide + 33 invalide Fixtures (`docs/contract/`); `service/alpha_life/contract.py` 15 Tests; Transport fehlt (H3) |
| Kap. 10 Dauerhafter Zustand (ein Schreiber je Bereich, Absturzgrenzen) | teilweise | `journal.py`: `flock` + In-Prozess-Registry, atomares Schreiben + `.bak`, Korruption → letzter intakter Stand + Sperre; Weltjournal im Gate nur in-memory, Commit-Punkt (P1-6) offen |
| Kap. 11–12 Gedächtnis, Modellkommunikation, Kontextbudget | offen | Phasen D-Rest/E |
| Kap. 13 Was der Mensch sehen/prüfen muss | teilweise | `ObserverHud` (Status BEREIT/LÄUFT/PAUSIERT/GESTOPPT, sim/seq/pose, Build-Stamp, Tastenhilfe, F1); Beobachter = Erste-Person-Läufer (Input System 6.7, CharacterController, WASD 3 m/s, Shift 6 m/s, Mausblick, Kollision/Respawn); F3-Pfad; Chat/Modellkontext/Diagnosezähler offen |
| Kap. 14 Erster vollständiger Versuch (Kontrollszene, Mechanik, Täuschung ausschließen, freier Lauf, Folgeversuch) | teilweise | Kontrollszene ✓; Täuschung ausschließen: Debug-Marker 0 Pixel im POV / > 10 im Beobachterbild, POV ≠ Beobachterbild ✓; Mechanik-Testtreiber erst mit C; freier Lauf/Modell (E) fehlt |
| Kap. 15 **Phase A · Vertrag und Projekt** | umgesetzt | s. „Verifizierte Ergebnisse A" |
| Kap. 15 **Phase B · Bewegung und Bilder** | umgesetzt | s. „Verifizierte Ergebnisse B" |
| Kap. 15 **Phase C · Reale Folge** | offen | — |
| Kap. 15 **Phase D · Lebensdienst und Persistenz** | teilweise | Python-Kern + Härtung ✓; Gate↔Dienst-Verdrahtung, Transport, Unity-Weltjournal offen |
| Kap. 15 **Phase E · Freie Modellentscheidung** | offen | — |
| Kap. 15 **Phase F · Alpha-Abnahme** | offen | Player baut/startet; Kontrollvarianten, Messbericht, Freigabe fehlen |
| Kap. 15 Erster Arbeitsauftrag: (1) Bild nach Drehung ≠ Beobachteransicht, (2) Stopp mitten im Weg → erreichte Pose ohne Ziel im temporären Checkpoint | umgesetzt | `Turn90_…PovDiffersFromObserverView_PoseAndImageBound`; `Stop_MidWalk_SavesReachedPoseNoGoal_Restore…` |

### Abnahme-Matrix Kap. 16 (Kurzstand; Details `docs/ALPHA_STATE.md`)
- **teilweise**: T01 (Python-Einzelschreiber; doppelte Öffnung in Unity offen) · T02 (Drehung; Gefälle/negative
  Koordinaten/Kamera während Bewegung offen) · T03 (Debug-Marker/POV/Wirkungslosigkeit/HUD; Chat offen) ·
  T04 (dünne Wand, gemessene Teilstrecke, Folgeauftrag; versetzter Collider/Teilpfad offen) · T08 (Pause im
  Schritt, kein Weiterlaufen, Stop/Resume über Gate) · T09 (Ergebnis-/ACK-Verlust, Reconcile-Replay, altes ACK
  ungültig) · T10 (Duplikat/Konflikt; echter Prozessabsturz mit Persistenz offen) · T12 (Sitzung/Generation/
  base_seq/Frame/Pose/Frist/JSON) · T15 (Gate friert bei Trennung) · T18 (atomare Ablage/Korruption/Sperre) ·
  T19 (Bildpuffer-Zähler) · T23 (Bindungskonflikt sperrt, Sequenz über Neustart) · T24 (18.200→18.400 ms =
  genau 200 ms; Übertragung an Unity offen) · T25 (Duplikat = nur Status, Konflikt/Lücke sperren).
- **offen**: T05, T06, T07, T11, T13, T14, T16, T17, T20, T22; T21 (Hardware, später).

## Zusätzlich in diesem Chat umgesetzt (Review „unabhängige Fundament-Abnahme" 28.12.2026 + Wünsche)
- **P0-1…P0-6 umgesetzt (C# + Python)**: zentrale Gate-Sperre `GateState.Locked` (Fenster/Vorschläge/Ticks/
  Progress gesperrt; nur `CompleteOperation`, ACK, Pause/Stop, Disconnect + frischer Handshake); `ConfirmReconciled`
  verweigert unfertige angenommene Aufträge, bis `CompleteOperation("aborted", …)` sie abschließt; `ServicePaused`
  → `Paused`; Start-Tick `seq 0`, 0→0 ms; ACK nur für `result` + Lost-ACK-Replay; tiefe Klone/unveränderliche
  Ablage; ausgehende Validierung `ValidateGenerated`; Python-Schreiber terminal + Registry + RLock, ein `result`
  je op, `progress` nur davor. Tests: `HardeningGateTests` (10), Service-Tests (13 neu).
- **P1 (C#) umgesetzt**: Checkpoint atomar (GUID-tmp, fsync, `File.Replace` + `.bak`; Laden prüft world/line,
  seq ≥ 0, pose_seq > 0, Sim-Raster, keinen aktiven Auftrag, Boden-Raycast; Augenpose aus restauriertem Rig inkl.
  Body-Yaw); `EyeSensor`-Lifecycle (harte In-Flight-Grenze 2 → `RejectedBacklog`, `CancelPending()` bei Pause/
  Stop/Disable, RT-Freigabe nur im Callback, `FailedReadbacks` einmal); `Physics.simulationMode = Script`
  (Pause friert auch dynamische Rigidbodies; Fallschutz < −2 m → Pause/`FallDetected`); Abschluss-Pose nach der
  Physik-Messung (`BodyController.AfterMeasure`); CharacterController Pflicht (kein Transform-Fallback);
  `AppendProgress` lehnt `pose_seq < 0` ab.
- **Beobachter + HUD** (Wunsch „ganz normal im Raum stehen, WASD, Maus, Shift-Sprint"): erledigt mit
  Unity-Standardbausteinen statt Eigenbau — `com.unity.inputsystem` 6.7.0 (in Unity 6.7 eingebaut,
  `activeInputHandler: 1`, kein `UnityEngine.Input` mehr), projektweite Actions
  `Assets/InputSystem_Actions.inputactions` (Move/Look/Sprint, `tools/setup_input_actions.sh` entspricht dem
  Menüpunkt „Create and assign a default project-wide Action Asset"), `CharacterController` 1,8 m / Radius 0,3 m,
  Augenhöhe 1,65 m, 3 m/s, Shift 6 m/s, Maus 0,12°/px ±89°, Esc löst Cursor / Linksklick fängt ihn, P Start/Pause,
  F3 Pfad, F1 HUD, Sturz unter −2 m → Respawn. Tests: `Observer_FirstPerson_…`, `Hud_ShowsState_StartPauseStop`.
- **Testtreiber `TestDriver`** (Kap. 14 Schritt 2, ausdrücklich markiert): Taste **T**; führt nur bei laufender
  Simulation ein festes Skript aus gewöhnlichen `BodyCommand`s aus (drehen 90°, gehen 0,4 m, drehen 180°,
  gehen 0,4 m, drehen 90° → ein Loop endet wieder an der Startpose); bewegt nie selbst, ändert nie die Uhr;
  Pause friert alles ein; HUD-Zeile 3 zeigt „TESTTREIBER (T): AN · gehen 0.4 m" (gelb). Deterministisch;
  damit ist ohne Modell sichtbar, dass Körper, Kollision, Pose, Uhr und Journal arbeiten. Test:
  `TestDriver_MovesAgentOnlyWhileRunning`.
- **Offen aus dem Review**: P0-7/H3 (Unity↔Python-Durchstich), P1-5 (Profilidentität gegen Journal binden),
  P1-6 (Journal-Commit-Punkt/Fehlerszenarien), P2-Hygiene (Welt-Layer explizit, Builder nur Testszene,
  CI-Exit/Skip/Kommazahl-Prüfung, Modul-Docstrings „BlenderMind" bereinigen).

## Architektur (Loop)
```
Editor/Szene → Unity (Welt, Körper, Sensoren) → WorldGate/Weltjournal ──(Phase D: Transport)── Lebensdienst (Python) ↔ Modelladapter (Phase E)
               Beobachter (Erste Person, HUD) ← getrennte Kamera + Diagnose
```
- `Assets/Alpha/Contract` (engine-frei): `StrictJson.cs`, `Messages.cs` (Vertrag v1), `WorldGate.cs` (Zustandsmaschine, Journal in-memory).
- `Assets/Alpha/Runtime`: `SimClock.cs` (+PoseSample), `BodyRig.cs`, `BodyController.cs`, `EyeSensor.cs` (+CaptureUtil),
  `PoseCheckpoint.cs`, `WorldController.cs`, `PathTrail.cs`, `ObserverCameraController.cs`, `ObserverHud.cs`, `SmallRoom.cs`, `BuildStamp.cs`.
- `Assets/Alpha/Editor`: `AlphaCommands.cs` (Szene, Input-Actions), `BuildTools.cs` (Stamp + macOS-Player).
- `Assets/InputSystem_Actions.inputactions`, `Assets/Alpha/Scenes/SmallRoom.unity`, Tests `Assets/Alpha/Tests/{EditMode,PlayMode}`.
- `service/alpha_life/` (Python 3.13 stdlib): `strict_json.py`, `contract.py`, `journal.py` (`LifeJournal`); `docs/contract/` = gemeinsame Fixtures.
- `docs/DECISIONS.md` (Entscheidungen, „Härtung", „Beobachter"), `docs/ALPHA_STATE.md` (Phasen, T-Matrix), `docs/UNITY_ALPHA_HANDOFF.md` (Spezifikation).

## Befehle
```
tools/run_editmode_tests.sh     # 57 Tests min (Pflichtprüfung), headless (~40 s)
tools/run_playmode_tests.sh     # 22 Tests min, Editor + Metal (~1–2 min)
tools/run_service_tests.sh      # Python-Tests + Mindestanzahl-Prüfung
tools/build_scene.sh            # SmallRoom.unity neu erzeugen (macht Git dirty)
tools/setup_input_actions.sh    # InputSystem_Actions.inputactions erzeugen/zuweisen (idempotent)
tools/build_player.sh           # out/player/Kakapo.app + BuildStamp.txt (vorher committen → dirty=false)
tools/run_service_tests.sh      # 77 Tests min (unittest + Mindestanzahl-Prüfung)
export PATH="$HOME/.unity/bin:$PATH"                    # Unity CLI 1.0.1
```
Offizielle Unity-Skills (Unity-Technologies/skills, Unity Companion License) liegen unter `~/.hermes/skills/unity/`.

## Verifizierte Ergebnisse
- **A**: Vertrag v1 + Fixtures + Gate; 57/57 EditMode (striktes JSON, Nachrichtenregeln, Sitzung/Generation/op/seq, Frist, ACK/Reconcile, Pause/Stop/Resume, Konflikt-Sperre, Start-Tick, Klone).
- **B**: 22/22 PlayMode — POV nach 90°-Drehung ≠ Beobachterbild; Stop bei 0,4 m eines 2,0-m-Auftrags → Checkpoint enthält nur Pose/Zeit/Seq (kein Ziel), Restore stellt Pose/`pose_seq`/Uhr/`world_seq` wieder her; Debug-Marker 0 Pixel im POV / > 10 im Beobachterbild; async/sync-Readback bytegleich; dünne Wand blockiert (`aborted`, `blocked`); Pause friert Zeit/Pose/Bild/dynamische Kisten; CancelPending verwirft laufende Aufnahmen; Checkpoint-Backup/Fremdbindung/Yaw-Augenpose; Beobachter stehen/laufen/sprinten/kollidieren; HUD-Zustände.
- **B (29.12.)**: Layer/Kollisionsmatrix (Beobachter nur gegen World, authored Layer im POV), Abnahmetest Beobachter kreuzt
  Agentenweg (identischer Lauf), Testtreiber bewegt nur bei laufender Sim (Pause friert).
- **Player**: `BUILD_RESULT Succeeded errors=0`, Bundle `com.mrstrxnge.Kakapo`, 0.0.1, Stamp `2a2b781` (dirty=false); gestartet, Log sauber.
- **Service**: 77/77 (Fixtures 14/34; Journal: Lücke/Duplikat/Konflikt/Zeitkonto/Reconcile/atomare Ablage/Corruption/flock+Registry/
  terminale Schließung/op-Ende/Start-Tick/Immutable/Lost-ACK/`accept`-Reservierung/`profile.id`-Sperre/Append-Snapshot-Crash-Fälle).

## Entscheidungen (nicht neu verhandeln)
- Unity **6000.7.1f1** (LTS), Built-in-RP, Gamma, `test-framework` 1.9.0, `ai.navigation` 2.0.17, **Input System 6.7.0** (eingebaut, `activeInputHandler: 1`).
- Produktname **Kakapo**, Bundle `com.mrstrxnge.Kakapo`, Repo `mrstrxnge/kakapo`, Arbeitsort `~/Developer/kakapo`.
- Vertrag: zusätzlich `progress` und `tick`; Start-Tick `seq 0`; `observe.seq` = letzte gesicherte Seq; Aktionen relativ (`schauen` ±60/±30, `drehen` 0,5..180, `gehen` 0,05..2,0, `interagieren` ohne Felder); Frist lokal; `generation` +1 bei Pause/Resume/Stop; op nie wiederverwendbar; Konflikt sperrt bis neuer Handshake; ACK nur für `result`.
- Körper: CC 1,70/0,30 (Mitte 0,85, skin 0,02), Auge 1,60/0,08, Kopfgrenzen ±70°/±45°; Glance/Turn 90°/s, Go 0,8 m/s; Blockade < 25 % × 3.
- Beobachter: CC 1,8/0,3, Auge 1,65, 3 m/s, Shift ×2, Maus 0,12°/px, Pitch ±89°; liest ausschließlich die projektweiten Input-Actions (Move/Look/Sprint) — kein `UnityEngine.Input`.
- Uhr: Step 20 ms; Tick alle 5 Schritte; Pause = eigenes Flag (nicht `timeScale`); Physik im Script-Modus (`Physics.Simulate` nur in `StepOnce`); Checkpoint ohne Ziel.
- `EyeSensor`: 448×336, async primär, sync Fallback, max 2 in flight (Reject) / 4 ready; Auge sieht nur Layer 0, Body=8, ObserverDebug=9.
- Lebensdienst: Bindung (profile, world, revision, line); Zeit nur aus bestätigten Intervallen; flock + Registry; `close()` terminal; Korruption → letzter intakter Stand + Sperre, nie stiller Reset.
- Build-Stamp vor Build aus `git status`/`rev-parse`; Szene nie im Player-Build neu erzeugen. Lukas' Prinzip: keine Eigenbau-Experimente, zuerst offizielle/fundierte Lösung.
- Subagenten erlaubt; deren Ergebnis-Turns blockieren `git push` (unattended) → lokal committen, Push im User-Turn.

## Auftrag „Fundament finalisieren" (29.12.2026)
Umgesetzt und getestet: `accept`-Reservierung vor Motorstart (Vertrag v1 + Fixtures 14/34), persistentes
Weltjournal (`FileWorldJournal`, fsync-Commit-Punkt, `IWorldJournalSink`), `WorldGate.Restore`
(Crash-Wiederaufbau, offener Auftrag bleibt offen, Lost-ACK-Replay), Storage-Fehler → Sperre ohne
Erfolgsresultat, Layer/Kollisionsmatrix (World 6, Body 8, ObserverDebug 9, Interactable 10, Observer 11;
Beobachter kollidiert nur mit World; EyeMask World|Interactable), Abnahmetest Beobachter kreuzt Agentenweg,
strengere Testskripte (`--min-total`, skipped/missing = Fehler; `run_service_tests.sh` min 77), Python-Teil
(`profile.id`-Identitätsbindung mit Sperre, Commit-Punkt/Schreibfehler-/Crash-Konsistenz, `accept` im Journal;
77/77), sichtbarer Testtreiber (T) im Player. **Offen**: Transport + deterministischer Testdienst + `WorldLink`
(Unity↔Python-Durchstich; Punkt 3 des Auftrags), die Prozessabsturz-/Verbindungs-/Neustart-/20-min-Abnahmefälle
(Punkt 5), Player-Abnahme durch Lukas und der Abschlussbericht (Punkt 6).
Details `docs/ALPHA_STATE.md` Abschnitt „Fundament finalisieren".

## Offene Fäden / nächster Schritt
1. **H3 (P0-7)**: minimaler End-to-End-Durchstich Unity ↔ Python über simplen lokalen Transport: `WorldGate` in
   `WorldController` verdrahten (Start-Tick, Fenster → BodyCommand, progress/result, ACK, Pause/Resume/Stop),
   Weltjournal/op-Reservierung persistent (vor Motorstart op sichern), erst dann senden; Kill/Restart an Grenzen,
   verlorene ACKs, falsche Bindung, veraltete Vorschläge einspeisen.
2. **P1-5/P1-6 (Python)**: Profilidentität gegen Journal binden; Commit-Punkt/Snapshot-Fehlerszenarien.
3. **P2-Hygiene**: explizite Welt-Layer (Default-only-EyeMask blendet User-Layer aus), Builder nur Testszene,
   CI-Exit/Skip/Kommazahl-Prüfung, Docstrings „BlenderMind".
4. **GUI-Test im Player**: WASD laufen, Maus umsehen, Shift sprinten, P → HUD zeigt LÄUFT + sim-Zeit.
5. Danach **Phase C** (Gegenstand beweglich/fest sichtgleich, Interaktion, Tragen/Ablage; T06/T07), dann E und F (H4).

## Skills
`unity-cli-project` (+ `references/blendermind-alpha.md`), `unity-cli`, `unity-pipeline`, `fix-3d-physics-collisions`, `light-scene`, `initialize-ai-navigation`, `create-ui`, `new-unity-project`; für neue Features `superpowers:brainstorming` / `test-driven-development`.
